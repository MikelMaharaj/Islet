using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Islet;

/// Small builders so the pages made in code match the ones made in XAML.
public static class Ui
{
    public static object Res(string k) => Application.Current.FindResource(k);
    public static TextBlock Text(string s, string style = "", double size = 0)
    {
        var t = new TextBlock { Text = s };
        if (style != "") t.Style = (Style)Res(style);
        if (size > 0) t.FontSize = size;
        return t;
    }
    public static TextBlock Glyph(string g, double size = 14) => Text(g, "Glyph", size);
    public static Button Btn(object content, string style, Action click, string? tip = null)
    {
        var b = new Button { Content = content, Style = (Style)Res(style), ToolTip = tip };
        if (tip != null) System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => click();
        return b;
    }
    public static CheckBox Toggle(string label, string sub, bool on, Action<bool> set)
    {
        var s = new StackPanel { Children = { new TextBlock { Text = label } }, Margin = new(0, 3, 0, 3) };
        if (sub != "") { var t = Text(sub, "Sub"); t.TextWrapping = TextWrapping.Wrap; s.Children.Add(t); }
        var c = new CheckBox { Content = s, IsChecked = on, Style = (Style)Res("Toggle"), Margin = new(0, 2, 0, 2) };
        System.Windows.Automation.AutomationProperties.SetName(c, label);
        c.Click += (_, _) => set(c.IsChecked == true);
        return c;
    }
    public static Border Card(UIElement child, double pad = 14)
    {
        var b = new Border { Child = child, CornerRadius = new(14), Padding = new(pad) };
        b.SetResourceReference(Border.BackgroundProperty, "Card");
        return b;
    }
    public static T Dock<T>(T e, Dock d) where T : UIElement { DockPanel.SetDock(e, d); return e; }
    public static T At<T>(T e, double l = 0, double t = 0, double r = 0, double b = 0) where T : FrameworkElement { e.Margin = new(l, t, r, b); return e; }
}

