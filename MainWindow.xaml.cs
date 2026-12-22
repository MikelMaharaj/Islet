using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Islet;

public partial class MainWindow : Window
{
    enum Mode { Pill, Open, Alert }

    static readonly (string Name, string Surface, string Card, string Hover, string Accent, string OnAccent)[] Palette =
    [
        ("Black", "#000000", "#17171A", "#2A2A2F", "#FFB27A", "#26130A"),
        ("Graphite", "#1F2124", "#2C2F33", "#3D4146", "#9FD3C7", "#0C211C"),
        ("Midnight", "#0C1230", "#1A2247", "#2B3566", "#A9BBFF", "#0C1230"),
        ("Moss", "#101C14", "#1D2D22", "#2E4335", "#C5E07A", "#18210A"),
        ("Glass", "#D60E1013", "#2EFFFFFF", "#4DFFFFFF", "#8FE3FF", "#04212B"),
        ("Plum", "#22101F", "#351C31", "#4C2C47", "#FFA6C9", "#33091D"),
    ];

    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _enter = new() { Interval = TimeSpan.FromMilliseconds(140) };
    readonly DispatcherTimer _leave = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer _peekTimer = new();
    readonly DispatcherTimer _trim = new() { Interval = TimeSpan.FromSeconds(8) };
    readonly Stats _stats = new();
    PhoneServer? _phone; // the web server is only loaded the first time you share
    public readonly MediaService Media;
    public readonly ObservableCollection<Clip> Clips = [];
    public readonly ObservableCollection<ShelfItem> Shelf = [];
    readonly bool _demo;

    IntPtr _hwnd, _previousApp;
    Mode _mode = Mode.Pill;
    string _page = "Home", _peek = "";
    Reminder? _alert;
    DateTime? _focusEnd;
    int _focusMinutes = 25;
    bool _sticky, _dragging, _syncing, _fullscreen, _sampling, _micMuted;
    Sample? _sample;
    DateTime _lastSample;
    Point _dragStart;
    string _hotkeyNote = "";

    static Settings Set => Store.Data.Settings;

