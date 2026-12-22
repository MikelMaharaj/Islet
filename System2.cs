using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Islet;

/// Mouse and keyboard input sent on behalf of the phone remote.
public static class Remote
{
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int Dx; [FieldOffset(12)] public int Dy; [FieldOffset(16)] public int Data; [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort Vk; [FieldOffset(10)] public ushort Scan; [FieldOffset(12)] public uint KeyFlags;
    }
    [DllImport("user32.dll")] static extern uint SendInput(int n, INPUT[] i, int size);

    static void Send(params INPUT[] i) => SendInput(i.Length, i, 40);
    static INPUT M(uint flags, int dx = 0, int dy = 0, int data = 0) => new() { Type = 0, Dx = dx, Dy = dy, Data = data, MouseFlags = flags };
    public static void Tap(ushort vk) => Send(new INPUT { Type = 1, Vk = vk }, new INPUT { Type = 1, Vk = vk, KeyFlags = 2 });
    public static void WinPlus(ushort vk) => Send(new INPUT { Type = 1, Vk = 0x5B }, new INPUT { Type = 1, Vk = vk }, new INPUT { Type = 1, Vk = vk, KeyFlags = 2 }, new INPUT { Type = 1, Vk = 0x5B, KeyFlags = 2 });

    static readonly Dictionary<string, ushort> Keys = new()
    {
        ["back"] = 0x08, ["enter"] = 0x0D, ["esc"] = 0x1B, ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["mute"] = 0xAD, ["voldown"] = 0xAE, ["volup"] = 0xAF, ["next"] = 0xB0, ["prev"] = 0xB1, ["play"] = 0xB3,
    };

    public abstract record Command;
    public record Move(int X, int Y) : Command;
    public record Click(bool Right) : Command;
    public record Scroll(int Y) : Command;
    public record Key(ushort Vk) : Command;
    public record Type(string Text) : Command;
    public record Launch(int Index) : Command;

    /// Only this short list of messages is understood; anything else from the network is dropped.
    public static Command? Parse(string m)
    {
        if (m.Length is < 3 or > 600 || m[1] != ' ') return null;
        var rest = m[2..];
        switch (m[0])
        {
            case 'm':
                var p = rest.Split(' ');
                return p.Length == 2 && int.TryParse(p[0], out var x) && int.TryParse(p[1], out var y) ? new Move(Math.Clamp(x, -500, 500), Math.Clamp(y, -500, 500)) : null;
            case 'c': return rest is "l" or "r" ? new Click(rest == "r") : null;
            case 's': return int.TryParse(rest, out var s) ? new Scroll(Math.Clamp(s, -1200, 1200)) : null;
            case 'k': return Keys.TryGetValue(rest, out var vk) ? new Key(vk) : null;
            case 't': return new Type(rest);
            case 'a': return int.TryParse(rest, out var i) && i >= 0 ? new Launch(i) : null;
            default: return null;
        }
    }

    public static void Run(Command c)
    {
        switch (c)
        {
            case Move m: Send(M(1, m.X, m.Y)); break;
            case Click k: Send(M(k.Right ? 8u : 2u), M(k.Right ? 16u : 4u)); break;
            case Scroll s: Send(M(0x800, data: s.Y)); break;
            case Key k: Tap(k.Vk); break;
            case Type t:
                foreach (var ch in t.Text) if (!char.IsControl(ch)) Send(new INPUT { Type = 1, Scan = ch, KeyFlags = 4 }, new INPUT { Type = 1, Scan = ch, KeyFlags = 6 });
                break;
        }
    }
}