/// A slim taskbar in the island's style, on the same monitor as the island.
public class TaskbarWindow : Window
{
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, int m, IntPtr w, IntPtr l);
    readonly StackPanel _pins = new() { Orientation = Orientation.Horizontal }, _open = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _time = new() { FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right }, _date = Ui.Text("", "Sub");
    readonly TextBlock _temp = new();
    readonly Dictionary<IntPtr, (Button Button, Border Mark)> _buttons = [];
    IntPtr _hwnd, _front;

    public TaskbarWindow()
    {
        (Title, WindowStyle, AllowsTransparency, Background, Topmost, ShowInTaskbar, ShowActivated, ResizeMode, SizeToContent) =
            ("Islet taskbar", WindowStyle.None, true, Brushes.Transparent, true, false, false, ResizeMode.NoResize, SizeToContent.WidthAndHeight);
        FontFamily = new("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "Ink");

        var logo = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0H8V8H0Z M9.5,0H17.5V8H9.5Z M0,9.5H8V17.5H0Z M9.5,9.5H17.5V17.5H9.5Z") };
        logo.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Accent");
        var clock = Ui.Btn(new StackPanel { Children = { _time, _date } }, "BtnBase", () => Remote.WinPlus('N'), "Calendar and notifications");
        (clock.Height, clock.Padding, clock.Background) = (40, new(10, 0, 10, 0), Brushes.Transparent);
        _date.HorizontalAlignment = HorizontalAlignment.Right;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new(8, 0, 8, 0),
            Children = { Big(logo, () => Remote.Tap(0x5B), "Start"), _pins, _open, Big(Ui.Glyph("\uE9E9", 15), () => Remote.WinPlus('A'), "Quick settings"), clock }
        };
        var bar = new Border { Height = 48, CornerRadius = new(16, 16, 0, 0), Child = row };
        bar.SetResourceReference(Border.BackgroundProperty, "Surface");
        Content = bar;
        SizeChanged += (_, _) => Place();
    }

    static Button Big(object content, Action click, string tip)
    {
        var b = Ui.Btn(content, "BtnBase", click, tip);
        (b.Width, b.Height, b.HorizontalContentAlignment, b.Background, b.Focusable) = (42, 40, HorizontalAlignment.Center, Brushes.Transparent, false);
        return b;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        Native.SetPassive(_hwnd, true);
        HwndSource.FromHwnd(_hwnd).AddHook((IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) => { if (m == Native.WM_MOUSEACTIVATE) { handled = true; return 3; } return 0; });
        ShowPins();
        Refresh(false);
        Place();
    }

    public void Place()
    {
        if (_hwnd == 0) return;
        var s = Native.Pick(Store.Data.Settings.Monitor);
        Native.MoveTo(_hwnd, s.Bounds.L + 50, s.Bounds.B - 100); // land on the monitor first, so its scaling applies
        var dpi = Native.GetDpiForWindow(_hwnd) / 96.0;
        Native.MoveTo(_hwnd, s.Bounds.L + (int)((s.Bounds.R - s.Bounds.L - ActualWidth * dpi) / 2), s.Bounds.B - (int)Math.Round(48 * dpi));
    }

    public void ShowPins()
    {
        _pins.Children.Clear();
        foreach (var a in Store.Data.Settings.PinnedApps) _pins.Children.Add(Big(new Image { Source = Apps.Icon(a.Id), Width = 24, Height = 24 }, () => Apps.Launch(a.Id), a.Name));
    }

    public void Refresh(bool fullscreen)
    {
        Visibility = fullscreen ? Visibility.Hidden : Visibility.Visible;
        (_time.Text, _date.Text) = (DateTime.Now.ToString("t"), DateTime.Now.ToString("M"));
        if (fullscreen) return;
        Native.KeepOnTop(_hwnd);
        var fg = Native.GetForegroundWindow();
        if (fg != _hwnd) _front = fg;
        var now = Desk.Windows().Where(w => w.Title is not ("Islet" or "Islet taskbar")).ToList();
        foreach (var gone in _buttons.Keys.Where(h => now.All(w => w.Handle != h)).ToList()) { _open.Children.Remove(_buttons[gone].Button); _buttons.Remove(gone); }
        foreach (var w in now)
        {
            if (!_buttons.TryGetValue(w.Handle, out var b))
            {
                var h = w.Handle;
                var mark = new Border { Height = 3, CornerRadius = new(1.5), HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 3, 0, 0) };
                var btn = Big(new StackPanel { Children = { new Image { Source = Desk.Icon(h), Width = 24, Height = 24 }, mark } }, () => { Desk.Toggle(h, _front); Refresh(false); }, w.Title);
                var close = new MenuItem { Header = "Close window" };
                close.Click += (_, _) => PostMessageW(h, 0x10, 0, 0);
                btn.ContextMenu = new ContextMenu { Items = { close } };
                b = _buttons[h] = (btn, mark);
                _open.Children.Add(btn);
            }
            b.Button.ToolTip = w.Title;
            var front = w.Handle == _front;
            b.Mark.Width = front ? 16 : 6;
            b.Mark.SetResourceReference(Border.BackgroundProperty, front ? "Accent" : "Muted");
        }
    }
}

/// A web page in a rounded panel. The browser engine only exists while the panel is open.
public class Drawer : Window
{
    readonly WebView2 _web;
    readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly Uri _url;

    /// Only ordinary web addresses are accepted.
    public static Uri? Clean(string s)
    {
        s = s.Trim();
        if (s == "" || s.Contains(' ')) return null;
        if (!s.Contains("://")) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u!.Host.Contains('.') ? u : null;
    }

