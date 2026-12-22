using System.Runtime.InteropServices;

namespace Islet;

/// Splits sound into bass, low mid, high mid and treble, each as a 0 to 1 level.
public class BandMeter(int rate)
{
    readonly float[] _k = [.. new[] { 150.0, 700, 3000 }.Select(hz => (float)(1 - Math.Exp(-2 * Math.PI * hz / rate)))];
    readonly float[] _low = new float[3];
    readonly double[] _sum = new double[4], _top = [-60, -60, -60, -60], _floor = new double[4];
    int _count;
    public float[] Levels { get; } = new float[4];

    public void Add(float s)
    {
        float below = 0;
        for (var i = 0; i < 3; i++)
        {
            _low[i] += _k[i] * (s - _low[i]);
            var band = _low[i] - below;
            _sum[i] += band * band;
            below = _low[i];
        }
        _sum[3] += (s - below) * (s - below);
        _count++;
    }

    /// Call once per frame. Each bar is measured against its own recent high and low, so quiet or evenly loud songs still dance.
    public void Frame(double seconds)
    {
        for (var i = 0; i < 4; i++)
        {
            var db = _count == 0 ? -120 : 10 * Math.Log10(_sum[i] / _count + 1e-12);
            _top[i] = Math.Max(Math.Max(db, -55), _top[i] - 1.5 * seconds);
            _floor[i] = Math.Max(Math.Min(db, _floor[i] + 3 * seconds), _top[i] - 18);
            var low = Math.Min(_floor[i], _top[i] - 9);
            var now = (float)Math.Clamp((db - low) / (_top[i] - low), 0, 1);
            var ease = now > Levels[i] ? 0.12 : 0.35; // seconds: rises gently, settles slowly
            Levels[i] += (now - Levels[i]) * (float)(1 - Math.Exp(-seconds / ease));
            _sum[i] = 0;
        }
        _count = 0;
    }
}

/// Listens to what the speakers are playing (never the microphone). The sound is measured and dropped at once.
public class Beat
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices { [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr d); [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice? d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object? o);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long buffer, long period, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint n);
        [PreserveSig] int GetStreamLatency(out long t);
        [PreserveSig] int GetCurrentPadding(out uint n);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr f, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr f);
        [PreserveSig] int GetDevicePeriod(out long a, out long b);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr h);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? o);
    }
    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICapture
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out ulong pos, out ulong time);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    const int FrameMs = 50;
    CancellationTokenSource? _stop;
    /// Raised about 20 times a second, off the UI thread.
    public event Action<float[]>? Levels;
    /// Raised when this sound device can't be listened to.
    public event Action? Failed;

    public void Start()
    {
        if (_stop != null) return;
        var stop = _stop = new();
        new Thread(() => Run(stop.Token)) { IsBackground = true, Name = "Beat" }.Start();
    }
    public void Stop() { _stop?.Cancel(); _stop = null; }

    void Run(CancellationToken stop)
    {
        var misses = 0;
        while (!stop.IsCancellationRequested)
        {
            var ok = false;
            try { ok = Listen(stop); } catch (Exception e) when (e is COMException or InvalidCastException) { Store.Log(e); }
            if (ok) misses = 0; // the speakers changed: pick up the new ones
            else if (++misses == 3) { if (!stop.IsCancellationRequested) Failed?.Invoke(); return; }
            stop.WaitHandle.WaitOne(500);
        }
    }

    static IDevice? Speakers(out string id)
    {
        id = "";
        if (((IDevices)new Audio.DeviceEnumerator()).GetDefaultAudioEndpoint(0, 1, out var d) != 0 || d == null) return null;
        d.GetId(out id);
        return d;
    }

    /// Returns true when it ran and then had to stop, false when it could not start.
    unsafe bool Listen(CancellationToken stop)
    {
        if (Speakers(out var id) is not { } device) return false;
        var iid = typeof(IClient).GUID;
        if (device.Activate(ref iid, 23, 0, out var o) != 0 || o is not IClient client || client.GetMixFormat(out var f) != 0) return false;
        int channels, rate;
        try
        {
            int tag = (ushort)Marshal.ReadInt16(f), bits = Marshal.ReadInt16(f, 14);
            (channels, rate) = (Marshal.ReadInt16(f, 2), Marshal.ReadInt32(f, 4));
            if (tag == 0xFFFE) tag = Marshal.ReadInt32(f, 24);
            if (tag != 3 || bits != 32 || channels < 1) return false;
            if (client.Initialize(0, 0x20000, 2_000_000, 0, f, 0) != 0) return false; // loopback: the output, not an input
        }
        finally { Marshal.FreeCoTaskMem(f); }
        iid = typeof(ICapture).GUID;
        if (client.GetService(ref iid, out o) != 0 || o is not ICapture capture || client.Start() != 0) return false;

        var meter = new BandMeter(rate);
        var last = System.Diagnostics.Stopwatch.GetTimestamp();
        var frame = 0;
        try
        {
            while (!stop.WaitHandle.WaitOne(FrameMs))
            {
                while (true)
                {
                    if (capture.GetNextPacketSize(out var waiting) != 0) return true; // device went away
                    if (waiting == 0) break;
                    if (capture.GetBuffer(out var data, out var n, out var flags, out _, out _) != 0) return true;
                    if ((flags & 2) == 0) // not marked silent
                    {
                        var p = (float*)data;
                        for (var i = 0; i < n; i++, p += channels) meter.Add(channels > 1 ? (p[0] + p[1]) * 0.5f : p[0]);
                    }
                    capture.ReleaseBuffer(n);
                }
                meter.Frame(System.Diagnostics.Stopwatch.GetElapsedTime(last).TotalSeconds);
                last = System.Diagnostics.Stopwatch.GetTimestamp();
                Levels?.Invoke([.. meter.Levels]);
                if (++frame % 60 == 0 && (Speakers(out var now) == null || now != id)) return true;
            }
            return true;
        }
        finally { client.Stop(); Marshal.ReleaseComObject(capture); Marshal.ReleaseComObject(client); }
    }
}