    public MainWindow(bool demo = false)
    {
        _demo = demo;
        InitializeComponent();
        Media = new MediaService(Dispatcher);
        _trim.Tick += (_, _) => { _trim.Stop(); if (_mode == Mode.Pill) _ = Task.Run(Tidy); };

        ClipList.ItemsSource = Clips;
        ShelfList.ItemsSource = Shelf;
        CollectionViewSource.GetDefaultView(Clips).Filter = o => ClipSearch.Text == "" || ((Clip)o).Preview.Contains(ClipSearch.Text, StringComparison.OrdinalIgnoreCase)
            || ((Clip)o).Text?.Contains(ClipSearch.Text, StringComparison.OrdinalIgnoreCase) == true;
        Clips.CollectionChanged += (_, _) => ClipEmpty.Visibility = Clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Shelf.CollectionChanged += (_, _) => ShelfChanged();

        BuildBars();
        _beat.Levels += OnBeat;
        _beat.Failed += () => Dispatcher.BeginInvoke(() => { _beat.Stop(); if (_barsOn) Pattern(true); });
        BuildThemes();
        InitExtras();
        ApplySettings();
        LoadPins();
        foreach (var p in Store.Data.Shelf.Where(Path.Exists).ToList()) Shelf.Add(new(p));
        ShelfChanged();
        RefreshReminders();
        RemindHint.Text = "Try \u201cat 5pm\u201d, \u201ctomorrow at 9\u201d or \u201cat 8:30 weekdays\u201d.";
        ShowPage("Home");

        Media.Changed += RefreshMedia;
        Media.TrackChanged += () => Peek($"{Media.Title}{(Media.Artist == "" ? "" : ", " + Media.Artist)}", 3);
        _enter.Tick += (_, _) => { _enter.Stop(); if (Island.IsMouseOver && _mode == Mode.Pill && !_fullscreen) Open(); };
        _leave.Tick += (_, _) => { _leave.Stop(); if (!Island.IsMouseOver && !_sticky && !_dragging && !IsActive && _mode == Mode.Open) Collapse(); };
        _reach.Tick += (_, _) => Reach();
        _peekTimer.Tick += (_, _) => { _peekTimer.Stop(); _peek = ""; RefreshPill(); Motion.Slide(PillText, 0, -7); };
        _tick.Tick += (_, _) => Tick();
        Deactivated += (_, _) =>
        {
            Native.SetPassive(_hwnd, true);
            _sticky = false;
            if (!Island.IsMouseOver) _leave.Start();
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _mode == Mode.Open) { Collapse(); e.Handled = true; } };
        RefreshMedia();
        Tick();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        Native.SetPassive(_hwnd, true);
        Place();
        if (_demo) return;
        HwndSource.FromHwnd(_hwnd).AddHook(Hook);
        Native.AddClipboardFormatListener(_hwnd);
        const uint ctrlAlt = 0x4003; // Ctrl + Alt, ignoring key repeat
        if (!Native.RegisterHotKey(_hwnd, 1, ctrlAlt, 'M')) _hotkeyNote += "Ctrl+Alt+M is used by another app. ";
        if (!Native.RegisterHotKey(_hwnd, 2, ctrlAlt, 'N')) _hotkeyNote += "Ctrl+Alt+N is used by another app. ";
        SetNote.Text = _hotkeyNote == "" ? "Ctrl+Alt+N opens the island from the keyboard." : _hotkeyNote;
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(() => { Place(); _screensChanged(); _bar?.Place(); });
        ShowMic(Audio.MicMuted);
        TidySoon();
        StartExtras();
        _tick.Start();
        _ = StartMedia();
    }

    /// Set by the resource benchmark to hold one state (idle, playing or open).
    public static readonly string? Bench = Environment.GetEnvironmentVariable("ISLET_BENCH");
    async Task StartMedia() { if (Bench is "playing" or "open") return; try { await Media.Start(); } catch (Exception e) { Store.Log(e); } }

    /// Hands unused memory back to Windows once things have been quiet for a few seconds.
    public static void Tidy()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers(); // releases picture memory held outside the .NET heap
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
    }
    void TidySoon() { _trim.Stop(); _trim.Start(); }

    void Place()
    {
        if (_demo || _hwnd == 0) return;
        var s = Native.Pick(Set.Monitor);
        _screen = s.Handle;
        if (Native.MonitorOf(_hwnd) != s.Handle) Native.MoveTo(_hwnd, s.Bounds.L + 20, s.Bounds.T); // land there first, so its scaling applies
        var dpi = Native.GetDpiForWindow(_hwnd) / 96.0;
        // OLED: wander up to 24 px either side, and down as well when floating. Steps by the clock, so it never settles.
        var step = (int)(DateTime.Now.Ticks / TimeSpan.TicksPerMinute);
        var shift = Set.PixelShift ? (step * 7 % 25 - 12) * 2 : 0;
        var drop = Set.PixelShift && Set.Floating ? step * 5 % 9 : 0;
        Native.MoveTo(_hwnd, s.Bounds.L + (int)((s.Bounds.R - s.Bounds.L - Width * dpi) / 2 + shift * dpi), s.Bounds.T + (int)(drop * dpi));
    }

    IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE when !IsActive: handled = true; return new IntPtr(3); // click without taking focus
            case Native.WM_HOTKEY when w == 1: ToggleMic(); handled = true; break;
            case Native.WM_HOTKEY when w == 2: if (IsActive) Collapse(); else OpenByKeyboard(); handled = true; break;
            case Native.WM_CLIPBOARDUPDATE: Dispatcher.BeginInvoke(DispatcherPriority.Background, ReadClipboard); break;
        }
        return IntPtr.Zero;
    }

    // ---------- shape and motion ----------

    void Open()
    {
        if (_mode == Mode.Alert) return;
        _mode = Mode.Open;
        _tick.Interval = TimeSpan.FromMilliseconds(250);
        RefreshPill(); // brings a resting island back into view
        Tick();
        RefreshMedia();
        SyncControls();
        CollectionViewSource.GetDefaultView(Clips).Refresh(); // ages
        Morph();
        Motion.Slide(Pages, 0, -12, 340, false);
    }

    void Collapse()
    {
        _sticky = false;
        _mode = _alert != null ? Mode.Alert : Mode.Pill;
        _tick.Interval = TimeSpan.FromSeconds(1);
        if (IsActive && _previousApp != IntPtr.Zero) Native.SetForegroundWindow(_previousApp);
        RefreshPill();
        Morph();
        TidySoon();
    }

    void Focused()
    {
        if (IsActive) return;
        _previousApp = Native.GetForegroundWindow();
        Native.SetPassive(_hwnd, false);
        Activate();
    }

    public void OpenByKeyboard(string? page = null)
    {
        if (_mode == Mode.Alert) return;
        _sticky = true;
        if (page != null) ShowPage(page);
        Open();
        Focused();
        Tabs.Children.OfType<RadioButton>().FirstOrDefault(t => t.IsChecked == true)?.Focus();
    }

    (double W, double H, double R) Target()
    {
        if (_mode == Mode.Alert) return (460, 76, 24);
        if (_mode == Mode.Open)
        {
            var page = Pages.Children.OfType<FrameworkElement>().First(p => p.Name == _page + "Page");
            return (672, 10 + 32 + 12 + page.Height + 16, 26);
        }
        Pill.Measure(new Size(640, 32));
        return (Math.Clamp(Math.Ceiling(Pill.DesiredSize.Width) + 24, 150, 640), _resting ? 4 : 32, _resting ? 2 : 16);
    }

    void Morph(bool animate = true)
    {
        animate &= Motion.On;
        var (w, h, r) = Target();
        Island.CornerRadius = Set.Floating ? new(r) : new(0, 0, r, r);
        Fade(Pill, _mode == Mode.Pill, animate);
        Fade(Panel, _mode == Mode.Open, animate);
        Fade(AlertView, _mode == Mode.Alert, animate);
        if (!animate)
        {
            Island.BeginAnimation(WidthProperty, null); Island.BeginAnimation(HeightProperty, null);
            (Island.Width, Island.Height) = (w, h);
            return;
        }
        var growing = h > Island.ActualHeight;
        IEasingFunction ease = growing ? new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut } : new QuinticEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(growing ? 340 : 280);
        Island.BeginAnimation(WidthProperty, new DoubleAnimation(w, time) { EasingFunction = ease });
        Island.BeginAnimation(HeightProperty, new DoubleAnimation(h, time) { EasingFunction = ease });
    }

    static void Fade(UIElement e, bool show, bool animate)
    {
        if (show) e.Visibility = Visibility.Visible;
        else if (!animate) e.Visibility = Visibility.Collapsed;
        e.IsHitTestVisible = show;
        if (!animate) { e.BeginAnimation(OpacityProperty, null); e.Opacity = show ? 1 : 0; return; }
        var a = new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 200 : 90)) { BeginTime = TimeSpan.FromMilliseconds(show ? 70 : 0) };
        if (!show) a.Completed += (_, _) => { if (!e.IsHitTestVisible) e.Visibility = Visibility.Collapsed; };
        e.BeginAnimation(OpacityProperty, a);
    }

    void Island_Enter(object s, MouseEventArgs e) { _leave.Stop(); if (_mode == Mode.Pill) _enter.Start(); }
    void Island_Leave(object s, MouseEventArgs e) { _enter.Stop(); if (_mode == Mode.Open) { _leave.Stop(); _leave.Start(); } }
    void Island_Click(object s, MouseButtonEventArgs e) { if (_mode == Mode.Pill) Open(); }

    // ---------- the once-a-second heartbeat ----------

    void Tick()
    {
        var now = DateTime.Now;
        if (!_demo && _hwnd != IntPtr.Zero)
        {
            Native.KeepOnTop(_hwnd);
            if (now.Minute != _minute && _mode == Mode.Pill) { _minute = now.Minute; Place(); }
            var full = Native.Fullscreen(_hwnd, _screen);
            if (full != _fullscreen)
            {
                _fullscreen = full;
                if (full && _mode == Mode.Open && !IsActive) Collapse();
            }
            // Reminders still come through over fullscreen apps.
            var hide = _fullscreen && Set.HideFullscreen && !Set.StatsStrip && !_fps.On && _mode == Mode.Pill;
            Stage.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        }
        if (_alert == null && Store.Data.Reminders.Where(r => r.FireAt <= now).MinBy(r => r.FireAt) is { } due) ShowAlert(due, due.Text, due.When, true);
        if (_focusEnd is { } end && end <= now)
        {
            if (_alert == null) { SetFocus(null); ShowAlert(new Reminder { Text = "Focus time is up" }, "Focus time is up", $"{_focusMinutes} minutes done", false); }
        }
        if (_phone?.Url != null && now - _phone.LastUsed > TimeSpan.FromMinutes(15)) _ = StopPhone();
        if (((_mode == Mode.Open && _page == "Control") || Set.StatsStrip) && now - _lastSample > TimeSpan.FromMilliseconds(950)) _ = TakeSample();

        ExtrasTick(now);
        HeadTime.Text = now.ToString("t");
        DayText.Text = now.ToString("dddd");
        DateText.Text = now.ToString("M");
        FocusTime.Text = Span(_focusEnd is { } fe ? fe - now : TimeSpan.FromMinutes(_focusMinutes));
        if (_mode == Mode.Open) { RefreshPosition(); if (_page == "Control" && now - _lastSync > TimeSpan.FromMilliseconds(950)) SyncControls(); }
        else RefreshPill();
    }

    async Task TakeSample()
    {
        if (_sampling || _demo) return;
        _sampling = true;
        _lastSample = DateTime.Now;
        try { ShowSample(await Task.Run(_stats.Read)); }
        catch (Exception e) { Store.Log(e); }
        finally { _sampling = false; }
    }

    public void ShowSample(Sample s)
    {
        _sample = s;
        CpuText.Text = $"{s.Cpu:0}%";
        GpuText.Text = (s.Gpu is { } g ? $"{g:0}%" : "n/a") + (s.GpuTemp is { } c ? $" {c:0}°" : "");
        RamText.Text = $"{s.RamUsedGb:0.0} GB";
        RamText.ToolTip = $"of {s.RamTotalGb:0} GB";
        DownText.Text = "Down " + Stats.Speed(s.DownBps);
        UpText.Text = "Up " + Stats.Speed(s.UpBps);
        if (_mode == Mode.Pill) RefreshPill();
    }

    static string Span(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        t = TimeSpan.FromSeconds(Math.Ceiling(t.TotalSeconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    // ---------- resting pill ----------

    void Peek(string text, double seconds = 1.6)
    {
        if (_mode != Mode.Pill) return;
        _peek = text;
        _peekTimer.Stop();
        _peekTimer.Interval = TimeSpan.FromSeconds(seconds);
        _peekTimer.Start();
        RefreshPill();
        Motion.Slide(PillText, 0, 7);
    }

    void RefreshPill()
    {
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        var stats = Set.StatsStrip && _sample is { } s ? $"   CPU {s.Cpu:0}%{(s.Gpu is { } g ? $"   GPU {g:0}%" : "")}{(s.GpuTemp is { } c ? $" {c:0}°" : "")}   RAM {100 * s.RamUsedGb / s.RamTotalGb:0}%" : "";
        if (_fps.Current is { } fps) stats = $"   {fps} FPS" + stats;
        _pillCall.Visibility = V(_call != null);
        if (_call is { } call) (_pillCall.Text, _pillCall.ToolTip) = ("Mic " + Span(DateTime.Now - call.Since), call.App + " is using the microphone");
        _pillRec.Visibility = V(_obs.RecordingSince != null);
        if (_obs.RecordingSince is { } rec) _pillRec.Text = "REC " + Span(DateTime.Now - rec);
        PillText.Text = _peek != "" ? _peek : DateTime.Now.ToString("t") + stats;
        PillArt.Visibility = V(Media.Playing && Media.Art != null);
        PillFocus.Visibility = V(_focusEnd != null);
        if (_focusEnd is { } end) PillFocus.Text = Span(end - DateTime.Now);
        PillMic.Visibility = V(_micMuted);
        Animate(Media.Playing && _mode == Mode.Pill);
        var rest = Set.HideAtRest && _mode == Mode.Pill && _peek == "" && !_reached;
        if (Set.HideAtRest && !_demo) _reach.Start(); else { _reach.Stop(); _reached = false; }
        // Fully see-through, so clicks reach whatever is underneath. Reach() watches for the mouse instead.
        if (rest != _resting) { _resting = rest; Stage.BeginAnimation(OpacityProperty, new DoubleAnimation(rest ? 0 : 1, TimeSpan.FromMilliseconds(rest ? 400 : 60))); _pillW = 0; }
        if (_mode != Mode.Pill) return;
        var (w, _, _) = Target();
        if (Math.Abs(w - _pillW) < 6 && Island.ActualHeight < 40) return; // ignore tiny changes such as 1:11 to 1:12
        _pillW = w;
        Morph();
    }
    double _pillW;
    bool _resting;

    // Hidden at rest: the mouse near the middle of the top edge brings the pill back, and resting on the pill opens it.
    readonly DispatcherTimer _reach = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(60) };
    bool _reached, _openedByReach;
    int _overPill;
    DateTime _reachEnds;

    void Reach()
    {
        if (Native.Cursor is not { } c || _hwnd == 0 || _mode == Mode.Alert) return;
        var dpi = Native.GetDpiForWindow(_hwnd) / 96.0;
        var (left, top) = Native.TopLeft(_hwnd);
        var side = Math.Abs(c.X - (left + Width * dpi / 2)) / dpi;
        var down = (c.Y - top) / dpi;
        var onIsland = side <= Island.ActualWidth / 2 && down >= -10 && down <= Math.Max(Island.ActualHeight, 32) + Island.TranslatePoint(new(), Stage).Y;
        if (_mode == Mode.Open)
        {
            // Windows only reports the mouse leaving if it first saw it arrive, so check once by hand.
            if (!_openedByReach) return;
            if (Island.IsMouseOver) _openedByReach = false;
            else if (!onIsland) { _openedByReach = false; _leave.Start(); }
            return;
        }
        var near = !_fullscreen && down >= -10 && side <= (_reached ? 360 : 340) && down <= (_reached ? 60 : 8);
        if (near) _reachEnds = DateTime.Now.AddSeconds(1.2);
        if (near != _reached && (near || DateTime.Now >= _reachEnds)) { _reached = near; _overPill = 0; RefreshPill(); return; }
        _overPill = near && onIsland && !Native.MouseHeld ? _overPill + 1 : 0;
        if (_overPill < 3) return;
        _overPill = 0;
        _openedByReach = true;
        Open();
    }
    IntPtr _screen;
    int _minute;

    void BuildBars()
    {
        for (var i = 0; i < 4; i++)
        {
            var r = new Rectangle { Width = 3, Height = 14, RadiusX = 1.5, RadiusY = 1.5, Margin = new(i == 0 ? 0 : 2, 0, 0, 0), RenderTransformOrigin = new(0.5, 0.5), RenderTransform = new ScaleTransform(1, 0.4) };
            r.SetResourceReference(Shape.FillProperty, "Accent");
            Bars.Children.Add(r);
        }
    }

    bool _barsOn = true;
    static bool BarsMove => Set.BarsMove ?? SystemParameters.ClientAreaAnimation;
    void Animate(bool on)
    {
        Bars.Visibility = Media.Playing ? Visibility.Visible : Visibility.Collapsed;
        on &= BarsMove && !_resting && Stage.Visibility == Visibility.Visible; // never listen for bars nobody can see
        if (on == _barsOn) return;
        _barsOn = on;
        if (_demo) { Pattern(on); return; }
        if (on) { Pattern(false); _beat.Start(); } else { _beat.Stop(); Pattern(false); }
    }

    readonly Beat _beat = new();
    int _drawing;

    void OnBeat(float[] levels)
    {
        if (Interlocked.Exchange(ref _drawing, 1) == 1) return; // still drawing the last frame: skip this one
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _drawing = 0;
            if (!_barsOn) return;
            for (var i = 0; i < 4; i++)
            {
                var t = (ScaleTransform)((Rectangle)Bars.Children[i]).RenderTransform;
                var y = Math.Round((0.2 + 0.8 * levels[i]) * 14) / 14; // whole pixels, so tiny changes cost nothing
                if (Math.Abs(t.ScaleY - y) > 0.01) t.ScaleY = y;
            }
        });
    }

    /// A set movement, only for sound devices that can't be listened to.
    void Pattern(bool on)
    {
        for (var i = 0; i < 4; i++)
        {
            var a = !on ? null : new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(420 + 110 * (i * 3 % 4))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() };
            if (a != null) Timeline.SetDesiredFrameRate(a, 24);
            var t = (ScaleTransform)((Rectangle)Bars.Children[i]).RenderTransform;
            t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            if (!on) t.ScaleY = 0.2;
        }
    }

    // ---------- pages ----------

    void Tab_Checked(object s, RoutedEventArgs e) => ShowPage((string)((RadioButton)s).Tag);
    void Settings_Click(object s, RoutedEventArgs e) => ShowPage("Settings");

    public void ShowPage(string page)
    {
        var order = Tabs.Children.OfType<RadioButton>().Select(t => (string)t.Tag).ToList();
        int Spot(string p) => order.IndexOf(p) is >= 0 and var i ? i : order.Count; // Settings sits after the last tab
        var travel = Spot(page).CompareTo(Spot(_page));
        _page = page;
        EnsurePage(page);
        foreach (var t in Tabs.Children.OfType<RadioButton>()) t.IsChecked = (string)t.Tag == page;
        foreach (FrameworkElement p in Pages.Children) p.Visibility = p.Name == page + "Page" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "Control") SyncControls();
        if (_refresh.TryGetValue(page, out var refresh)) refresh();
        if (_mode != Mode.Open) return;
        Morph();
        if (travel != 0) Motion.Slide(Pages.Children.OfType<FrameworkElement>().First(p => p.Name == page + "Page"), 22 * travel, 0);
    }

    // ---------- music ----------

    public void RefreshMedia()
    {
        NowPlaying.Visibility = Media.Active ? Visibility.Visible : Visibility.Collapsed;
        Silent.Visibility = Media.Active ? Visibility.Collapsed : Visibility.Visible;
        SongTitle.Text = Media.Title;
        SongArtist.Text = Media.Artist;
        Brush? art = Media.Art == null ? null : new ImageBrush(Media.Art) { Stretch = Stretch.UniformToFill };
        if (art != null) Art.Background = art; else Art.SetResourceReference(Border.BackgroundProperty, "Card");
        ArtNote.Visibility = art == null ? Visibility.Visible : Visibility.Collapsed;
        PillArt.Background = art;
        if (Media.Art != _shownArt) { _shownArt = Media.Art; if (art != null) { Motion.Pop(Art); Motion.Pop(PillArt, 0.6); } }
        if (Media.Title != _shownTitle) { _shownTitle = Media.Title; Motion.Slide(SongTitle, 14, 0, 300); Motion.Slide(SongArtist, 14, 0, 380); }
        PlayBtn.Content = Media.Playing ? "\uE769" : "\uE768";
        PlayBtn.ToolTip = Media.Playing ? "Pause" : "Play";
        SeekRow.Visibility = Media.Duration > TimeSpan.Zero ? Visibility.Visible : Visibility.Hidden;
        var theme = Palette.FirstOrDefault(p => p.Name == Set.Theme, Palette[0]);
        Application.Current.Resources["Accent"] = Media is { Active: true, ArtColor: { } c } ? new SolidColorBrush(c) : Hex(theme.Accent);
        RefreshPosition();
        RefreshPill();
    }

    ImageSource? _shownArt;
    string? _shownTitle;

    void RefreshPosition()
    {
        if (!Media.Active) return;
        LyricText.Text = Media.Lyric;
        if (Seek.IsMouseCaptureWithin || (Seek.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed)) return;
        var p = Media.Position;
        Seek.Value = Media.Duration > TimeSpan.Zero ? p / Media.Duration : 0;
        PosText.Text = Clock(p);
        DurText.Text = Clock(Media.Duration);
    }
    static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    async void Prev_Click(object s, RoutedEventArgs e) => await Media.Previous();
    async void Play_Click(object s, RoutedEventArgs e) => await Media.Toggle();
    async void Next_Click(object s, RoutedEventArgs e) => await Media.Next();
    async void Seek_Up(object s, MouseButtonEventArgs e) => await Media.Seek(Media.Duration * Seek.Value);
    async void Seek_Key(object s, KeyEventArgs e) { if (e.Key is Key.Left or Key.Right) await Media.Seek(Media.Duration * Seek.Value); }

    // ---------- clipboard ----------

    int _clipTries;
    void ReadClipboard()
    {
        try
        {
            var d = Clipboard.GetDataObject();
            if (d == null) return;
            // Password managers mark secrets with these formats. Respect that.
            if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || d.GetDataPresent("Clipboard Viewer Ignore")) return;
            if (d.GetDataPresent("CanIncludeInClipboardHistory") && d.GetData("CanIncludeInClipboardHistory") is MemoryStream ms && ms.ReadByte() == 0) return;

            Clip? c = null;
            if (d.GetDataPresent(DataFormats.FileDrop) && d.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } f) c = new() { Files = [.. f] };
            else if (d.GetDataPresent(DataFormats.UnicodeText) && d.GetData(DataFormats.UnicodeText) is string t && t.Trim() != "") c = new() { Text = t };
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
            {
                var copy = new WriteableBitmap(new FormatConvertedBitmap(img, PixelFormats.Bgr32, null, 0));
                copy.Freeze();
                _ = AddPicture(copy); // compressing a big screenshot takes a moment, so it happens off the UI thread
            }
            _clipTries = 0;
            if (c != null) { AddClip(c); Peek("Copied"); }
        }
        catch (ExternalException)
        {
            // Another app still has the clipboard open; try again shortly.
            if (++_clipTries > 5) { _clipTries = 0; return; }
            Task.Delay(80).ContinueWith(_ => Dispatcher.BeginInvoke(ReadClipboard));
        }
        catch (Exception e) when (e is OutOfMemoryException or NotSupportedException or ArgumentException) { Store.Log(e); }
    }

    async Task AddPicture(BitmapSource image)
    {
        try { AddClip(await Task.Run(() => Islet.Clip.FromImage(image))); Peek("Copied"); TidySoon(); }
        catch (Exception e) { Store.Log(e); }
    }

    public void AddClip(Clip c)
    {
        var old = Clips.FirstOrDefault(c.Same);
        if (old is { Pinned: true }) return;
        if (old != null) Clips.Remove(old);
        Clips.Insert(Clips.TakeWhile(x => x.Pinned).Count(), c);
        foreach (var x in Clips.Where(x => !x.Pinned).Skip(60).ToList()) Clips.Remove(x);
        foreach (var x in Clips.Where(x => !x.Pinned && x.Picture != null).Skip(12).ToList()) Clips.Remove(x);
    }

    void Clip_Click(object s, RoutedEventArgs e)
    {
        var c = (Clip)((FrameworkElement)s).DataContext;
        try
        {
            if (c.Files != null) { var l = new System.Collections.Specialized.StringCollection(); l.AddRange([.. c.Files]); Clipboard.SetFileDropList(l); }
            else if (c.Picture != null) Clipboard.SetImage(Islet.Clip.Decode(c.Picture));
            else Clipboard.SetText(c.Text!);
            Collapse();
            Peek("Ready to paste");
        }
        catch (ExternalException) { Collapse(); Peek("Clipboard is busy, try again", 2.5); }
    }

    void ClipPin_Click(object s, RoutedEventArgs e)
    {
        var c = (Clip)((FrameworkElement)s).DataContext;
        c.Pinned = !c.Pinned;
        Clips.Remove(c);
        Clips.Insert(c.Pinned ? 0 : Clips.TakeWhile(x => x.Pinned).Count(), c);
        SavePins();
    }
    void ClipRemove_Click(object s, RoutedEventArgs e) { Clips.Remove((Clip)((FrameworkElement)s).DataContext); SavePins(); }
    void ClipClear_Click(object s, RoutedEventArgs e) { foreach (var c in Clips.Where(c => !c.Pinned).ToList()) Clips.Remove(c); }
    void ClipSearch_Changed(object s, TextChangedEventArgs e) => CollectionViewSource.GetDefaultView(Clips).Refresh();

    // Only pins are written to disk. The rest of the history is forgotten when Islet closes.
    void SavePins()
    {
        var dir = Path.Combine(Store.Dir, "pins");
        Store.Data.Pins = [];
        foreach (var c in Clips.Where(c => c.Pinned))
        {
            if (c.Picture != null && c.Png == null)
            {
                Directory.CreateDirectory(dir);
                c.Png = Guid.NewGuid().ToString("N") + ".png";
                File.WriteAllBytes(Path.Combine(dir, c.Png), c.Picture);
            }
            Store.Data.Pins.Add(new() { Text = c.Text, Files = c.Files, Png = c.Png });
        }
        Store.Save();
        if (Directory.Exists(dir))
            foreach (var f in Directory.GetFiles(dir, "*.png").Where(f => Store.Data.Pins.All(p => p.Png != Path.GetFileName(f)))) File.Delete(f);
        foreach (var c in Clips.Where(c => !c.Pinned)) c.Png = null;
    }

    void LoadPins()
    {
        foreach (var p in Store.Data.Pins)
        {
            if (p.Png != null)
            {
                var file = Path.Combine(Store.Dir, "pins", Path.GetFileName(p.Png));
                if (!File.Exists(file)) continue;
                var png = File.ReadAllBytes(file);
                var pic = Islet.Clip.FromImage(Islet.Clip.Decode(png), png);
                (pic.Png, pic.Pinned) = (p.Png, true);
                Clips.Add(pic);
                continue;
            }
            else if (p.Text == null && p.Files is not { Count: > 0 }) continue;
            Clips.Add(new() { Text = p.Text, Files = p.Files, Pinned = true });
        }
    }

    // ---------- shelf ----------

    void ShelfChanged()
    {
        ShelfEmpty.Visibility = Shelf.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfClear.Visibility = Shelf.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!_demo) { Store.Data.Shelf = [.. Shelf.Select(s => s.Path)]; Store.Save(); }
    }

    public void AddToShelf(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (Path.Exists(p) && !Shelf.Any(s => s.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) Shelf.Add(new(p));
    }

    void Island_DragEnter(object s, DragEventArgs e)
    {
        if (_dragging || !e.Data.GetDataPresent(DataFormats.FileDrop) || _mode == Mode.Alert) return;
        _leave.Stop();
        ShowPage("Shelf");
        if (_mode != Mode.Open) Open();
        DropZone.SetResourceReference(Shape.StrokeProperty, "Accent");
    }
    void Island_DragOver(object s, DragEventArgs e)
    {
        _leave.Stop();
        e.Effects = !_dragging && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy & e.AllowedEffects : DragDropEffects.None;
        if (e.Effects == DragDropEffects.None && !_dragging && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effects = DragDropEffects.Link & e.AllowedEffects;
        e.Handled = true;
    }
    void Island_DragLeave(object s, DragEventArgs e) { DropZone.SetResourceReference(Shape.StrokeProperty, "CardHover"); _leave.Stop(); _leave.Start(); }
    void Island_Drop(object s, DragEventArgs e)
    {
        DropZone.SetResourceReference(Shape.StrokeProperty, "CardHover");
        if (!_dragging && e.Data.GetData(DataFormats.FileDrop) is string[] f) AddToShelf(f);
        _leave.Start();
    }

    void Shelf_Down(object s, MouseButtonEventArgs e) => _dragStart = e.GetPosition(this);
    void Shelf_Move(object s, MouseEventArgs e)
    {
        var d = e.GetPosition(this) - _dragStart;
        if (e.LeftButton != MouseButtonState.Pressed || _dragging || (Math.Abs(d.X) < 5 && Math.Abs(d.Y) < 5)) return;
        var item = (ShelfItem)((FrameworkElement)s).DataContext;
        if (!Path.Exists(item.Path)) { Shelf.Remove(item); return; }
        _dragging = true;
        // Copy or link only, so dragging out never moves the original file.
        try { DragDrop.DoDragDrop((DependencyObject)s, new DataObject(DataFormats.FileDrop, new[] { item.Path }), DragDropEffects.Copy | DragDropEffects.Link); }
        finally { _dragging = false; _leave.Start(); }
    }
    void ShelfRemove_Click(object s, RoutedEventArgs e) => Shelf.Remove((ShelfItem)((FrameworkElement)s).DataContext);
    void ShelfClear_Click(object s, RoutedEventArgs e) => Shelf.Clear();

    async void Phone_Click(object s, RoutedEventArgs e)
    {
        await ToggleShare(false);
    }
    async void Deck_Click(object s, RoutedEventArgs e) => await ToggleShare(true);

    async Task ToggleShare(bool remote)
    {
        _phone ??= new PhoneServer(
            () => Dispatcher.Invoke(() => Shelf.Select(s => s.Path).ToList()),
            p => Dispatcher.BeginInvoke(() => { AddToShelf([p]); Peek("Received " + Path.GetFileName(p)); }),
            c => Dispatcher.BeginInvoke(() =>
            {
                if (c is not Remote.Launch l) Remote.Run(c);
                else if (l.Index < Set.PinnedApps.Count) Apps.Launch(Set.PinnedApps[l.Index].Id);
            }),
            () => Dispatcher.Invoke(() => Set.PinnedApps.Select(a => a.Name).ToList()));
        if (_phone.Url != null) { await StopPhone(); return; }
        PhoneError.Text = "";
        if (PhoneServer.LanAddress() is not { } ip) { PhoneError.Text = "This PC isn't on a network."; return; }
        try { await _phone.Start(ip, remote); ShowQr(_phone.Url!); PhoneNote.Text = remote ? "Controls this PC. Keep it private." : "Same Wi-Fi as this PC"; }
        catch (Exception x) { Store.Log(x); PhoneError.Text = "Sharing could not start."; }
    }

    public void ShowQr(string url)
    {
        using var gen = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
        var b = new BitmapImage();
        b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.StreamSource = new MemoryStream(new QRCoder.PngByteQRCode(data).GetGraphic(8, false)); b.EndInit();
        Qr.Source = b;
        (PhoneOn.Visibility, PhoneOff.Visibility) = (Visibility.Visible, Visibility.Collapsed);
    }

    async Task StopPhone()
    {
        (PhoneOn.Visibility, PhoneOff.Visibility) = (Visibility.Collapsed, Visibility.Visible);
        if (_phone == null) return;
        try { await _phone.Stop(); TidySoon(); } catch (Exception e) { Store.Log(e); }
    }

    // ---------- reminders and focus ----------

    public void RefreshReminders()
    {
        var list = Store.Data.Reminders.OrderBy(r => r.FireAt).ToList();
        RemindList.ItemsSource = list;
        NextText.Text = list.Count == 0 ? "No reminders" : list[0].Text;
        NextWhen.Text = list.Count == 0 ? "" : list[0].When;
    }

    void RemindAdd_Click(object s, RoutedEventArgs e)
    {
        if (RemindBox.Text.Trim() == "") return;
        if (Reminder.Parse(RemindBox.Text, DateTime.Now) is not { } r)
        {
            RemindHint.Text = "Add a time, such as \u201cin 20m\u201d or \u201cat 5pm\u201d.";
            RemindHint.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
            return;
        }
        Store.Data.Reminders.Add(r);
        Store.Save();
        RemindBox.Text = "";
        RemindHint.Text = "Set for " + r.When;
        RemindHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        RefreshReminders();
    }
    void RemindBox_Key(object s, KeyEventArgs e) { if (e.Key == Key.Enter) RemindAdd_Click(s, e); }
    void RemindDelete_Click(object s, RoutedEventArgs e) { Store.Data.Reminders.Remove((Reminder)((FrameworkElement)s).DataContext); Store.Save(); RefreshReminders(); }

    public void ShowAlert(Reminder r, string text, string sub, bool snooze)
    {
        _alert = r;
        AlertText.Text = text;
        AlertSub.Text = sub;
        AlertSnooze.Visibility = snooze ? Visibility.Visible : Visibility.Collapsed;
        _sticky = false;
        _mode = Mode.Alert;
        _tick.Interval = TimeSpan.FromSeconds(1);
        Stage.Visibility = Visibility.Visible;
        RefreshPill();
        if (!_demo) System.Media.SystemSounds.Exclamation.Play();
        Morph();
        Motion.Ring(AlertBell);
    }

    void AlertDone_Click(object s, RoutedEventArgs e) { if (_alert != null && !_alert.Advance(DateTime.Now)) Store.Data.Reminders.Remove(_alert); EndAlert(); }
    void AlertSnooze_Click(object s, RoutedEventArgs e) { if (_alert != null) _alert.SnoozedTo = DateTime.Now.AddMinutes(5); EndAlert(); }
    void EndAlert()
    {
        _alert = null;
        Store.Save();
        RefreshReminders();
        Collapse();
    }

    void Focus_Click(object s, RoutedEventArgs e)
    {
        SetFocus(_focusEnd == null ? DateTime.Now.AddMinutes(_focusMinutes) : null);
        Tick();
    }
    void SetFocus(DateTime? end)
    {
        _focusEnd = end;
        FocusBtn.Content = _focusEnd == null ? "Start" : "Stop";
        FocusPick.Visibility = _focusEnd == null ? Visibility.Visible : Visibility.Hidden;
    }
    void FocusMore_Click(object s, RoutedEventArgs e) { _focusMinutes = Math.Min(180, _focusMinutes + 5); Tick(); }
    void FocusLess_Click(object s, RoutedEventArgs e) { _focusMinutes = Math.Max(5, _focusMinutes - 5); Tick(); }

    // ---------- sound ----------

    DateTime _lastSync;
    void SyncControls()
    {
        if (_demo) return;
        _lastSync = DateTime.Now;
        _syncMore();
        var v = Audio.Volume;
        var muted = Audio.Muted;
        _syncing = true;
        Vol.IsEnabled = v != null;
        if (!Vol.IsMouseCaptureWithin) Vol.Value = Math.Round((v ?? 0) * 100);
        _syncing = false;
        VolText.Text = muted ? "Off" : $"{Vol.Value:0}%";
        MuteBtn.Content = muted ? "\uE74F" : "\uE767";
        MuteBtn.ToolTip = muted ? "Turn sound on" : "Mute sound";
        ShowMic(Audio.MicMuted);
    }

    public void ShowMic(bool? muted)
    {
        _micMuted = muted == true;
        MicBtn.IsEnabled = muted != null;
        MicGlyph.Text = _micMuted ? "\uF781" : "\uE720";
        MicGlyph.SetResourceReference(TextBlock.ForegroundProperty, _micMuted ? "Alert" : "Ink");
        MicText.Text = muted == null ? "No microphone" : _micMuted ? "Mic is muted" : "Mic is on";
    }

    void Vol_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || _demo) return;
        Audio.Volume = (float)(Vol.Value / 100);
        if (Audio.Muted && Vol.Value > 0) Audio.Muted = false;
        VolText.Text = $"{Vol.Value:0}%";
    }
    void Mute_Click(object s, RoutedEventArgs e) { Audio.Muted = !Audio.Muted; SyncControls(); }
    void Mic_Click(object s, RoutedEventArgs e) => ToggleMic();

    void ToggleMic()
    {
        if (Audio.MicMuted is not { } m) { Peek("No microphone found"); return; }
        Audio.SetMic(!m);
        ShowMic(Audio.MicMuted);
        Peek(_micMuted ? "Mic muted" : "Mic on");
    }

    // ---------- settings ----------

    static SolidColorBrush Hex(string h) => new((Color)ColorConverter.ConvertFromString(h));

    void BuildThemes()
    {
        foreach (var p in Palette)
        {
            var b = new Button { Width = 34, Height = 34, Margin = new(0, 0, 8, 0), Padding = new(0), ToolTip = p.Name, Tag = p.Name, Style = (Style)FindResource("IconBtn") };
            b.Content = new Border { Width = 26, Height = 26, CornerRadius = new(13), Background = Hex(p.Surface), BorderBrush = Hex(p.Accent), BorderThickness = new(3) };
            b.Click += (_, _) => { Set.Theme = p.Name; Store.Save(); ApplySettings(); RefreshMedia(); };
            Themes.Children.Add(b);
        }
    }

    public void ApplySettings()
    {
        var t = Palette.FirstOrDefault(p => p.Name == Set.Theme, Palette[0]);
        var r = Application.Current.Resources;
        (r["Surface"], r["Card"], r["CardHover"], r["Accent"], r["OnAccent"]) = (Hex(t.Surface), Hex(t.Card), Hex(t.Hover), Hex(t.Accent), Hex(t.OnAccent));
        foreach (Button b in Themes.Children)
            if ((string)b.Tag == t.Name) b.SetResourceReference(BackgroundProperty, "CardHover"); else b.Background = Brushes.Transparent;
        (SetFloat.IsChecked, SetHide.IsChecked, SetStrip.IsChecked, SetLyrics.IsChecked) = (Set.Floating, Set.HideFullscreen, Set.StatsStrip, Set.Lyrics);
        SetStart.IsChecked = StartsWithWindows;
        EarL.Visibility = EarR.Visibility = Set.Floating ? Visibility.Collapsed : Visibility.Visible;
        Stage.Margin = new(0, Set.Floating ? 8 : 0, 0, 0);
        Morph(false);
    }

    async void Set_Click(object s, RoutedEventArgs e)
    {
        (Set.Floating, Set.HideFullscreen, Set.StatsStrip, Set.Lyrics) = (SetFloat.IsChecked == true, SetHide.IsChecked == true, SetStrip.IsChecked == true, SetLyrics.IsChecked == true);
        Store.Save();
        ApplySettings();
        await Media.LoadLyrics();
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static bool StartsWithWindows
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("Islet") as string == $"\"{Environment.ProcessPath}\""; }
    }
    void SetStart_Click(object s, RoutedEventArgs e)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (SetStart.IsChecked == true) k.SetValue("Islet", $"\"{Environment.ProcessPath}\""); else k.DeleteValue("Islet", false);
    }

    void Box_Down(object s, MouseButtonEventArgs e) => Focused();
    void Quit_Click(object s, RoutedEventArgs e) => Quit();
    public async void Quit() { StopExtras(); await StopPhone(); Application.Current.Shutdown(); }

    // Used by the self-test to photograph each state.
    public void DemoState(string page) { if (page == "Pill") { _alert = null; _mode = Mode.Pill; RefreshPill(); } else if (page != "Alert") { _mode = Mode.Open; ShowPage(page); } Morph(false); }
    public void DemoToggle() { if (_mode == Mode.Open) Collapse(); else Open(); }
    public void DemoLevels(List<(Native.Screen, int?)> screens, List<AppSound> apps) { ShowBrights(screens); ShowApps(apps); }
    public (double All, double[] Each) DemoAllBright(double v) { _brightAll!.Slider.Value = v; return (_brightAll.Slider.Value, [.. _brights.Values.Select(b => b.Level.Slider.Value)]); }
    public double DemoOneBright(int i, double v) { _brights.Values.ElementAt(i).Level.Slider.Value = v; return _brightAll!.Slider.Value; }
    public bool DemoFull => _fullscreen;
    public (bool Hidden, bool Open) DemoSeen => (_resting, _mode == Mode.Open);
    public (int X, int Y, double Dpi) DemoTop { get { var (x, y) = Native.TopLeft(_hwnd); var d = Native.GetDpiForWindow(_hwnd) / 96.0; return ((int)(x + Width * d / 2), y, d); } }
    public void DemoFocusExpires() { SetFocus(DateTime.Now.AddSeconds(-1)); Tick(); }
    public FrameworkElement DemoRoot => Stage;
}