    public Drawer(Uri url, double width, double height)
    {
        _url = url;
        (Title, Width, Height, MinWidth, MinHeight, WindowStyle, Topmost, ShowInTaskbar, ResizeMode) = ("Islet web", width, height, 280, 240, WindowStyle.None, true, false, ResizeMode.CanResize);
        FontFamily = new("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "Ink");
        SetResourceReference(BackgroundProperty, "Card");
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 40, ResizeBorderThickness = new(6), GlassFrameThickness = new(0), UseAeroCaptionButtons = false });
        _web = new WebView2 { CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = Path.Combine(Store.Dir, "web") }, Margin = new(6, 0, 6, 6) };
        _title.Text = url.Host;
        Button Head(string g, string tip, Action a) { var b = Ui.Btn(g, "IconBtn", a, tip); WindowChrome.SetIsHitTestVisibleInChrome(b, true); return b; }
        var head = new DockPanel { Height = 40, Margin = new(6, 0, 6, 0), Children =
        {
            Ui.Dock(Head("\uE72B", "Back", () => { if (_web.CanGoBack) _web.GoBack(); }), Dock.Left),
            Ui.Dock(Head("\uE711", "Close", Close), Dock.Right),
            Ui.Dock(Head("\uE8A7", "Open in your browser", () => { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo((_web.Source ?? _url).AbsoluteUri) { UseShellExecute = true }); Close(); }), Dock.Right),
            Ui.At(_title, 6, 0, 6),
        } };
        Content = new DockPanel { Children = { Ui.Dock(head, Dock.Top), _web } };
        SourceInitialized += (_, _) => Desk.RoundCorners(new WindowInteropHelper(this).Handle);
        Loaded += async (_, _) =>
        {
            try
            {
                await _web.EnsureCoreWebView2Async();
                _web.CoreWebView2.DocumentTitleChanged += (_, _) => _title.Text = _web.CoreWebView2.DocumentTitle;
                _web.CoreWebView2.NewWindowRequested += (_, a) => { a.Handled = true; if (Clean(a.Uri) is { } u) _web.CoreWebView2.Navigate(u.AbsoluteUri); };
                _web.CoreWebView2.Navigate(_url.AbsoluteUri);
            }
            catch (Exception e) { Store.Log(e); _title.Text = "The web view could not start"; }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _web.Dispose();
    }

    public void PlaceUnder(IntPtr island)
    {
        var h = new WindowInteropHelper(this).EnsureHandle();
        var s = Native.Pick(Store.Data.Settings.Monitor);
        Native.MoveTo(h, s.Bounds.L + 20, s.Bounds.T + 60);
        var dpi = Native.GetDpiForWindow(h) / 96.0;
        var room = (s.Bounds.R - s.Bounds.L) / dpi - 24;
        if (Width > room) Width = room;
        Native.MoveTo(h, s.Bounds.L + (int)((s.Bounds.R - s.Bounds.L - Width * dpi) / 2), s.Bounds.T + (int)(52 * dpi));
    }
}

/// One widget living on the desktop, behind your windows.
public class DeskWidget : Window
{
    public DeskSpot Spot { get; }
    readonly Action _refresh;

    public DeskWidget(DeskSpot spot, FrameworkElement view, Action refresh, Action<DeskWidget> unpin)
    {
        (Spot, _refresh) = (spot, refresh);
        (Title, WindowStyle, AllowsTransparency, Background, ShowInTaskbar, ShowActivated, ResizeMode, SizeToContent) =
            ("Islet widget", WindowStyle.None, true, Brushes.Transparent, false, false, ResizeMode.NoResize, SizeToContent.WidthAndHeight);
        FontFamily = new("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "Ink");
        var off = new MenuItem { Header = "Take off the desktop" };
        off.Click += (_, _) => unpin(this);
        ContextMenu = new ContextMenu { Items = { off } };
        Content = view;
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.SetPassive(h, true);
            // A monitor may be gone since last time; never leave a widget where nobody can see it.
            var all = Native.Screens();
            if (!all.Any(s => spot.X >= s.Bounds.L - 50 && spot.X < s.Bounds.R - 40 && spot.Y >= s.Bounds.T - 20 && spot.Y < s.Bounds.B - 40))
            {
                var s = Native.Pick(Store.Data.Settings.Monitor);
                (spot.X, spot.Y) = (s.Work.L + 40, s.Work.T + 80);
            }
            Native.MoveTo(h, spot.X, spot.Y);
            Native.SendToBack(h);
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            DragMove();
            var h = new WindowInteropHelper(this).Handle;
            (spot.X, spot.Y) = Native.TopLeft(h);
            Native.SendToBack(h);
            Store.Save();
        };
        refresh();
    }
    public void Refresh() => _refresh();
}
