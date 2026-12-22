using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Islet;

public static class Native
{
    public const int WM_MOUSEACTIVATE = 0x21, WM_HOTKEY = 0x312, WM_CLIPBOARDUPDATE = 0x31D;
    const int GWL_EXSTYLE = -20, GWL_STYLE = -16, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80, WS_CAPTION = 0xC00000, WS_MAXIMIZE = 0x1000000, WS_THICKFRAME = 0x40000;

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr Icon; public int Index; public uint Attr;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr m, ref MONITORINFO i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfoW(string p, uint a, ref SHFILEINFO i, int size, uint flags);

    /// While passive, clicking the island never takes focus from the app you are in.
    public static void SetPassive(IntPtr h, bool passive)
    {
        var ex = GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW;
        SetWindowLong(h, GWL_EXSTYLE, passive ? ex | WS_EX_NOACTIVATE : ex & ~WS_EX_NOACTIVATE);
    }

    public static void KeepOnTop(IntPtr h) => SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc p, IntPtr l);
    delegate bool MonitorProc(IntPtr m, IntPtr dc, IntPtr r, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int Size; public RECT Monitor, Work; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoEx(IntPtr m, ref MONITORINFOEX i);

    public record Screen(IntPtr Handle, string Device, RECT Bounds, RECT Work, bool Primary);

    /// Left to right, the way they sit on the desk.
    public static List<Screen> Screens()
    {
        var list = new List<Screen>();
        EnumDisplayMonitors(0, 0, (m, _, _, _) =>
        {
            var i = new MONITORINFOEX { Size = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoEx(m, ref i)) list.Add(new(m, i.Device, i.Monitor, i.Work, (i.Flags & 1) != 0));
            return true;
        }, 0);
        return [.. list.OrderBy(s => s.Bounds.L).ThenBy(s => s.Bounds.T)];
    }

    /// Falls back to the main monitor while the chosen one is unplugged.
    public static Screen Pick(string device)
    {
        var all = Screens();
        return all.FirstOrDefault(s => s.Device == device) ?? all.FirstOrDefault(s => s.Primary) ?? all[0];
    }

    public static IntPtr MonitorOf(IntPtr h) => MonitorFromWindow(h, 2);
    public static void MoveTo(IntPtr h, int x, int y) => SetWindowPos(h, 0, x, y, 0, 0, 0x1 | 0x4 | 0x10);
    public static (int X, int Y) TopLeft(IntPtr h) { GetWindowRect(h, out var r); return (r.L, r.T); }
    public static void SendToBack(IntPtr h) => SetWindowPos(h, new IntPtr(1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10);

    /// True when a borderless window covers the whole of the given monitor.
    public static bool Fullscreen(IntPtr self, IntPtr monitor)
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == self || !GetWindowRect(h, out var r)) return false;
        var cls = new StringBuilder(64);
        GetClassNameW(h, cls, 64);
        if (cls.ToString() is "Progman" or "WorkerW" or "XamlExplorerHostIslandWindow" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (MonitorOf(h) != monitor || !GetMonitorInfoW(monitor, ref mi)) return false;
        return Covers(GetWindowLong(h, GWL_STYLE), r, mi.Monitor);
    }

    /// With an auto-hiding taskbar, a maximised window without a title bar also fills the monitor. It can still be resized, a game or video can't.
    public static bool Covers(int style, RECT r, RECT m) =>
        (style & WS_CAPTION) != WS_CAPTION && (style & (WS_MAXIMIZE | WS_THICKFRAME)) != (WS_MAXIMIZE | WS_THICKFRAME)
        && r.L <= m.L && r.T <= m.T && r.R >= m.R && r.B >= m.B;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int k);
    public static (int X, int Y)? Cursor => GetCursorPos(out var p) ? (p.X, p.Y) : null; // null on the lock screen
    public static bool MouseHeld => GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0;

    public static ImageSource? FileIcon(string path)
    {
        var i = new SHFILEINFO();
        if (SHGetFileInfoW(path, 0, ref i, Marshal.SizeOf<SHFILEINFO>(), 0x100) == IntPtr.Zero || i.Icon == IntPtr.Zero) return null;
        try
        {
            var b = Imaging.CreateBitmapSourceFromHIcon(i.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            b.Freeze();
            return b;
        }
        finally { DestroyIcon(i.Icon); }
    }
}
