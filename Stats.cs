using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Islet;

public record Sample(double Cpu, double? Gpu, double RamUsedGb, double RamTotalGb, double DownBps, double UpBps, double? GpuTemp = null);

public class Stats
{
    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX { public uint Len, Load; public ulong Total, Avail, TotalPage, AvailPage, TotalVirt, AvailVirt, Ext; }
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    long _idle, _total, _rx, _tx, _stamp;
    bool _gpuBroken;

    public Sample Read()
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        var total = kernel + user; // kernel time already includes idle time
        var cpu = _total == 0 || total == _total ? 0 : 100.0 * (1 - (double)(idle - _idle) / (total - _total));
        (_idle, _total) = (idle, total);

        var mem = new MEMORYSTATUSEX { Len = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);
        const double gb = 1 << 30;

        long rx = 0, tx = 0;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            // Only adapters with a gateway, so virtual switches are not counted twice.
            if (n.OperationalStatus != OperationalStatus.Up || n.GetIPProperties().GatewayAddresses.Count == 0) continue;
            var s = n.GetIPStatistics();
            rx += s.BytesReceived; tx += s.BytesSent;
        }
        var now = Stopwatch.GetTimestamp();
        var secs = _stamp == 0 ? 0 : Stopwatch.GetElapsedTime(_stamp, now).TotalSeconds;
        double Rate(long a, long b) => secs <= 0 || a < b ? 0 : (a - b) / secs;
        var (down, up) = (Rate(rx, _rx), Rate(tx, _tx));
        (_rx, _tx, _stamp) = (rx, tx, now);

        return new(Math.Clamp(cpu, 0, 100), Gpu(), (mem.Total - mem.Avail) / gb, mem.Total / gb, down, up, Islet.GpuTemp.Read());
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? src, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern unsafe uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref int size, out int count, byte* items);
    [StructLayout(LayoutKind.Sequential)] unsafe struct Item { public char* Name; public uint Status; public double Value; }

    IntPtr _query, _counter;
    byte[] _buffer = [];
    readonly Dictionary<int, double> _engines = [];

    /// Same figure as Task Manager: the busiest engine on the graphics card, summed over processes.
    unsafe double? Gpu()
    {
        if (_gpuBroken) return null;
        if (_query == 0 && (PdhOpenQueryW(null, 0, out _query) != 0 || PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0))
        {
            _gpuBroken = true;
            return null;
        }
        if (PdhCollectQueryData(_query) != 0) return null;
        const uint asDouble = 0x200, more = 0x800007D2;
        var size = _buffer.Length;
        uint rc;
        int count;
        fixed (byte* p = _buffer) rc = PdhGetFormattedCounterArrayW(_counter, asDouble, ref size, out count, p);
        if (rc == more)
        {
            _buffer = new byte[size + 4096];
            size = _buffer.Length;
            fixed (byte* p = _buffer) rc = PdhGetFormattedCounterArrayW(_counter, asDouble, ref size, out count, p);
        }
        if (rc != 0) return 0; // the first reading has nothing to compare with
        _engines.Clear();
        fixed (byte* p = _buffer)
        {
            var items = (Item*)p;
            for (var i = 0; i < count; i++)
            {
                if (items[i].Status > 1) continue;
                // "pid_123_luid_..._engtype_3D": everything after the pid names the engine.
                var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(items[i].Name);
                var at = name.IndexOf("luid");
                var key = string.GetHashCode(at < 0 ? name : name[at..]);
                _engines[key] = _engines.GetValueOrDefault(key) + items[i].Value;
            }
        }
        var top = 0.0;
        foreach (var v in _engines.Values) top = Math.Max(top, v);
        return Math.Clamp(top, 0, 100);
    }

    public static string Speed(double bps) => bps >= 1e6 ? $"{bps / 1e6:0.0} MB/s" : $"{bps / 1e3:0} KB/s";
}
