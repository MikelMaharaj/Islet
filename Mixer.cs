using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Islet;

/// One app's sound: Key is its program file, so all of a browser's processes count as one app.
public record AppSound(string Key, string Name, float Volume, bool Muted);

/// The per-app volumes Windows' own mixer shows, on every output device. Call off the UI thread.
public static class Mixer
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices { [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IDeviceList? d); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceList { [PreserveSig] int GetCount(out int n); [PreserveSig] int Item(int i, out IDevice? d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object? o); }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IManager
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr id, int flags, out IntPtr s);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr id, int flags, out IntPtr s);
        [PreserveSig] int GetSessionEnumerator(out ISessions? s);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessions { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetSession(int i, [MarshalAs(UnmanagedType.IUnknown)] out object? s); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISession
    {
        [PreserveSig] int GetState(out int s);
        [PreserveSig] int GetDisplayName(out IntPtr s);
        [PreserveSig] int SetDisplayName(IntPtr s, IntPtr c);
        [PreserveSig] int GetIconPath(out IntPtr s);
        [PreserveSig] int SetIconPath(IntPtr s, IntPtr c);
        [PreserveSig] int GetGroupingParam(out Guid g);
        [PreserveSig] int SetGroupingParam(IntPtr g, IntPtr c);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int GetSessionIdentifier(out IntPtr s);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr s);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
    }
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVolume
    {
        [PreserveSig] int SetMasterVolume(float v, ref Guid ctx);
        [PreserveSig] int GetMasterVolume(out float v);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
    }
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder s, ref int n);

    public const string SystemKey = "system";
    static readonly object Gate = new();
    static readonly Dictionary<string, string> Names = [];
    static Guid _ctx = Guid.Empty;

    /// Every app that has sound open now, by name, with Windows' own sounds last.
    public static List<AppSound> Read()
    {
        var found = new Dictionary<string, AppSound>();
        Each((key, v) =>
        {
            if (v.GetMasterVolume(out var level) != 0) return;
            v.GetMute(out var mute);
            // An app with several streams shows its loudest one, and counts as muted only when all of them are.
            found[key] = found.TryGetValue(key, out var a) ? a with { Volume = Math.Max(a.Volume, level), Muted = a.Muted && mute } : new(key, NameOf(key), level, mute);
        });
        return [.. found.Values.OrderBy(a => a.Key == SystemKey).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static void Set(string key, float? volume, bool? muted) => Each((k, v) =>
    {
        if (k != key) return;
        if (volume is { } x) v.SetMasterVolume(Math.Clamp(x, 0, 1), ref _ctx);
        if (muted is { } m) v.SetMute(m, ref _ctx);
    });

    static void Each(Action<string, IVolume> use)
    {
        lock (Gate)
        {
            if (((IDevices)new Audio.DeviceEnumerator()).EnumAudioEndpoints(0, 1, out var devices) != 0 || devices == null) return;
            devices.GetCount(out var n);
            for (var i = 0; i < n; i++)
            {
                var iid = typeof(IManager).GUID;
                if (devices.Item(i, out var d) != 0 || d == null || d.Activate(ref iid, 23, 0, out var o) != 0 || o is not IManager m) continue;
                if (m.GetSessionEnumerator(out var list) != 0 || list == null) continue;
                list.GetCount(out var count);
                for (var j = 0; j < count; j++)
                {
                    if (list.GetSession(j, out var s) != 0 || s == null) continue;
                    try { if (s is ISession c && s is IVolume v && KeyOf(c) is { } key) use(key, v); }
                    finally { Marshal.ReleaseComObject(s); }
                }
            }
        }
    }

    static string? KeyOf(ISession s)
    {
        if (s.GetState(out var state) != 0 || state == 2) return null; // the app has closed
        if (s.IsSystemSoundsSession() == 0) return SystemKey;
        s.GetProcessId(out var pid);
        if (pid == 0) return null;
        var h = OpenProcess(0x1000, false, pid);
        if (h == 0) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var len = sb.Capacity;
            if (!QueryFullProcessImageNameW(h, 0, sb, ref len)) return null;
            var file = sb.ToString();
            return Path.GetFileName(file).Equals("Islet.exe", StringComparison.OrdinalIgnoreCase) ? null : file; // Islet only listens, for the music bars
        }
        finally { CloseHandle(h); }
    }

    static string NameOf(string key)
    {
        if (key == SystemKey) return "System sounds";
        if (Names.TryGetValue(key, out var n)) return n;
        try { n = FileVersionInfo.GetVersionInfo(key).FileDescription?.Trim(); } catch (FileNotFoundException) { }
        return Names[key] = string.IsNullOrEmpty(n) ? Path.GetFileNameWithoutExtension(key) : n;
    }
}
