using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Devices.Radios;

namespace Islet;

// The pages and services added after the first version. Each page is built the first time it is opened,
// and each service only runs while its switch is on.
public partial class MainWindow
{
    static readonly (string Tag, string Label, string Glyph)[] AllTabs =
    [
        ("Home", "Home", "\uE80F"), ("Clip", "Clipboard", "\uE77F"), ("Shelf", "Shelf", "\uE8B7"), ("Remind", "Reminders", "\uEA8F"), ("Control", "Controls", "\uE9E9"),
        ("Apps", "Apps", "\uF0E2"), ("Widgets", "Widgets", "\uECA5"), ("Inbox", "Notifications", "\uE8BD"), ("Agents", "Agents", "\uE99A"), ("Stream", "Stream", "\uE93E"), ("Web", "Web", "\uE774"),
    ];

    readonly Dictionary<string, Action> _refresh = [];
    readonly FpsMeter _fps = new();
    readonly AgentWatch _agentWatch = new();
    readonly TwitchChat _twitch = new();
    readonly ObsWatch _obs = new();
    readonly ObservableCollection<ChatLine> _chat = [];
    readonly List<DeskWidget> _desk = [];
    readonly TextBlock _pillCall = new() { FontWeight = FontWeights.SemiBold }, _pillRec = new() { FontWeight = FontWeights.SemiBold };
    List<Agent> _agents = [];
    List<Notice>? _notices = [];
    HashSet<uint> _seenNotices = [];
    List<(string Name, int Percent)>? _batteries;
    WeatherNow? _weather;
    (string App, DateTime Since)? _call;
    TaskbarWindow? _bar;
    Drawer? _drawer;
    DateTime _lastExtras, _lastBattery, _lastWeatherTry, _lastPhoto;
    BitmapSource? _photo;
    bool _firstNotices = true, _firstAgents = true;
    int _slow;

    public void DemoExtras()
    {
        var now = DateTime.Now;
        _agents = [new("Claude Code", "islet", AgentState.Working, now, "1"), new("Codex", "website", AgentState.NeedsYou, now.AddMinutes(-2), "2"), new("Claude Code", "notes", AgentState.Done, now.AddMinutes(-31), "3")];
        _notices = [new(1, "Mail", "Lunch on Thursday?", "Are you free at noon? The place on the corner has a table.", now.AddMinutes(-4)), new(2, "Calendar", "Design review", "Starts in 10 minutes", now.AddMinutes(-20))];
        _batteries = [("Headphones", 82), ("Mouse", 35)];
        _weather = new("Lisbon", 17, 19, 11, "Partly cloudy", now);
        _call = ("Demo", now.AddSeconds(-75));
        _chat.Add(new("Sam", "#1E3A8A", "that landing was so clean")); _chat.Add(new("river_otter", "", "gg, one more run before you stop?"));
    }

    void Later(Func<Task> work) { _ = Go(); async Task Go() { try { await work(); } catch (Exception e) { Store.Log(e); } } }

    void InitExtras()
    {
        var right = (StackPanel)PillFocus.Parent;
        foreach (var t in new[] { _pillCall, _pillRec }) { t.Margin = new(8, 0, 0, 0); right.Children.Insert(0, t); }
        _pillCall.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        _pillRec.SetResourceReference(TextBlock.ForegroundProperty, "Alert");
        BuildTabs();
        BuildMoreControls();
        BuildMoreSettings();
        _obs.Changed += () => Dispatcher.BeginInvoke(() => { RefreshPill(); Refresh("Stream"); });
        _twitch.Line += l => Dispatcher.BeginInvoke(() => { _chat.Add(l); while (_chat.Count > 80) _chat.RemoveAt(0); });
        _fps.Stopped += problem => Dispatcher.BeginInvoke(() => { if (problem != null) Peek(problem, 3); if (_fpsBtn != null) _fpsBtn.Content = "Show FPS"; RefreshPill(); });
    }

    void StartExtras()
    {
        if (Set.Agents) _agentWatch.Start();
        if (Set.Obs) Later(() => _obs.Run(Unprotect(Set.ObsSecret)));
        if (!Set.TaskbarReplaces || !Set.Taskbar) Desk.RestoreTaskbars(); // in case Islet was killed while it had one hidden
        if (Set.Taskbar) ShowBar(true);
        foreach (var d in Store.Data.Desk.ToList()) PinToDesk(d);
    }

    void StopExtras()
    {
        _beat.Stop(); _fps.Stop(); _twitch.Stop(); _obs.Stop(); _agentWatch.Stop();
        _drawer?.Close();
        Desk.RestoreTaskbars();
    }

    void Refresh(string page) { if (_mode == Mode.Open && _page == page && _refresh.TryGetValue(page, out var r)) r(); }

    /// Runs once a second from the main timer.
    void ExtrasTick(DateTime now)
    {
        if (_demo || _hwnd == 0 || now - _lastExtras < TimeSpan.FromMilliseconds(950)) return;
        _lastExtras = now;
        _slow++;
        if (Set.CallTimer && _slow % 3 == 0) Later(async () => { var c = await Task.Run(Device.MicInUse); if (c != _call) { _call = c; RefreshPill(); } });
        if (Set.Notifications && _slow % 2 == 0) Later(ReadNotices);
        if (Set.Agents && _agentWatch.Due(now)) Later(ReadAgents);
        if (_bar != null)
        {
            if (Set.TaskbarReplaces) Desk.HideTaskbar(_screen); // Explorer brings it back after Start closes
            _bar.Refresh(_fullscreen);
        }
        if (_desk.Count > 0 || (_mode == Mode.Open && _page == "Widgets"))
        {
            WidgetData(now);
            foreach (var d in _desk) d.Refresh();
        }
        Refresh(_page);
    }

    // ---------- tabs ----------