/// Brightness over the monitor cable, radios, power mode, batteries and who is using the microphone.
public static class Device
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name; }
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr m, out int n);
    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr m, int n, [Out] PHYSICAL[] p);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitor(IntPtr h);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out int min, out int cur, out int max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, int v);
    [DllImport("powrprof.dll")] static extern uint PowerGetEffectiveOverlayScheme(out Guid g);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveOverlayScheme(Guid g);

    static readonly object Cable = new(); // a monitor can only follow one conversation at a time
    static T? WithMonitor<T>(IntPtr monitor, Func<IntPtr, T?> use) where T : struct { lock (Cable) return Talk(monitor, use); }
    static T? Talk<T>(IntPtr monitor, Func<IntPtr, T?> use) where T : struct
    {
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var n) || n == 0) return null;
        var p = new PHYSICAL[n];
        if (!GetPhysicalMonitorsFromHMONITOR(monitor, n, p)) return null;
        try { return use(p[0].Handle); }
        finally { foreach (var x in p) DestroyPhysicalMonitor(x.Handle); }
    }

    /// 0 to 100, or null when the monitor doesn't accept commands. Slow (about 50 ms), so call it off the UI thread.
    public static int? GetBrightness(IntPtr monitor) => WithMonitor<int>(monitor, h => GetMonitorBrightness(h, out var min, out var cur, out var max) && max > min ? 100 * (cur - min) / (max - min) : null);
    public static void SetBrightness(IntPtr monitor, int percent) => WithMonitor<int>(monitor, h =>
    {
        if (GetMonitorBrightness(h, out var min, out _, out var max)) SetMonitorBrightness(h, min + (max - min) * Math.Clamp(percent, 0, 100) / 100);
        return null;
    });

    static readonly (string Name, Guid Id)[] Modes = [("Efficient", new("961cc777-2547-4f9d-8174-7d86181b8a7a")), ("Balanced", Guid.Empty), ("Performance", new("ded574b5-45a0-4f42-8737-46345c09c238"))];
    public static string PowerMode => PowerGetEffectiveOverlayScheme(out var g) == 0 && Array.FindIndex(Modes, m => m.Id == g) is >= 0 and var i ? Modes[i].Name : "Balanced";
    public static void NextPowerMode() => PowerSetActiveOverlayScheme(Modes[(Array.FindIndex(Modes, m => m.Name == PowerMode) + 1) % 3].Id);

    public static async Task<Radio?> FindRadio(RadioKind kind)
    {
        try { return (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == kind); }
        catch (Exception e) { Store.Log(e); return null; }
    }

    const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    const string ConnectedKey = "{83DA6326-97A6-4088-9453-A1923F573B29} 15";

    /// Windows can't filter on the battery value itself, so take the devices that are present and look through them.
    public static async Task<List<(string Name, string Id, object? Battery, object? Connected)>> ReadBluetooth()
    {
        var found = await DeviceInformation.FindAllAsync("System.Devices.Present:=System.StructuredQueryType.Boolean#True", [BatteryKey, ConnectedKey], DeviceInformationKind.Device);
        return [.. found.Select(d => (d.Name, d.Id, d.Properties.GetValueOrDefault(BatteryKey), d.Properties.GetValueOrDefault(ConnectedKey)))];
    }

    /// Headsets show up several times (music, calls), and paired devices stay listed with an old level after they disconnect.
    public static List<(string Name, int Percent)> PickBatteries(List<(string Name, string Id, object? Battery, object? Connected)> all) =>
        [.. all.Where(d => d.Id.StartsWith("BTH", StringComparison.OrdinalIgnoreCase) && d.Battery is byte and <= 100 && d.Connected is not false)
            .Select(d => (Name: System.Text.RegularExpressions.Regex.Replace(d.Name, @"\s+(Hands-Free.*|Stereo|Avrcp Transport)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase), Percent: (int)(byte)d.Battery!))
            .DistinctBy(d => d.Name)];

    public static async Task<List<(string Name, int Percent)>> Batteries()
    {
        var list = new List<(string, int)>();
        var pc = System.Windows.Forms.SystemInformation.PowerStatus;
        if ((pc.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) == 0 && pc.BatteryLifePercent <= 1) list.Add(("This PC", (int)Math.Round(pc.BatteryLifePercent * 100)));
        try { list.AddRange(PickBatteries(await ReadBluetooth())); }
        catch (Exception e) { Store.Log(e); }
        return list;
    }

    static readonly DateTime Boot = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// The app using the microphone right now and since when, from the same records Windows' privacy page uses.
    public static (string App, DateTime Since)? MicInUse()
    {
        const string root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        foreach (var (path, desktop) in new[] { (root + @"\NonPackaged", true), (root, false) })
        {
            using var k = Registry.CurrentUser.OpenSubKey(path);
            foreach (var name in k?.GetSubKeyNames() ?? [])
            {
                using var a = k!.OpenSubKey(name);
                if (a?.GetValue("LastUsedTimeStop") is not long stop || stop != 0 || a.GetValue("LastUsedTimeStart") is not long start || start <= 0) continue;
                var since = DateTime.FromFileTime(start);
                if (since < Boot) continue;
                var app = desktop ? Path.GetFileNameWithoutExtension(name.Replace('#', '\\')) : name.Split('_')[0].Split('.').Last();
                if (desktop && !IsRunning(app)) continue; // left behind by an app that crashed
                return (app, since);
            }
        }
        return null;
    }
    static bool IsRunning(string name)
    {
        var p = Process.GetProcessesByName(name);
        foreach (var x in p) x.Dispose();
        return p.Length > 0;
    }

    public static void OpenSettings(string page) => Process.Start(new ProcessStartInfo("ms-settings:" + page) { UseShellExecute = true })?.Dispose();
}

/// Graphics card temperature from the driver, the same reading Task Manager shows. No admin rights needed.
public static class GpuTemp
{
    [StructLayout(LayoutKind.Sequential)] struct ADAPTER { public uint Handle; public uint LuidLow; public int LuidHigh; public uint Sources; public int Precise; }
    [StructLayout(LayoutKind.Sequential)] unsafe struct ENUM { public uint Count; public ADAPTER* Adapters; }
    [StructLayout(LayoutKind.Sequential)] unsafe struct QUERY { public uint Handle; public int Type; public void* Data; public int Size; }
    [StructLayout(LayoutKind.Sequential)]
    struct PERF { public uint Index; public ulong MemFreq, MaxMemFreq, MaxMemFreqOc, MemBandwidth, Pcie; public uint Fan, Power, Temperature; public byte Override; }
    [DllImport("gdi32.dll")] static extern unsafe int D3DKMTEnumAdapters2(ENUM* e);
    [DllImport("gdi32.dll")] static extern unsafe int D3DKMTQueryAdapterInfo(QUERY* q);
    static uint[]? _handles;

    public static unsafe double? Read()
    {
        try
        {
            if (_handles == null)
            {
                var all = stackalloc ADAPTER[16];
                var e = new ENUM { Count = 16, Adapters = all };
                if (D3DKMTEnumAdapters2(&e) != 0) { _handles = []; return null; }
                _handles = new uint[e.Count];
                for (var i = 0; i < e.Count; i++) _handles[i] = all[i].Handle;
            }
            double best = 0;
            foreach (var h in _handles)
            {
                var p = new PERF();
                var q = new QUERY { Handle = h, Type = 62, Data = &p, Size = sizeof(PERF) };
                if (D3DKMTQueryAdapterInfo(&q) == 0) best = Math.Max(best, p.Temperature / 10.0);
            }
            return best is > 5 and < 130 ? best : null;
        }
        catch (EntryPointNotFoundException) { _handles = []; return null; }
    }
}

public record WindowInfo(IntPtr Handle, string Title);

/// Lists app windows, and swaps Windows' own taskbar in and out on one monitor.
public static class Desk
{
    delegate bool Proc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(Proc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint c);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, int m, IntPtr w, IntPtr l, uint f, uint t, out IntPtr r);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] static extern IntPtr GetClassLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr p, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int size);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int size);

    public static void RoundCorners(IntPtr h) { var v = 2; DwmSetWindowAttribute(h, 33, ref v, 4); }

    public static List<WindowInfo> Windows()
    {
        var list = new List<WindowInfo>();
        var sb = new StringBuilder(256);
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            var ex = GetWindowLong(h, -20);
            if ((ex & 0x80) != 0 || (GetWindow(h, 4) != 0 && (ex & 0x40000) == 0)) return true;
            if (DwmGetWindowAttribute(h, 14, out var cloaked, 4) == 0 && cloaked != 0) return true;
            sb.Clear();
            if (GetWindowTextW(h, sb, 256) > 0 && sb.ToString() != "Program Manager") list.Add(new(h, sb.ToString()));
            return true;
        }, 0);
        return list;
    }

    public static ImageSource? Icon(IntPtr h)
    {
        SendMessageTimeoutW(h, 0x7F, 1, 0, 2, 60, out var icon);
        if (icon == 0) icon = GetClassLongPtr(h, -14);
        if (icon == 0) SendMessageTimeoutW(h, 0x7F, 2, 0, 2, 60, out icon);
        if (icon != 0)
        {
            try { var b = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); b.Freeze(); return b; }
            catch (COMException) { }
        }
        try
        {
            GetWindowThreadProcessId(h, out var pid);
            using var p = Process.GetProcessById((int)pid);
            return p.MainModule?.FileName is { } f ? Native.FileIcon(f) : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// Clicking the window in front minimises it, like the normal taskbar.
    public static void Toggle(IntPtr h, IntPtr front)
    {
        if (h == front) { ShowWindow(h, 6); return; }
        if (IsIconic(h)) ShowWindow(h, 9);
        Native.SetForegroundWindow(h);
    }

    static IEnumerable<IntPtr> Taskbars()
    {
        foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
            for (var h = FindWindowExW(0, 0, cls, null); h != 0; h = FindWindowExW(0, h, cls, null)) yield return h;
    }
    public static bool TaskbarVisible(IntPtr monitor) => Taskbars().Any(h => Native.MonitorOf(h) == monitor && IsWindowVisible(h));
    public static void HideTaskbar(IntPtr monitor) { foreach (var h in Taskbars().ToList()) if (Native.MonitorOf(h) == monitor && IsWindowVisible(h)) ShowWindow(h, 0); }
    public static void RestoreTaskbars() { foreach (var h in Taskbars().ToList()) if (!IsWindowVisible(h)) ShowWindow(h, 8); }
}

