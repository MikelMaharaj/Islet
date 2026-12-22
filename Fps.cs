using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Islet;

/// Counts frames per app from Windows' own graphics events. Windows only lets an administrator read
/// those, so this runs as a second, tiny copy of Islet that can do nothing except report numbers.
public static class FpsHelper
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int StartTraceW(out ulong handle, string name, byte[] props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int ControlTraceW(ulong handle, string name, byte[] props, int code);
    [DllImport("advapi32.dll")] static extern int EnableTraceEx2(ulong handle, ref Guid provider, int code, byte level, ulong any, ulong all, int timeout, IntPtr p);
    [DllImport("advapi32.dll")] static extern ulong OpenTraceW(IntPtr logfile);
    [DllImport("advapi32.dll")] static extern int ProcessTrace(ulong[] handles, int n, IntPtr a, IntPtr b);
    delegate void OnEvent(IntPtr record);

    const string Session = "IsletFrames";
    static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"), D3d9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9"), Kernel = new("802EC45A-1E99-4B83-9920-87C98277BA9D");
    static readonly Dictionary<int, int> Direct = [], Fallback = []; // frames since the last report, by process

    static byte[] Props()
    {
        const int size = 120;
        var b = new byte[size + 256];
        BitConverter.TryWriteBytes(b.AsSpan(0), b.Length);
        BitConverter.TryWriteBytes(b.AsSpan(40), 1);          // time stamps from the performance counter
        BitConverter.TryWriteBytes(b.AsSpan(44), 0x20000);    // WNODE_FLAG_TRACED_GUID
        BitConverter.TryWriteBytes(b.AsSpan(48), 64);         // buffer size, KB
        BitConverter.TryWriteBytes(b.AsSpan(64), 0x100);      // real time, nothing written to disk
        BitConverter.TryWriteBytes(b.AsSpan(68), 1);          // flush every second
        BitConverter.TryWriteBytes(b.AsSpan(116), size);      // where the session name goes
        return b;
    }

    /// 0 when it worked, 5 when administrator rights are missing.
    public static int Begin(out ulong handle)
    {
        ControlTraceW(0, Session, Props(), 1); // clear a session left by a crash
        var rc = StartTraceW(out handle, Session, Props());
        if (rc != 0) return rc;
        foreach (var (g, keywords) in new[] { (Dxgi, 0UL), (D3d9, 0UL), (Kernel, 0x8000000UL) })
        {
            var id = g;
            rc = EnableTraceEx2(handle, ref id, 1, 4, keywords, 0, 0, 0);
            if (rc != 0) { End(); return rc; }
        }
        return 0;
    }

    public static void End() => ControlTraceW(0, Session, Props(), 1);

    static void Event(IntPtr r)
    {
        var provider = Marshal.PtrToStructure<Guid>(r + 24);
        var id = (ushort)Marshal.ReadInt16(r, 40);
        var table = (provider == Dxgi && id is 42 or 55) || (provider == D3d9 && id == 1) ? Direct : provider == Kernel && id == 184 ? Fallback : null;
        if (table == null) return;
        var pid = Marshal.ReadInt32(r, 12);
        lock (Direct) table[pid] = table.GetValueOrDefault(pid) + 1;
    }

    public static int Run(string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
        pipe.Connect(5000);
        using var w = new StreamWriter(pipe) { AutoFlush = true };
        var rc = Begin(out var session);
        if (rc != 0) { w.WriteLine("error " + rc); return rc; }
        OnEvent cb = Event;
        var name = Marshal.StringToHGlobalUni(Session);
        var log = Marshal.AllocHGlobal(448);
        for (var i = 0; i < 448; i += 8) Marshal.WriteInt64(log, i, 0);
        Marshal.WriteIntPtr(log, 8, name);
        Marshal.WriteInt32(log, 28, 0x10000100); // real time, modern event records
        Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(cb));
        var trace = OpenTraceW(log);
        new Thread(() => ProcessTrace([trace], 1, 0, 0)) { IsBackground = true }.Start();
        try
        {
            var clock = Stopwatch.StartNew();
            while (true) // ends when Islet closes its side of the pipe
            {
                Thread.Sleep(1000);
                var secs = clock.Elapsed.TotalSeconds;
                clock.Restart();
                var line = new StringBuilder("fps");
                lock (Direct)
                {
                    foreach (var pid in Direct.Keys.Union(Fallback.Keys)) line.Append($" {pid}:{(Direct.TryGetValue(pid, out var n) ? n : Fallback[pid]) / secs:0}");
                    Direct.Clear(); Fallback.Clear();
                }
                w.WriteLine(line);
            }
        }
        catch (IOException) { }
        End();
        GC.KeepAlive(cb);
        Environment.Exit(0); // leave at once: closing the broken pipe politely would only fail
        return 0;
    }
}

/// Islet's side: starts the helper (Windows asks for permission) and keeps the latest numbers.
public class FpsMeter
{
    NamedPipeServerStream? _pipe;
    Dictionary<int, int> _latest = [];
    public bool On => _pipe != null;
    public event Action<string?>? Stopped;

    public static Dictionary<int, int> ParseLine(string l) => l.Split(' ').Skip(1).Select(x => x.Split(':')).Where(x => x.Length == 2)
        .ToDictionary(x => int.Parse(x[0]), x => int.Parse(x[1]));

    /// Tries without extra rights first (some accounts are allowed), and only then asks for permission.
    public async Task Start()
    {
        if (On) return;
        if (await Attempt(false)) await Attempt(true);
    }

    /// Runs until stopped. Returns true when Windows refused and it is worth asking for permission.
    async Task<bool> Attempt(bool elevate)
    {
        var name = "Islet.Fps." + Guid.NewGuid().ToString("N");
        var pipe = _pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        string? problem = null;
        var refused = false;
        try
        {
            var how = new ProcessStartInfo(Environment.ProcessPath!, "--fps " + name) { UseShellExecute = elevate };
            if (elevate) how.Verb = "runas";
            Process.Start(how)?.Dispose();
            using var wait = new CancellationTokenSource(15000);
            await pipe.WaitForConnectionAsync(wait.Token);
            using var r = new StreamReader(pipe);
            while (await r.ReadLineAsync() is { } line)
                if (line.StartsWith("fps")) _latest = ParseLine(line); else refused = true;
            if (refused && elevate) problem = "Windows refused the frame counter.";
        }
        catch (System.ComponentModel.Win32Exception) { problem = "The frame counter needs permission to run."; }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException) { if (_pipe == pipe) problem = "The frame counter stopped."; }
        finally { pipe.Dispose(); if (_pipe == pipe) _pipe = null; _latest = []; }
        if (refused && !elevate) return true;
        Stopped?.Invoke(problem);
        return false;
    }
    public void Stop() { var p = _pipe; _pipe = null; p?.Dispose(); }

    /// Frames per second of the app in front.
    public int? Current
    {
        get
        {
            if (!On) return null;
            Desk.GetWindowThreadProcessId(Native.GetForegroundWindow(), out var pid);
            return _latest.TryGetValue((int)pid, out var f) ? f : null;
        }
    }
}