    void BuildTabs()
    {
        Tabs.Children.Clear();
        foreach (var (tag, label, glyph) in AllTabs)
        {
            if (Set.HiddenTabs.Contains(tag)) continue;
            var text = new TextBlock { Text = label, Margin = new(8, 0, 0, 0) };
            var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            var b = new RadioButton { Tag = tag, ToolTip = label, Style = (Style)FindResource("Tab"), Padding = new(9, 0, 9, 0), Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, text } } };
            text.SetBinding(VisibilityProperty, new Binding("IsChecked") { Source = b, Converter = new BooleanToVisibilityConverter() });
            System.Windows.Automation.AutomationProperties.SetName(b, label);
            b.IsChecked = tag == _page;
            b.Checked += Tab_Checked;
            Tabs.Children.Add(b);
        }
    }

    void EnsurePage(string page)
    {
        if (Pages.Children.OfType<FrameworkElement>().Any(p => p.Name == page + "Page")) return;
        FrameworkElement e = page switch { "Apps" => AppsPage(), "Widgets" => WidgetsPage(), "Inbox" => InboxPage(), "Agents" => AgentsPage(), "Stream" => StreamPage(), _ => WebPage() };
        e.Name = page + "Page";
        Pages.Children.Add(e);
    }

    TextBox Box(string hint, string name, Action enter)
    {
        var t = new TextBox { Tag = hint };
        System.Windows.Automation.AutomationProperties.SetName(t, name);
        t.PreviewMouseLeftButtonDown += Box_Down;
        t.KeyDown += (_, e) => { if (e.Key == Key.Enter) enter(); };
        return t;
    }

    static FrameworkElement Empty(string text, UIElement? action = null)
    {
        var t = Ui.Text(text, "Sub", 13);
        (t.TextWrapping, t.TextAlignment) = (TextWrapping.Wrap, TextAlignment.Center);
        var s = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 400, Children = { t } };
        if (action is FrameworkElement f) { f.HorizontalAlignment = HorizontalAlignment.Center; f.Margin = new(0, 12, 0, 0); s.Children.Add(f); }
        return s;
    }

    static ScrollViewer Scroll(UIElement e) => new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = e };

    // ---------- apps ----------

    List<AppEntry> _apps = [];

    FrameworkElement AppsPage()
    {
        var grid = new WrapPanel();
        TextBox box = null!;
        List<AppEntry> Shown()
        {
            var q = box.Text.Trim();
            if (q != "") return [.. _apps.Where(a => a.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)).OrderBy(a => !a.Name.StartsWith(q, StringComparison.CurrentCultureIgnoreCase)).Take(18)];
            return Set.PinnedApps.Count > 0 ? Set.PinnedApps : [.. _apps.Take(18)];
        }
        void Launch(AppEntry a) { Apps.Launch(a.Id); box.Text = ""; Collapse(); }
        box = Box("Find an app", "Find an app", () => { if (Shown() is [var a, ..]) Launch(a); });
        void Fill()
        {
            grid.Children.Clear();
            foreach (var a in Shown())
            {
                var pinned = Set.PinnedApps.Any(p => p.Id == a.Id);
                var name = Ui.Text(a.Name, "", 12);
                (name.TextAlignment, name.Margin) = (TextAlignment.Center, new(0, 6, 0, 0));
                var open = Ui.Btn(new StackPanel { Children = { new Image { Source = Apps.Icon(a.Id), Width = 32, Height = 32 }, name } }, "BtnBase", () => Launch(a), a.Name);
                (open.Width, open.Height, open.Padding, open.HorizontalContentAlignment) = (98, 80, new(6, 8, 6, 6), HorizontalAlignment.Stretch);
                var pin = Ui.Btn(pinned ? "\uE77A" : "\uE718", "IconBtn", () =>
                {
                    if (pinned) Set.PinnedApps.RemoveAll(p => p.Id == a.Id); else Set.PinnedApps.Add(a);
                    Store.Save(); Fill(); _bar?.ShowPins();
                }, pinned ? "Unpin" : "Pin");
                (pin.Width, pin.Height, pin.FontSize, pin.HorizontalAlignment, pin.VerticalAlignment) = (22, 22, 10, HorizontalAlignment.Right, VerticalAlignment.Top);
                grid.Children.Add(new Grid { Margin = new(0, 0, 6, 6), Children = { open, pin } });
            }
            if (grid.Children.Count == 0 && _apps.Count > 0) grid.Children.Add(Ui.At(Ui.Text("No app with that name.", "Sub", 13), 2, 6));
        }
        box.TextChanged += (_, _) => Fill();
        Later(async () =>
        {
            var done = new TaskCompletionSource<List<AppEntry>>();
            var t = new Thread(() => { try { done.SetResult(Apps.All()); } catch (Exception e) { done.SetException(e); } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            _apps = await done.Task;
            Fill();
        });
        Fill();
        return new DockPanel { Height = 300, Children = { Ui.Dock(Ui.At(box, 0, 0, 0, 10), Dock.Top), Scroll(grid) } };
    }

    // ---------- widgets ----------

    static readonly string[] Kinds = ["Clock", "World clock", "Weather", "To-do", "Photo", "Batteries", "PC stats"];

    void WidgetData(DateTime now)
    {
        var shown = _mode == Mode.Open && _page == "Widgets";
        bool Need(string k) => shown || _desk.Any(d => d.Spot.Kind == k);
        if (Need("Batteries") && now - _lastBattery > TimeSpan.FromMinutes(5)) { _lastBattery = now; Later(async () => _batteries = await Device.Batteries()); }
        if (Need("Weather") && Set.City != "" && (_weather == null || now - _weather.At > TimeSpan.FromMinutes(30)) && now - _lastWeatherTry > TimeSpan.FromMinutes(2))
        {
            _lastWeatherTry = now;
            Later(async () => _weather = await WeatherNow.Load(Set.City, Set.Lat, Set.Lon));
        }
        if (Need("PC stats") && now - _lastSample > TimeSpan.FromMilliseconds(950)) _ = TakeSample();
        if (Need("Photo") && Set.PhotoFolder != "" && now - _lastPhoto > TimeSpan.FromMinutes(5)) { _lastPhoto = now; Later(async () => _photo = await Task.Run(NextPhoto)); }
    }

    static BitmapSource? NextPhoto()
    {
        if (!Directory.Exists(Set.PhotoFolder)) return null;
        var all = Directory.EnumerateFiles(Set.PhotoFolder).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp").Take(3000).ToList();
        if (all.Count == 0) return null;
        var b = new BitmapImage();
        b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 400; b.UriSource = new(all[Random.Shared.Next(all.Count)]); b.EndInit();
        b.Freeze();
        return b;
    }

    /// The same view is used inside the island and on the desktop.
    (FrameworkElement View, Action Refresh) Widget(string kind)
    {
        var body = new StackPanel();
        Action refresh;
        void Rows(IEnumerable<(string L, string R)> rows)
        {
            body.Children.Clear();
            foreach (var (l, r) in rows) body.Children.Add(new DockPanel { Margin = new(0, 2, 0, 2), Children = { Ui.Dock(new TextBlock { Text = r, FontWeight = FontWeights.SemiBold, Margin = new(8, 0, 0, 0) }, Dock.Right), new TextBlock { Text = l } } });
        }
        void Note(string s) { body.Children.Clear(); var t = Ui.Text(s, "Sub"); t.TextWrapping = TextWrapping.Wrap; body.Children.Add(t); }
        string? last = null; // nothing drawn yet, so even an empty state gets its hint
        bool Same(string now) { if (now == last) return true; last = now; return false; }
        switch (kind)
        {
            case "Clock":
                var big = Ui.Text("", "", 34); big.FontWeight = FontWeights.SemiBold;
                var day = Ui.Text("", "Sub");
                body.Children.Add(big); body.Children.Add(day);
                refresh = () => (big.Text, day.Text) = (DateTime.Now.ToString("t"), DateTime.Now.ToString("dddd") + ", " + DateTime.Now.ToString("M"));
                break;
            case "World clock":
                refresh = () =>
                {
                    if (Same(string.Join(",", Set.Clocks) + DateTime.Now.ToString("t"))) return;
                    if (Set.Clocks.Count == 0) { Note("Add a city below to see its time."); return; }
                    Rows(Set.Clocks.Select(c => c.Split('|')).Where(c => c.Length == 2 && TimeZoneInfo.TryFindSystemTimeZoneById(c[1], out _)).Select(c => (c[0], TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.Now, c[1]).ToString("t"))));
                };
                break;
            case "Weather":
                refresh = () =>
                {
                    if (Same(Set.City + _weather)) return;
                    if (Set.City == "") { Note("Add your city below. It is sent to open-meteo.com to get the forecast."); return; }
                    if (_weather is not { } w) { Note("Getting the forecast for " + Set.City); return; }
                    body.Children.Clear();
                    var t = Ui.Text($"{w.Temp:0}°", "", 34); t.FontWeight = FontWeights.SemiBold;
                    body.Children.Add(t);
                    body.Children.Add(new TextBlock { Text = w.Sky });
                    body.Children.Add(Ui.Text($"{w.City}, {w.Low:0}° to {w.High:0}°", "Sub"));
                };
                break;
            case "To-do":
                refresh = () =>
                {
                    if (Same(string.Join("\n", Store.Data.Todos.Select(t => t.Text + t.Done)) + "!")) return;
                    if (Store.Data.Todos.Count == 0) { Note("Nothing to do. Add something below."); return; }
                    body.Children.Clear();
                    foreach (var t in Store.Data.Todos.Take(8))
                    {
                        var b = Ui.Btn(new DockPanel { Children = { Ui.Dock(Ui.At(Ui.Glyph(t.Done ? "\uE73E" : "\uE739", 13), 0, 0, 8), Dock.Left), new TextBlock { Text = t.Text, TextDecorations = t.Done ? TextDecorations.Strikethrough : null, Opacity = t.Done ? 0.6 : 1 } } }, "BtnBase",
                            () => { if (t.Done) Store.Data.Todos.Remove(t); else t.Done = true; Store.Save(); RefreshWidgets(); }, t.Done ? "Remove " + t.Text : "Done: " + t.Text);
                        (b.HorizontalContentAlignment, b.Padding, b.Background) = (HorizontalAlignment.Stretch, new(0, 3, 0, 3), Brushes.Transparent);
                        body.Children.Add(b);
                    }
                };
                break;
            case "Photo":
                refresh = () =>
                {
                    if (Same(Set.PhotoFolder + _photo?.GetHashCode())) return;
                    if (_photo == null) { Note(Set.PhotoFolder == "" ? "Pick a folder of photos below." : "Looking for photos in that folder."); return; }
                    body.Children.Clear();
                    body.Children.Add(new Border { Height = 92, CornerRadius = new(8), Background = new ImageBrush(_photo) { Stretch = Stretch.UniformToFill } });
                };
                break;
            case "Batteries":
                refresh = () =>
                {
                    if (Same(_batteries == null ? "?" : string.Join(",", _batteries))) return;
                    if (_batteries == null) Note("Looking for devices.");
                    else if (_batteries.Count == 0) Note("No connected Bluetooth device reports its battery.");
                    else Rows(_batteries.Select(b => (b.Name, b.Percent + "%")));
                };
                break;
            default:
                refresh = () =>
                {
                    if (_sample is not { } s) { Note("Reading."); return; }
                    Rows(new[] { ("Processor", $"{s.Cpu:0}%"), ("Graphics", (s.Gpu is { } g ? $"{g:0}%" : "n/a") + (s.GpuTemp is { } c ? $", {c:0}°C" : "")), ("Memory", $"{s.RamUsedGb:0.0} GB") });
                };
                break;
        }
        var title = Ui.At(Ui.Text(kind, "Sub"), 0, 0, 0, 6);
        return (new StackPanel { Children = { title, body } }, refresh);
    }

    void RefreshWidgets() { Refresh("Widgets"); foreach (var d in _desk) d.Refresh(); }

    void PinToDesk(DeskSpot spot)
    {
        var (view, refresh) = Widget(spot.Kind);
        view.Width = 180;
        var card = Ui.Card(view, 16);
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        var w = new DeskWidget(spot, card, refresh, x => { x.Close(); _desk.Remove(x); Store.Data.Desk.Remove(x.Spot); Store.Save(); });
        _desk.Add(w);
        w.Show();
    }

    FrameworkElement WidgetsPage()
    {
        var wrap = new WrapPanel();
        var refreshers = new List<Action>();
        foreach (var kind in Kinds)
        {
            var (view, refresh) = Widget(kind);
            refreshers.Add(refresh);
            var pin = Ui.Btn("\uE718", "IconBtn", () =>
            {
                var s = Native.Pick(Set.Monitor);
                var spot = new DeskSpot { Kind = kind, X = s.Work.L + 40 + 30 * _desk.Count, Y = s.Work.T + 380 + 30 * _desk.Count };
                Store.Data.Desk.Add(spot); Store.Save(); PinToDesk(spot);
                Collapse();
            }, "Put on the desktop");
            (pin.Width, pin.Height, pin.FontSize, pin.HorizontalAlignment, pin.VerticalAlignment, pin.Margin) = (24, 24, 11, HorizontalAlignment.Right, VerticalAlignment.Top, new(0, -6, -6, 0));
            var c = Ui.Card(new Grid { Children = { view, pin } });
            (c.Width, c.Height, c.Margin) = (202, 140, new(0, 0, 8, 8));
            wrap.Children.Add(c);
        }
        _refresh["Widgets"] = () => refreshers.ForEach(r => r());
        _refresh["Widgets"]();

        // One box adds whatever is chosen on its left.
        var note = Ui.At(Ui.Text("", "Sub"), 2, 6);
        TextBox box = null!;
        var mode = "To-do";
        async Task Add()
        {
            var text = box.Text.Trim();
            if (text == "") return;
            note.Text = "";
            if (mode == "To-do") Store.Data.Todos.Add(new() { Text = text });
            else if (mode == "City time")
            {
                var z = TimeZoneInfo.GetSystemTimeZones().FirstOrDefault(z => z.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase) || z.Id.Contains(text, StringComparison.OrdinalIgnoreCase));
                if (z == null) { note.Text = "No time zone lists that city. Try a bigger one nearby."; return; }
                var entry = char.ToUpper(text[0]) + text[1..] + "|" + z.Id;
                if (!Set.Clocks.Remove(entry)) Set.Clocks.Add(entry); // adding a city twice removes it
            }
            else
            {
                try
                {
                    if (await WeatherNow.Find(text) is not { } p) { note.Text = "Couldn't find that city."; return; }
                    (Set.City, Set.Lat, Set.Lon, _weather, _lastWeatherTry) = (p.Name, p.Lat, p.Lon, null, default);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { note.Text = "The weather service can't be reached right now."; return; }
            }
            box.Text = "";
            Store.Save();
            RefreshWidgets();
        }
        box = Box("Add a to-do", "Add to widgets", () => Later(Add));
        var pick = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 0, 8, 0) };
        foreach (var (m, hint) in new[] { ("To-do", "Add a to-do"), ("City time", "City, such as Tokyo"), ("Weather", "Your city") })
        {
            var b = new RadioButton { Content = m, GroupName = "add", Style = (Style)FindResource("Tab"), IsChecked = m == mode, Height = 34 };
            b.GroupName = "add";
            b.Checked += (_, _) => (mode, box.Tag, note.Text) = (m, hint, "");
            pick.Children.Add(b);
        }
        var photos = Ui.At(Ui.Btn("Photo folder", "TextBtn", () =>
        {
            var d = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder of photos" };
            _sticky = true;
            if (d.ShowDialog() == true) { (Set.PhotoFolder, _photo, _lastPhoto) = (d.FolderName, null, default); Store.Save(); }
        }), 8);
        var row = new DockPanel { Margin = new(0, 10, 0, 0), Children = { Ui.Dock(pick, Dock.Left), Ui.Dock(photos, Dock.Right), box } };
        return new DockPanel { Height = 344, Children = { Ui.Dock(note, Dock.Bottom), Ui.Dock(row, Dock.Bottom), Scroll(wrap) } };
    }

    // ---------- notifications ----------

    async Task ReadNotices()
    {
        var list = await Notices.Read();
        if (list != null)
        {
            var fresh = list.Where(n => !_seenNotices.Contains(n.Id)).ToList();
            _seenNotices = [.. list.Select(n => n.Id)];
            if (!_firstNotices && fresh is [var n, ..]) Peek(n.Title == n.App ? n.App : $"{n.App}: {n.Title}", 4);
            _firstNotices = false;
        }
        _notices = list;
        Refresh("Inbox");
    }

    FrameworkElement InboxPage()
    {
        var host = new Grid { Height = 260 };
        var last = "";
        _refresh["Inbox"] = () =>
        {
            var key = $"{Set.Notifications}|{(_notices == null ? "no" : string.Join(",", _notices.Select(n => n.Id)))}";
            if (key == last) return;
            last = key;
            host.Children.Clear();
            if (!Set.Notifications)
                host.Children.Add(Empty("See your Windows notifications here. They are only read on this PC and never saved.", Ui.Btn("Turn on", "Primary", () => Later(async () =>
                {
                    Set.Notifications = true; Store.Save();
                    await Notices.Ask();
                    await ReadNotices();
                    Refresh("Inbox");
                }))));
            else if (_notices == null) host.Children.Add(Empty("Windows is blocking this. Allow desktop apps to read notifications in Windows privacy settings.", Ui.Btn("Open settings", "TextBtn", () => Device.OpenSettings("privacy-notifications"))));
            else if (_notices.Count == 0) host.Children.Add(Empty("You're all caught up."));
            else
            {
                var s = new StackPanel();
                foreach (var n in _notices.Take(40))
                {
                    var t = new StackPanel { Children = { new TextBlock { Text = n.Title, FontWeight = FontWeights.SemiBold } } };
                    if (n.Body != "") t.Children.Add(new TextBlock { Text = n.Body, TextWrapping = TextWrapping.Wrap, MaxHeight = 36 });
                    t.Children.Add(Ui.Text(n.Meta, "Sub"));
                    s.Children.Add(Ui.At(Ui.Card(new DockPanel { Children = { Ui.Dock(Ui.Btn("\uE711", "IconBtn", () => { Notices.Dismiss(n.Id); _notices?.Remove(n); Refresh("Inbox"); }, "Dismiss"), Dock.Right), t } }, 10), 0, 0, 6, 6));
                }
                host.Children.Add(Scroll(s));
            }
        };
        _refresh["Inbox"]();
        return host;
    }

    // ---------- agents ----------

    async Task ReadAgents()
    {
        var was = _agents.ToDictionary(a => a.Key, a => a.State);
        var now = DateTime.Now;
        _agents = await Task.Run(() => AgentWatch.Scan(now));
        if (!_firstAgents && _agents.FirstOrDefault(a => a.State != AgentState.Working && was.TryGetValue(a.Key, out var w) && w == AgentState.Working) is { } hit)
            Peek($"{hit.Tool}{(hit.Project == "" ? "" : ", " + hit.Project)}: {hit.Says.ToLowerInvariant()}", 4);
        _firstAgents = false;
        Refresh("Agents");
    }

    FrameworkElement AgentsPage()
    {
        var host = new Grid { Height = 220 };
        var last = "";
        _refresh["Agents"] = () =>
        {
            var key = Set.Agents + string.Join(",", _agents) + DateTime.Now.ToString("t");
            if (key == last) return;
            last = key;
            host.Children.Clear();
            if (!Set.Agents)
                host.Children.Add(Empty("See when Claude Code or Codex is working, finished, or may need your OK. Islet reads the logs they keep on this PC and changes nothing.",
                    Ui.Btn("Turn on", "Primary", () => { Set.Agents = true; Store.Save(); _agentWatch.Start(); Later(ReadAgents); })));
            else if (_agents.Count == 0) host.Children.Add(Empty("No agents in the last three hours."));
            else
            {
                var s = new StackPanel();
                foreach (var a in _agents)
                {
                    var dot = new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Margin = new(2, 0, 12, 0) };
                    dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, a.State switch { AgentState.Working => "Accent", AgentState.NeedsYou => "Alert", _ => "Muted" });
                    var t = new StackPanel { Children = { new TextBlock { Text = a.Project == "" ? a.Tool : a.Project, FontWeight = FontWeights.SemiBold }, Ui.Text($"{a.Tool}, last active {a.At:t}", "Sub") } };
                    var says = new TextBlock { Text = a.Says, VerticalAlignment = VerticalAlignment.Center };
                    s.Children.Add(Ui.At(Ui.Card(new DockPanel { Children = { Ui.Dock(dot, Dock.Left), Ui.Dock(says, Dock.Right), t } }, 10), 0, 0, 6, 6));
                }
                host.Children.Add(Scroll(s));
            }
        };
        _refresh["Agents"]();
        return host;
    }

    // ---------- streaming ----------

    static string Protect(string s) => s == "" ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
    static string Unprotect(string s)
    {
        try { return s == "" ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
    }

    FrameworkElement StreamPage()
    {
        var status = Ui.At(Ui.Text("", "Sub"), 2, 6, 0, 6);
        TextBox box = null!;
        var watching = false;
        Button go = null!;
        void Connect()
        {
            if (watching) { _twitch.Stop(); watching = false; status.Text = ""; go.Content = "Watch"; return; }
            var t = box.Text.Trim();
            if (t == "") return;
            if (t.Contains("youtu", StringComparison.OrdinalIgnoreCase))
            {
                var id = System.Text.RegularExpressions.Regex.Match(t, @"(?:v=|youtu\.be/|live/)([\w-]{11})");
                if (id.Success) OpenDrawer(new($"https://www.youtube.com/live_chat?is_popout=1&v={id.Groups[1].Value}"), 380, 560); else status.Text = "Paste the link of the live video itself.";
                return;
            }
            (Set.Twitch, watching, go.Content, status.Text) = (t, true, "Stop", "Connecting");
            Store.Save();
            _chat.Clear();
            Later(() => _twitch.Run(t));
        }
        box = Box("Twitch channel, or a YouTube live link", "Stream chat source", Connect);
        box.Text = Set.Twitch;
        go = Ui.At(Ui.Btn("Watch", "Primary", Connect), 8);
        _twitch.Status += s => Dispatcher.BeginInvoke(() => { if (watching) status.Text = s; });

        var lines = new StackPanel();
        var scroll = Scroll(lines);
        void Add(ChatLine l)
        {
            var who = new System.Windows.Documents.Run(l.Who + "  ") { FontWeight = FontWeights.SemiBold };
            if (l.Color != "") { var c = (Color)ColorConverter.ConvertFromString(l.Color); who.Foreground = new SolidColorBrush(Color.FromRgb((byte)(c.R / 2 + 127), (byte)(c.G / 2 + 127), (byte)(c.B / 2 + 127))); } // lifted so dark names stay readable
            else who.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Accent");
            lines.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None, Margin = new(2, 2, 8, 2), Inlines = { who, new System.Windows.Documents.Run(l.Text) } });
            while (lines.Children.Count > 80) lines.Children.RemoveAt(0);
            if (!scroll.IsMouseOver) scroll.ScrollToEnd();
        }
        foreach (var l in _chat) Add(l);
        _chat.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) lines.Children.Clear();
            else if (e.NewItems != null) foreach (ChatLine l in e.NewItems) Add(l);
        };

        var obsState = Ui.Text("", "Sub");
        obsState.TextWrapping = TextWrapping.Wrap;
        var pass = new PasswordBox { Height = 30, Padding = new(0, 6, 0, 0), BorderThickness = new(0), Background = Brushes.Transparent };
        var passBox = new Border { Child = pass, CornerRadius = new(10), Padding = new(10, 0, 10, 0), Margin = new(0, 8, 0, 0) };
        passBox.SetResourceReference(Border.BackgroundProperty, "CardHover"); pass.SetResourceReference(ForegroundProperty, "Ink"); pass.SetResourceReference(PasswordBox.CaretBrushProperty, "Ink");
        System.Windows.Automation.AutomationProperties.SetName(pass, "OBS WebSocket password");
        pass.PreviewMouseLeftButtonDown += Box_Down;
        var obsBtn = Ui.At(Ui.Btn("", "TextBtn", () =>
        {
            Set.Obs = !Set.Obs;
            if (Set.Obs) { if (pass.Password != "") Set.ObsSecret = Protect(pass.Password); pass.Clear(); Later(() => _obs.Run(Unprotect(Set.ObsSecret))); } else _obs.Stop();
            Store.Save(); RefreshPill(); _refresh["Stream"]();
        }), 0, 8);
        obsBtn.SetResourceReference(BackgroundProperty, "CardHover");
        _refresh["Stream"] = () =>
        {
            obsBtn.Content = Set.Obs ? "Disconnect" : "Connect";
            passBox.Visibility = Set.Obs ? Visibility.Collapsed : Visibility.Visible;
            obsState.Text = Set.Obs ? (_obs.RecordingSince is { } t ? "Recording for " + Span(DateTime.Now - t) : _obs.State) : "Shows a REC timer in the island. In OBS, turn on Tools, WebSocket Server Settings, and enter its password.";
        };
        _refresh["Stream"]();
        var obs = Ui.Card(new StackPanel { Children = { Ui.At(Ui.Text("OBS", "Head"), 0, 0, 0, 4), obsState, passBox, obsBtn } });
        (obs.Width, obs.Margin) = (196, new(14, 0, 0, 0));
        var chat = new DockPanel { Children = { Ui.Dock(new DockPanel { Children = { Ui.Dock(go, Dock.Right), box } }, Dock.Top), Ui.Dock(status, Dock.Top), scroll } };
        return new DockPanel { Height = 280, Children = { Ui.Dock(obs, Dock.Right), chat } };
    }

    // ---------- web drawer ----------

    void OpenDrawer(Uri u, double w = 900, double h = 640)
    {
        _drawer?.Close();
        var d = _drawer = new Drawer(u, w, h);
        d.Closed += (_, _) => { if (_drawer == d) _drawer = null; TidySoon(); };
        Collapse();
        d.PlaceUnder(_hwnd);
        d.Show();
        d.Activate();
    }

    FrameworkElement WebPage()
    {
        var note = Ui.At(Ui.Text("The browser part only loads while a page is open.", "Sub"), 2, 6, 0, 8);
        var list = new WrapPanel();
        TextBox box = null!;
        void Fill()
        {
            list.Children.Clear();
            foreach (var s in Set.Sites)
            {
                if (Drawer.Clean(s) is not { } u) continue;
                var open = Ui.Btn(new TextBlock { Text = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host, MaxWidth = 220 }, "TextBtn", () => OpenDrawer(u), "Open " + s);
                var del = Ui.Btn("\uE711", "IconBtn", () => { Set.Sites.Remove(s); Store.Save(); Fill(); }, "Remove " + u.Host);
                (del.Width, del.FontSize) = (26, 9);
                list.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 0, 8, 8), Children = { open, del } });
            }
        }
        void Go(bool pin)
        {
            if (Drawer.Clean(box.Text) is not { } u) { note.Text = "Type a web address, such as wikipedia.org."; return; }
            if (pin) { if (!Set.Sites.Contains(u.AbsoluteUri)) Set.Sites.Add(u.AbsoluteUri); Store.Save(); Fill(); box.Text = ""; } else OpenDrawer(u);
        }
        box = Box("Web address", "Web address", () => Go(false));
        Fill();
        return new DockPanel { Height = 170, Children = {
            Ui.Dock(new DockPanel { Children = { Ui.Dock(Ui.At(Ui.Btn("Pin", "TextBtn", () => Go(true), "Pin this site"), 8), Dock.Right), Ui.Dock(Ui.At(Ui.Btn("Open", "Primary", () => Go(false)), 8), Dock.Right), box } }, Dock.Top),
            Ui.Dock(note, Dock.Top), Scroll(list) } };
    }

    // ---------- more controls ----------

    Button? _fpsBtn;
    Action _syncMore = () => { };
    DateTime _lastMore;

    /// A label, a slider and its percentage. `moved` only hears about the user's own changes.
    sealed class Level
    {
        public readonly Slider Slider = new() { Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 4, 0) };
        public readonly TextBlock Text = new() { Width = 38, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        public readonly DockPanel Row;
        bool _quiet;
        public Level(UIElement lead, string name, Action<double> moved)
        {
            System.Windows.Automation.AutomationProperties.SetName(Slider, name);
            System.Windows.Documents.Typography.SetNumeralAlignment(Text, FontNumeralAlignment.Tabular);
            Row = new() { Height = 34, Children = { Ui.Dock(lead, Dock.Left), Ui.Dock(Text, Dock.Right), Slider } };
            Slider.ValueChanged += (_, _) => { Text.Text = $"{Slider.Value:0}%"; if (!_quiet) moved(Slider.Value); };
        }
        public void Show(double v) { _quiet = true; Slider.Value = v; _quiet = false; Text.Text = $"{v:0}%"; }
    }

    static Border LevelCard(string title, StackPanel rows)
    {
        var c = Ui.Card(new DockPanel { Children = { Ui.Dock(Ui.At(Ui.Text(title, "Sub"), 0, 0, 0, 2), Dock.Top), Scroll(rows) } }, 0);
        (c.Height, c.Padding) = (146, new(14, 10, 8, 8));
        return c;
    }

    // Brightness: one slider per monitor, plus one that moves them all.
    readonly StackPanel _brightRows = new();
    readonly Dictionary<string, (IntPtr Handle, Level Level)> _brights = [];
    readonly Dictionary<IntPtr, int> _brightWant = [];
    readonly DispatcherTimer _brightDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };
    Level? _brightAll;
    bool _brightBusy;

    void WantBright(IntPtr monitor, double v) { if (_demo) return; _brightWant[monitor] = (int)v; _brightDelay.Stop(); _brightDelay.Start(); }

    void SendBright()
    {
        if (_brightBusy) return; // the timer tries again
        _brightDelay.Stop();
        var todo = _brightWant.ToList();
        _brightWant.Clear();
        _brightBusy = true;
        Later(async () => { try { await Task.Run(() => { foreach (var (m, v) in todo) Device.SetBrightness(m, v); }); } finally { _brightBusy = false; } });
    }

    void ShowBrights(List<(Native.Screen Screen, int? Percent)> all)
    {
        if (!all.Select(x => (x.Screen.Device, x.Screen.Handle)).SequenceEqual(_brights.Select(x => (x.Key, x.Value.Handle))))
        {
            _brightRows.Children.Clear();
            _brights.Clear();
            _brightAll = null;
            TextBlock Label(string s) => new() { Text = s, Width = 58, VerticalAlignment = VerticalAlignment.Center };
            if (all.Count > 1)
            {
                _brightAll = new(Label("All"), "Brightness of all monitors", v =>
                {
                    foreach (var (m, l) in _brights.Values) if (l.Slider.IsEnabled) { l.Show(v); WantBright(m, v); }
                });
                _brightRows.Children.Add(_brightAll.Row);
            }
            var i = 0;
            foreach (var (s, _) in all)
            {
                var l = new Level(Label($"{++i}{(s.Primary ? ", main" : "")}"), "Brightness of monitor " + i, v => { WantBright(s.Handle, v); Average(); });
                _brights[s.Device] = (s.Handle, l);
                _brightRows.Children.Add(l.Row);
            }
        }
        foreach (var (s, v) in all)
        {
            var l = _brights[s.Device].Level;
            l.Slider.IsEnabled = v != null;
            l.Row.ToolTip = v == null ? "This monitor doesn't accept brightness commands. Its menu may have a DDC/CI setting." : null;
            if (v is { } x) l.Show(x); else l.Text.Text = "n/a";
        }
        Average();
    }

    void Average()
    {
        if (_brightAll == null) return;
        var on = _brights.Values.Where(x => x.Level.Slider.IsEnabled).Select(x => x.Level.Slider.Value).ToList();
        _brightAll.Slider.IsEnabled = on.Count > 0;
        if (on.Count > 0) _brightAll.Show(on.Average()); else _brightAll.Text.Text = "n/a";
    }

    // Volume: the master slider is at the top of the page, this is one slider per app.
    readonly StackPanel _appRows = new();
    readonly Dictionary<string, (Level Level, Button Mute)> _appLevels = [];
    readonly Dictionary<string, AppSound> _appNow = [];
    readonly Dictionary<string, (float? Volume, bool? Muted)> _appWant = [];
    static readonly Dictionary<string, ImageSource?> AppIcons = [];
    bool _appBusy;

    void WantApp(string key, float? volume, bool? muted)
    {
        if (_demo) return;
        var old = _appWant.GetValueOrDefault(key);
        _appWant[key] = (volume ?? old.Volume, muted ?? old.Muted);
        if (!_appBusy) SyncApps();
    }

    /// Sends what the user changed, then reads everything back. Only one of these runs at a time.
    void SyncApps()
    {
        if (_appBusy || _demo) return;
        _appBusy = true;
        Later(async () =>
        {
            try
            {
                List<AppSound> now;
                do
                {
                    var todo = _appWant.ToList();
                    _appWant.Clear();
                    now = await Task.Run(() => { foreach (var (k, w) in todo) Mixer.Set(k, w.Volume, w.Muted); return Mixer.Read(); });
                } while (_appWant.Count > 0);
                ShowApps(now);
            }
            finally { _appBusy = false; }
        });
    }

    void ShowApps(List<AppSound> all)
    {
        if (_appLevels.Values.Any(a => a.Level.Slider.IsMouseCaptureWithin)) return; // don't move things under the user's hand
        _appNow.Clear();
        foreach (var a in all) _appNow[a.Key] = a;
        if (!all.Select(a => a.Key).SequenceEqual(_appLevels.Keys))
        {
            _appRows.Children.Clear();
            _appLevels.Clear();
            foreach (var a in all)
            {
                var key = a.Key;
                if (!AppIcons.TryGetValue(key, out var icon)) AppIcons[key] = icon = key == Mixer.SystemKey ? null : Native.FileIcon(key);
                var mute = Ui.Btn(icon != null ? new Image { Source = icon, Width = 18, Height = 18 } : Ui.Glyph("\uE767"), "IconBtn", () => WantApp(key, null, !_appNow[key].Muted));
                var name = new TextBlock { Text = a.Name, ToolTip = a.Name, Width = 92, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 0, 0) };
                var l = new Level(new StackPanel { Orientation = Orientation.Horizontal, Children = { mute, name } }, "Volume of " + a.Name, v => WantApp(key, (float)(v / 100), v > 0 ? false : null));
                l.Row.Margin = new(-6, 0, 0, 0);
                _appLevels[key] = (l, mute);
                _appRows.Children.Add(l.Row);
            }
            if (all.Count == 0) _appRows.Children.Add(Ui.At(Ui.Text("Apps appear here while they have sound open.", "Sub"), 0, 8));
        }
        foreach (var a in all)
        {
            var (l, mute) = _appLevels[a.Key];
            l.Show(Math.Round(a.Volume * 100));
            if (a.Muted) l.Text.Text = "Off";
            mute.Opacity = a.Muted ? 0.35 : 1;
            var tip = (a.Muted ? "Turn on " : "Mute ") + a.Name;
            mute.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(mute, tip);
        }
    }

    void BuildMoreControls()
    {
        _brightDelay.Tick += (_, _) => SendBright();
        var levels = new Grid { Margin = new(0, 10, 0, 0), ColumnDefinitions = { new() { Width = new(1, GridUnitType.Star) }, new() { Width = new(10) }, new() { Width = new(1.35, GridUnitType.Star) } } };
        var (bright, apps) = (LevelCard("Brightness", _brightRows), LevelCard("App volume", _appRows));
        Grid.SetColumn(apps, 2);
        levels.Children.Add(bright);
        levels.Children.Add(apps);
        ControlPage.Children.Insert(1, levels);

        var row = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new(0, 10, -8, 0) };
        Button Chip(string label, string tip, Action a) { var b = Ui.At(Ui.Btn(label, "TextBtn", a, tip), 0, 0, 8); b.Padding = new(4, 0, 4, 0); row.Children.Add(b); return b; }
        async Task Flip(RadioKind k)
        {
            if (await Device.FindRadio(k) is not { } r) return;
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) { Device.OpenSettings("privacy-radios"); return; }
            await r.SetStateAsync(r.State == RadioState.On ? RadioState.Off : RadioState.On);
            _lastMore = default;
            _syncMore();
        }
        var wifi = Chip("Wi-Fi", "Turn Wi-Fi on or off", () => Later(() => Flip(RadioKind.WiFi)));
        var bt = Chip("Bluetooth", "Turn Bluetooth on or off", () => Later(() => Flip(RadioKind.Bluetooth)));
        var power = Chip("Power mode", "Change power mode", () => { Device.NextPowerMode(); _lastMore = default; _syncMore(); });
        Chip("Night light", "Open night light settings", () => Device.OpenSettings("nightlight"));
        Chip("Focus", "Open focus settings", () => Device.OpenSettings("focus"));
        _fpsBtn = Chip("Show FPS", "Counts frames of the app in front. Windows may ask for permission.", () =>
        {
            if (_fps.On) { _fps.Stop(); return; }
            _fpsBtn!.Content = "Hide FPS";
            Later(_fps.Start);
        });
        ControlPage.Children.Add(row);
        ControlPage.Height = 330;

        void Lit(Button b, string name, RadioState? s)
        {
            b.Content = s == null ? "No " + name : name + (s == RadioState.On ? " on" : " off");
            b.IsEnabled = s != null;
        }
        _syncMore = () =>
        {
            if (_demo) return;
            SyncApps();
            if (DateTime.Now - _lastMore < TimeSpan.FromSeconds(6)) return;
            _lastMore = DateTime.Now;
            power.Content = Device.PowerMode;
            Later(async () =>
            {
                Lit(wifi, "Wi-Fi", (await Device.FindRadio(RadioKind.WiFi))?.State);
                Lit(bt, "Bluetooth", (await Device.FindRadio(RadioKind.Bluetooth))?.State);
                var read = await Task.Run(() => Native.Screens().Select(x => (x, Device.GetBrightness(x.Handle))).ToList());
                if (_brightWant.Count > 0 || _brightBusy || _brightRows.IsMouseCaptureWithin) return; // the user is changing it
                ShowBrights(read);
            });
        };
    }

    // ---------- more settings ----------

    void ShowBar(bool on)
    {
        if (on && _bar == null) { _bar = new TaskbarWindow(); _bar.Show(); }
        if (!on) { _bar?.Close(); _bar = null; }
        if (on && Set.TaskbarReplaces) Desk.HideTaskbar(_screen); else Desk.RestoreTaskbars();
    }

    void BuildMoreSettings()
    {
        var into = TopSettings; // monitor and OLED come before the theme, the rest after
        void Head(string s) => into.Children.Add(Ui.At(Ui.Text(s, "Head"), 0, 18, 0, 6));
        void Add(UIElement e) => into.Children.Add(e);
        void Save() { Store.Save(); RefreshPill(); }

        Head("Monitor");
        var screens = new WrapPanel();
        void FillScreens()
        {
            screens.Children.Clear();
            var here = Native.Pick(Set.Monitor);
            var i = 0;
            foreach (var s in Native.Screens())
            {
                var (w, h) = (s.Bounds.R - s.Bounds.L, s.Bounds.B - s.Bounds.T);
                var b = Ui.At(Ui.Btn($"{++i}: {w} × {h}{(s.Primary ? ", main" : "")}", s.Device == here.Device ? "Primary" : "TextBtn", () => MoveToMonitor(s.Device), "Show the island on monitor " + i), 0, 0, 8, 8);
                screens.Children.Add(b);
            }
        }
        FillScreens();
        _screensChanged = FillScreens;
        Add(screens);
        Head("OLED protection");
        Add(Ui.Toggle("Shift a little every minute", "Moves the island sideways so no pixel stays lit in one spot.", Set.PixelShift, on => { Set.PixelShift = on; Save(); Place(); }));
        Add(Ui.Toggle("Hide until I reach for it", "Shows nothing at rest. Move the mouse to the top edge near the middle to bring it back. Reminders and pop-ups still appear.", Set.HideAtRest, on => { Set.HideAtRest = on; Save(); }));
        into = MoreSettings;
        Head("Taskbar");
        Add(Ui.Toggle("Show Islet's taskbar", "Pinned and open apps along the bottom of the island's monitor.", Set.Taskbar, on => { Set.Taskbar = on; Save(); ShowBar(on); }));
        Add(Ui.Toggle("Hide the Windows taskbar there", "Comes back when you turn this off or quit. Tray icons are only on the Windows taskbar.", Set.TaskbarReplaces, on => { Set.TaskbarReplaces = on; Save(); ShowBar(Set.Taskbar); }));
        Head("Extras");
        Add(Ui.Toggle("Animations", "Short movements when something changes. Works even when animation effects are off in Windows.", Motion.On, on => { Set.Motion = on; Save(); }));
        Add(Ui.Toggle("Moving music bars", "They follow the sound your PC is playing, bass to treble. Nothing is recorded.", BarsMove, on => { Set.BarsMove = on; Save(); }));
        Add(Ui.Toggle("Call timer", "Counts up while an app uses your microphone.", Set.CallTimer, on => { Set.CallTimer = on; if (!on) _call = null; Save(); }));
        Add(Ui.Toggle("Notifications", "", Set.Notifications, on => { Set.Notifications = on; _firstNotices = true; Save(); if (on) Later(async () => await Notices.Ask()); }));
        Add(Ui.Toggle("Agent status", "", Set.Agents, on => { Set.Agents = on; Save(); if (on) _agentWatch.Start(); else _agentWatch.Stop(); }));
        Head("Tabs");
        var tabs = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (tag, label, _) in AllTabs.Skip(1))
        {
            var t = Ui.Toggle(label, "", !Set.HiddenTabs.Contains(tag), on => { if (on) Set.HiddenTabs.Remove(tag); else Set.HiddenTabs.Add(tag); Store.Save(); BuildTabs(); });
            t.Margin = new(0, 0, 28, 0);
            tabs.Children.Add(t);
        }
        Add(tabs);
    }
    Action _screensChanged = () => { };

    public void MoveToMonitor(string device)
    {
        Desk.RestoreTaskbars();
        Set.Monitor = device;
        Store.Save();
        Place();
        _screensChanged();
        _bar?.Place();
        if (_bar != null && Set.TaskbarReplaces) Desk.HideTaskbar(_screen);
        _lastMore = default;
    }

    public void NextMonitor()
    {
        var all = Native.Screens();
        if (all.Count < 2) { Peek("Only one monitor is connected", 2.5); return; }
        var i = all.FindIndex(s => s.Device == Native.Pick(Set.Monitor).Device);
        MoveToMonitor(all[(i + 1) % all.Count].Device);
    }
}