public record AppEntry(string Name, string Id);

/// Everything in the Start menu, including Store apps.
public static class Apps
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageFactory { [PreserveSig] int GetImage(System.Drawing.Size s, int flags, out IntPtr bmp); }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bc, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, [MarshalAs(UnmanagedType.Interface)] out IImageFactory item);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    static readonly Dictionary<string, ImageSource?> Icons = [];

    /// Needs an STA thread.
    public static List<AppEntry> All()
    {
        var list = new List<AppEntry>();
        dynamic shell = Activator.CreateInstance(System.Type.GetTypeFromProgID("Shell.Application")!)!;
        foreach (var i in shell.NameSpace("shell:AppsFolder").Items()) list.Add(new((string)i.Name, (string)i.Path));
        return [.. list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static ImageSource? Icon(string id)
    {
        if (Icons.TryGetValue(id, out var hit)) return hit;
        ImageSource? img = null;
        try
        {
            SHCreateItemFromParsingName(@"shell:AppsFolder\" + id, 0, typeof(IImageFactory).GUID, out var f);
            if (f.GetImage(new(48, 48), 0x4, out var bmp) == 0)
                try { var b = Imaging.CreateBitmapSourceFromHBitmap(bmp, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); b.Freeze(); img = b; }
                finally { DeleteObject(bmp); }
        }
        catch (Exception e) when (e is COMException or IOException or ArgumentException) { }
        return Icons[id] = img;
    }

    public static void Launch(string id) => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { @"shell:AppsFolder\" + id } })?.Dispose();
}
