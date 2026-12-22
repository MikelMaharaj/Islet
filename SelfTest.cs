using System.Net;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Islet;

/// `Islet.exe --test <folder>`: checks the logic and saves a picture of every screen, with made-up data.
public static class SelfTest
{
    static readonly List<string> Out = [];
    static void Check(string name, bool ok) => Out.Add($"{(ok ? "ok  " : "FAIL")} {name}");

    public static async void Run(string dir)
    {
        Directory.CreateDirectory(dir);
        var part = Environment.GetEnvironmentVariable("ISLET_PART"); // "logic" or "screens" to run the halves side by side, otherwise both
        try
        {
            if (part != "screens") { Parsing(); NewParsing(); await Task.WhenAll(Bars(), Phone(dir), Deck(), Obs(), Internet()); await SystemReads(); }
            if (part != "logic") await Shots(dir);
        }
        catch (Exception e) { Out.Add("FAIL " + e); }
        File.WriteAllLines(Path.Combine(dir, "result.txt"), Out);
        Application.Current.Shutdown(Out.Any(o => o.StartsWith("FAIL")) ? 1 : 0);
    }

    static void Parsing()
    {
        var now = new DateTime(2026, 12, 18, 14, 0, 0); // a Friday
        void P(string s, string? text, DateTime due = default, Repeat rep = Repeat.None)
        {
            var r = Reminder.Parse(s, now);
            Check($"parse '{s}' -> {r?.Text} {r?.Due:s} {r?.Repeat}", text == null ? r == null : r != null && r.Text == text && r.Due == due && r.Repeat == rep);
        }
        P("call mum in 20m", "Call mum", now.AddMinutes(20));
        P("in an hour check oven", "Check oven", now.AddHours(1));
        P("standup at 9:30 weekdays", "Standup", new(2026, 12, 21, 9, 30, 0), Repeat.Weekdays);
        P("gym at 5 every day", "Gym", new(2026, 12, 18, 17, 0, 0), Repeat.Daily);
        P("gym at 5", "Gym", new(2026, 12, 18, 17, 0, 0));
        P("bins tomorrow at 7pm", "Bins", new(2026, 12, 19, 19, 0, 0));
        P("pills 8am every day", "Pills", new(2026, 12, 19, 8, 0, 0), Repeat.Daily);
        P("remind me to stretch at 15:10", "Stretch", new(2026, 12, 18, 15, 10, 0));
        P("buy 3 apples", null);
        P("nap at 25", null);
        var w = new Reminder { Due = now, Repeat = Repeat.Weekdays };
        Check("weekday repeat skips the weekend", w.Advance(now) && w.Due == new DateTime(2026, 12, 21, 14, 0, 0));
        Check("one-off finishes", !new Reminder { Due = now }.Advance(now));
        Check("unsafe names cleaned", PhoneServer.SafeName(@"..\..\evil.exe") == "evil.exe" && PhoneServer.SafeName("../a:b?.txt") == "a_b_.txt" && PhoneServer.SafeName("..") == "file" && PhoneServer.SafeName("CON.txt") == "_CON.txt");
        Check("lyrics parsed", MediaService.ParseLrc("[00:12.50]Hi\n[01:02.00] There").Select(x => x.Item1.TotalSeconds).SequenceEqual([12.5, 62]));
    }

    static void NewParsing()
    {
        Check("remote: move is clamped", Remote.Parse("m 9999 -3") is Remote.Move { X: 500, Y: -3 });
        Check("remote: known key", Remote.Parse("k play") is Remote.Key { Vk: 0xB3 });
        Check("remote: junk refused", new[] { "k win", "x 1", "m 1", "a -1", "c z", "", "s", "launch cmd.exe" }.All(j => Remote.Parse(j) == null));
        Check("web: address tidied", Drawer.Clean("wikipedia.org")?.AbsoluteUri == "https://wikipedia.org/");
        Check("web: files and scripts refused", new[] { "file:///c:/x.html", "javascript://a.b/%0aalert(1)", "hello", "two words.com", "" }.All(j => Drawer.Clean(j) == null));
        var c = TwitchChat.Parse("@badge-info=;color=#1E90FF;display-name=Sam;mod=0 :sam!sam@sam.tmi.twitch.tv PRIVMSG #chan :hello : there");
        Check("twitch line parsed", c is { Who: "Sam", Color: "#1E90FF", Text: "hello : there" });
        Check("fps line parsed", FpsMeter.ParseLine("fps 12:144 99:60") is { Count: 2 } f && f[12] == 144);
        var now = DateTime.Now;
        string A(string? stop) => $"{{\"type\":\"assistant\",\"cwd\":\"C:\\\\code\\\\shop\",\"message\":{{\"stop_reason\":{(stop == null ? "null" : $"\"{stop}\"")}}}}}";
        AgentState? S(string? stop, int quiet) => AgentWatch.ReadClaude([A(stop), "{\"type\":\"last-prompt\"}"], now.AddSeconds(-quiet), now, "k")?.State;
        Check("agent: working, waiting, done", S("tool_use", 5) == AgentState.Working && S("tool_use", 60) == AgentState.NeedsYou && S("end_turn", 1) == AgentState.Done);
        Check("agent: project name", AgentWatch.ReadClaude([A("end_turn")], now, now, "k")?.Project == "shop");
        Check("codex: finished", AgentWatch.ReadCodex(["{\"type\":\"session_meta\",\"payload\":{\"cwd\":\"/w/api\"}}", "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}"], now, now, "k") is { State: AgentState.Done, Project: "api" });
    }

    static async Task Bars()
    {
        float[] Tone(double hz)
        {
            var m = new BandMeter(48000);
            for (var f = 0; f < 10; f++) { for (var i = 0; i < 2400; i++) m.Add((float)(0.3 * Math.Sin(2 * Math.PI * hz * (f * 2400 + i) / 48000))); m.Frame(0.05); }
            return m.Levels;
        }
        Check("bars: silence is flat", Tone(0).All(l => l == 0));
        var beat = new BandMeter(48000);
        double hi = 0, lo = 1, jump = 0, before = 0;
        for (var f = 0; f < 60; f++)
        {
            for (var i = 0; i < 2400; i++) beat.Add(f % 10 < 2 ? (float)(0.5 * Math.Sin(2 * Math.PI * 70 * i / 48000)) : 0);
            beat.Frame(0.05);
            jump = Math.Max(jump, Math.Abs(beat.Levels[0] - before));
            before = beat.Levels[0];
            if (f > 20) { hi = Math.Max(hi, beat.Levels[0]); lo = Math.Min(lo, beat.Levels[0]); }
        }
        Check($"bars: a kick drum pumps the bass bar ({lo:0.00} to {hi:0.00})", hi > 0.5 && lo < 0.25);
        Check($"bars: no sudden jumps (biggest step {jump:0.00})", jump < 0.4);
        var mix = new BandMeter(48000);
        void Play(double hz) { for (var f = 0; f < 12; f++) { for (var i = 0; i < 2400; i++) mix.Add((float)(0.3 * Math.Sin(2 * Math.PI * hz * i / 48000))); mix.Frame(0.05); } }
        Play(60); Play(400); Play(1500); Play(9000);
        Check($"bars: high notes lift treble, not bass ({string.Join(" ", mix.Levels.Select(l => l.ToString("0.0")))})", mix.Levels[3] > 0.9 && mix.Levels[0] < 0.2);

        var live = new Beat();
        var seen = new List<float[]>();
        var failed = false;
        live.Levels += l => { lock (seen) seen.Add(l); };
        live.Failed += () => failed = true;
        live.Start();
        await Task.Delay(5000);
        live.Stop();
        lock (seen)
        {
            Check($"bars: speakers can be listened to ({seen.Count} frames in 5 s)", !failed && seen.Count > 60);
            Out.Add("info live range per bar: " + string.Join("  ", Enumerable.Range(0, 4).Select(i => seen.Count == 0 ? "-" : $"{seen.Min(s => s[i]):0.00}-{seen.Max(s => s[i]):0.00}")));
        }
        var mic = Device.MicInUse();
        Check("bars: doesn't count as using the microphone", mic?.App.Contains("Islet") != true);
    }

    static async Task Deck()
    {
        var got = new List<Remote.Command>();
        var srv = new PhoneServer(() => ["C:/secret.txt"], _ => { }, c => { lock (got) got.Add(c); }, () => ["<Notes>"]);
        await srv.Start(IPAddress.Loopback, true);
        using var http = new HttpClient();
        var page = await http.GetStringAsync(srv.Url);
        Check("remote page escapes app names", page.Contains("&lt;Notes&gt;") && !page.Contains("<Notes>"));
        Check("remote page has no leftovers", !page.Contains("{key}") && !page.Contains("{tiles}"));
        Check("remote mode serves no files", (await http.GetAsync(srv.Url + "/f/0?n=secret.txt")).StatusCode == HttpStatusCode.NotFound);
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(new(srv.Url!.Replace("http", "ws") + "/ws"), default);
        foreach (var m in new[] { "m 3 4", "rm -rf", "t hi" }) await Ws.Write(ws, m, default);
        await Task.Delay(300);
        Check("remote commands arrive, junk doesn't", got.Count == 2 && got[0] is Remote.Move { X: 3, Y: 4 } && got[1] is Remote.Type { Text: "hi" });
        await srv.Stop();
        var share = new PhoneServer(() => [], _ => { }, _ => { });
        await share.Start(IPAddress.Loopback);
        Check("file sharing can't control the PC", (await http.GetAsync(share.Url + "/ws")).StatusCode == HttpStatusCode.NotFound);
        await share.Stop();
    }

    static async Task Obs()
    {
        // The worked example from the OBS WebSocket documentation.
        Check("obs password scheme", ObsWatch.Auth("supersecretpassword", "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=", "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY=") == "1Ct943GAT+6YQUUX47Ia/ncufilbe6+oD6lY+5kaCu4=");
        var b = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        await using var app = b.Build();
        app.Urls.Add("http://127.0.0.1:0");
        Microsoft.AspNetCore.Builder.WebSocketMiddlewareExtensions.UseWebSockets(app);
        Microsoft.AspNetCore.Builder.RunExtensions.Run(app, async ctx =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await Ws.Write(ws, """{"op":0,"d":{"rpcVersion":1}}""", default);
            await Ws.Read(ws, default);
            await Ws.Write(ws, """{"op":2,"d":{}}""", default);
            await Ws.Read(ws, default);
            await Ws.Write(ws, """{"op":7,"d":{"responseData":{"outputActive":true,"outputDuration":90000}}}""", default);
            await Ws.Read(ws, default);
        });
        await app.StartAsync();
        var o = new ObsWatch();
        _ = o.Run("", app.Urls.First().Replace("http", "ws"));
        await Task.Delay(1200);
        Check("obs recording time read", o.RecordingSince is { } t && Math.Abs((DateTime.Now - t).TotalSeconds - 90) < 4);
        o.Stop();
    }

    static async Task Internet()
    {
        try
        {
            var p = await WeatherNow.Find("Lisbon");
            var w = await WeatherNow.Load(p!.Value.Name, p.Value.Lat, p.Value.Lon);
            Check($"weather service answers ({w.Temp:0} degrees, {w.Sky})", w.Sky != "" && w.High >= w.Low);
        }
        catch (HttpRequestException e) { Out.Add("info weather unreachable: " + e.Message); }
        var t = new TwitchChat();
        var status = "";
        t.Status += s => status = s;
        _ = t.Run("twitch");
        for (var i = 0; i < 20 && status == ""; i++) await Task.Delay(400);
        t.Stop();
        Check($"twitch chat joins ({status})", status == "Watching twitch");
    }

    static async Task Phone(string dir)
    {
        var a = Path.Combine(dir, "a & b.txt");
        File.WriteAllText(a, "hello phone");
        string? got = null;
        var srv = new PhoneServer(() => [a], p => got = p);
        await srv.Start(IPAddress.Loopback);
        using var http = new HttpClient();
        var url = srv.Url!;
        var page = await http.GetStringAsync(url);
        Check("page lists file, escaped", page.Contains("a &amp; b.txt"));
        Check("download", await http.GetStringAsync(url + "/f/0?n=" + Uri.EscapeDataString("a & b.txt")) == "hello phone");
        Check("wrong name refused", (await http.GetAsync(url + "/f/0?n=x")).StatusCode == HttpStatusCode.NotFound);
        Check("wrong key refused", (await http.GetAsync(url[..^4] + "0000")).StatusCode == HttpStatusCode.NotFound);
        var up = await http.PostAsync(url + "/up?n=" + Uri.EscapeDataString("../islet-selftest.txt"), new StringContent("from phone"));
        Check("upload lands in the inbox", up.IsSuccessStatusCode && got != null && Path.GetDirectoryName(got) == PhoneServer.Inbox && File.ReadAllText(got) == "from phone");
        if (got != null) File.Delete(got);
        if (Directory.Exists(PhoneServer.Inbox) && !Directory.EnumerateFileSystemEntries(PhoneServer.Inbox).Any()) Directory.Delete(PhoneServer.Inbox);
        await srv.Stop();
        var stopped = false;
        try { await http.GetAsync(url); } catch (HttpRequestException) { stopped = true; }
        Check("stops when switched off", stopped);
        Check("found a LAN address", PhoneServer.LanAddress() != null);
    }

    static async Task SystemReads()
    {
        var s = new Stats();
        await Task.Run(s.Read);
        await Task.Delay(1000);
        var r = await Task.Run(s.Read);
        Check($"stats cpu {r.Cpu:0}% gpu {r.Gpu:0}% ram {r.RamUsedGb:0.0}/{r.RamTotalGb:0.0}", r is { Cpu: >= 0, Gpu: not null, RamTotalGb: > 1 });
        Check($"volume readable ({Audio.Volume:0.00})", Audio.Volume != null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sounds = await Task.Run(Mixer.Read);
        Out.Add($"info mixer took {clock.ElapsedMilliseconds} ms first, then {await Task.Run(() => { clock.Restart(); Mixer.Read(); return clock.ElapsedMilliseconds; })} ms");
        Out.Add("info apps with sound: " + string.Join(", ", sounds.Select(a => $"{a.Name} {a.Volume:0.00}{(a.Muted ? " muted" : "")}")));
        Check("mixer: finds apps, each once, without Islet", sounds.Count > 0 && sounds.DistinctBy(a => a.Key).Count() == sounds.Count && !sounds.Any(a => a.Name == "Islet"));
        if (sounds.FirstOrDefault(a => a.Key != Mixer.SystemKey) is { } app) // a 2% nudge nobody hears, then straight back
        {
            var to = app.Volume > 0.5f ? app.Volume - 0.02f : app.Volume + 0.02f;
            float got = -1; List<AppSound> after = [];
            await Task.Run(() => { try { Mixer.Set(app.Key, to, null); after = Mixer.Read(); got = after.First(a => a.Key == app.Key).Volume; } finally { Mixer.Set(app.Key, app.Volume, null); } });
            Check("mixer: changes one app and leaves the others", Math.Abs(got - to) < 0.005 && after.Where(a => a.Key != app.Key).All(a => sounds.FirstOrDefault(b => b.Key == a.Key) is { } b && b.Volume == a.Volume));
            Check("mixer: volume put back", Math.Abs((await Task.Run(Mixer.Read)).First(a => a.Key == app.Key).Volume - app.Volume) < 0.005);
        }
        Out.Add($"info gpu temperature: {r.GpuTemp:0.0}");
        foreach (var sc in Native.Screens()) Out.Add($"info screen {sc.Device} {sc.Bounds.L},{sc.Bounds.T} {sc.Bounds.R - sc.Bounds.L}x{sc.Bounds.B - sc.Bounds.T} main={sc.Primary} brightness={await Task.Run(() => Device.GetBrightness(sc.Handle))}");
        foreach (var sc in Native.Screens())
        {
            if (await Task.Run(() => Device.GetBrightness(sc.Handle)) is not { } was) continue;
            var to = was > 50 ? was - 3 : was + 3;
            int? got = null, back = null;
            await Task.Run(() =>
            {
                try { Device.SetBrightness(sc.Handle, to); Thread.Sleep(300); got = Device.GetBrightness(sc.Handle); }
                finally { Device.SetBrightness(sc.Handle, was); Thread.Sleep(300); back = Device.GetBrightness(sc.Handle); }
            });
            Check($"brightness: {sc.Device} obeys ({was} to {got}, back to {back})", got is { } g && Math.Abs(g - to) <= 1 && back is { } k && Math.Abs(k - was) <= 1);
        }
        Native.RECT mon = new() { R = 2560, B = 1440 }, over = new() { L = -8, T = -8, R = 2568, B = 1448 };
        Check("fullscreen: games and videos count", Native.Covers(unchecked((int)0x94000000), mon, mon));
        Check("fullscreen: maximised apps don't, even over an auto-hiding taskbar", !Native.Covers(0x15040000, over, mon) && !Native.Covers(0x15CF0000, over, mon));
        Check("apps listed", Apps.All() is { Count: > 20 } apps && Apps.Icon(apps[0].Id) != null);
        Check("open windows listed", Desk.Windows() is { Count: > 0 } wins && wins.Any(x => Desk.Icon(x.Handle) != null));
        Out.Add($"info windows taskbar visible: {Desk.TaskbarVisible(Native.Pick("").Handle)}");
        var bt = await Device.ReadBluetooth(); // throws, and so fails the test, if Windows rejects the question
        Check($"device list readable ({bt.Count} devices, {bt.Count(d => d.Id.StartsWith("BTH"))} bluetooth, {bt.Count(d => d.Battery != null)} with a battery level)", bt.Count > 20);
        var pick = Device.PickBatteries([("Buds Hands-Free AG", "BTHENUM\\1", (byte)80, true), ("Buds", "BTHENUM\\2", (byte)80, null), ("Old Mouse", "BTHLE\\3", (byte)40, false), ("Pad", "BTHLE\\4", null, true), ("Disk", "SCSI\\5", (byte)9, null)]);
        Check("batteries: one entry per connected device", pick.SequenceEqual([("Buds", 80)]));
        Out.Add($"info power mode: {Device.PowerMode}, batteries: {(await Device.Batteries()).Count}, mic in use: {Device.MicInUse() != null}");
        foreach (var k in new[] { Windows.Devices.Radios.RadioKind.WiFi, Windows.Devices.Radios.RadioKind.Bluetooth }) Out.Add($"info radio {k}: {(await Device.FindRadio(k))?.State}");
        try { var n = await Notices.Read(); Out.Add($"info notifications: {(n == null ? "not allowed yet" : n.Count + " readable")}"); } catch (Exception e) { Out.Add("info notifications failed: " + e.Message); }
        var agents = await Task.Run(() => AgentWatch.Scan(DateTime.Now));
        Out.Add($"info agents found: {agents.Count}, states {string.Join(",", agents.Select(a => a.State))}");
        Out.Add($"info frame counter without admin returns {FpsHelper.Begin(out _)} (0 works, 5 needs permission)");
        FpsHelper.End();
        Out.Add($"info microphone present: {Audio.MicMuted != null}");
        var m = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        Out.Add($"info media sessions: {m.GetSessions().Count}");
    }

    public static async void Bench(MainWindow w, string state)
    {
        if (state == "stress") { await Stress(w); return; }
        if (state == "reach") { await ReachTest(w); return; }
        if (state is not ("playing" or "open")) return;
        var cover = BitmapSource.Create(240, 240, 96, 96, PixelFormats.Bgr32, null, new byte[240 * 240 * 4], 960);
        cover.Freeze();
        (w.Media.Title, w.Media.Artist, w.Media.Art, w.Media.Playing, w.Media.Duration) = ("Benchmark", "Benchmark", cover, true, TimeSpan.FromSeconds(214));
        w.RefreshMedia();
        if (state == "open") w.DemoState("Control");
    }

    /// Moves the real mouse to a hidden island over and over, then puts it back.
    static async Task ReachTest(MainWindow w)
    {
        await Task.Delay(1500);
        var (x, y, d) = w.DemoTop;
        var home = Native.Cursor;
        int shown = 0, opened = 0, hid = 0, early = 0;
        const int tries = 8;
        var slowest = 0L;
        var notes = new List<string>();
        try
        {
            for (var i = 0; i < tries; i++)
            {
                (x, y, d) = w.DemoTop; // it shifts a little every minute
                var side = (int)((i % 2 == 0 ? 1 : -1) * (120 + 24 * i) * d); // 120 to 288 either side
                Native.SetCursorPos(x + side, y); await Task.Delay(300);
                notes.Add($"try {i}: at {side}, asked {x + side},{y}, mouse {Native.Cursor}, {w.DemoSeen}, fullscreen {w.DemoFull}, top {w.DemoTop}");
                if (!w.DemoSeen.Hidden) shown++;
                if (w.DemoSeen.Open) early++;
                Native.SetCursorPos(x, y + (int)(i * 3 * d));
                var t = System.Diagnostics.Stopwatch.StartNew();
                while (!w.DemoSeen.Open && t.ElapsedMilliseconds < 1500) await Task.Delay(15);
                notes.Add($"   centre: mouse {Native.Cursor}, {w.DemoSeen}, {t.ElapsedMilliseconds} ms");
                if (w.DemoSeen.Open) { opened++; slowest = Math.Max(slowest, t.ElapsedMilliseconds); }
                await Task.Delay(200);
                Native.SetCursorPos(x, y + (int)(900 * d)); await Task.Delay(2300);
                if (w.DemoSeen is { Hidden: true, Open: false }) hid++;
            }
        }
        finally { if (home is { } h) Native.SetCursorPos(h.X, h.Y); }
        File.WriteAllText(Path.Combine(Store.Dir, "reach.txt"), $"pill shown {shown}/{tries}, opened too early {early}, opened {opened}/{tries} (slowest {slowest} ms), hid again {hid}/{tries}\n" + string.Join("\n", notes));
        w.Quit();
    }

    /// Frame timing while opening and closing, then memory with a dozen different 1440p pictures copied.
    static async Task Stress(MainWindow w)
    {
        await Task.Delay(2500);
        var gaps = new List<double>();
        var last = TimeSpan.Zero;
        EventHandler onFrame = (_, e) =>
        {
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (t == last) return;
            if (last != TimeSpan.Zero) gaps.Add((t - last).TotalMilliseconds);
            last = t;
        };
        var me = System.Diagnostics.Process.GetCurrentProcess();
        var cpu = me.TotalProcessorTime;
        for (var i = 0; i < 10; i++)
        {
            last = TimeSpan.Zero;
            CompositionTarget.Rendering += onFrame;
            w.DemoToggle();
            await Task.Delay(280);
            CompositionTarget.Rendering -= onFrame;
            await Task.Delay(300);
        }
        me.Refresh();
        var each = (me.TotalProcessorTime - cpu).TotalMilliseconds / 10;
        gaps.Sort();
        var text = $"frames {gaps.Count}, average {1000 / gaps.Average():0} fps, slowest 5% {gaps[(int)(gaps.Count * 0.95)]:0.0} ms, worst {gaps[^1]:0.0} ms, processor time per open or close {each:0} ms";
        for (var i = 0; i < 12; i++)
        {
            var n = i;
            w.AddClip(await Task.Run(() =>
            {
                // Screenshot-like: flat areas with lots of small text-sized detail.
                var px = new byte[2560 * 1440 * 4];
                var rnd = new Random(n);
                for (var y = 0; y < 1440; y++)
                    for (var x = 0; x < 2560; x++)
                        px.AsSpan((y * 2560 + x) * 4, 4).Fill(y % 24 < 14 && x % 900 < 700 && rnd.Next(4) == 0 ? (byte)30 : (byte)(235 + n));
                var b = BitmapSource.Create(2560, 1440, 96, 96, PixelFormats.Bgr32, null, px, 2560 * 4);
                b.Freeze();
                return Clip.FromImage(b);
            }));
        }
        await Task.Run(MainWindow.Tidy);
        me.Refresh();
        text += $"\n12 pictures: raw would be {12 * 2560L * 1440 * 4 / 1048576} MB, kept {w.Clips.Sum(c => (long)(c.Picture?.Length ?? 0)) / 1048576.0:0.0} MB, whole app {me.PrivateMemorySize64 / 1048576} MB";
        File.WriteAllText(Path.Combine(Store.Dir, "stress.txt"), text);
        w.Quit();
    }

    static async Task Shots(string dir)
    {
        var data = Store.Data;
        data.Reminders.Add(new() { Text = "Call the dentist", Due = DateTime.Now.AddMinutes(42) });
        data.Reminders.Add(new() { Text = "Standup", Due = DateTime.Today.AddDays(1).AddHours(9.5), Repeat = Repeat.Weekdays });
        data.Settings.Motion = false; // pictures of things at rest
        var w = new MainWindow(true) { Left = -4000 };
        w.Show();
        w.Left = -4000;
        async Task Snap(string name, string page)
        {
            w.DemoState(page);
            await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(120);
            var r = w.DemoRoot;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x7A, 0x93, 0xA8)), null, new(0, 0, r.ActualWidth + 60, r.ActualHeight + 30));
                dc.DrawRectangle(new VisualBrush(r) { Stretch = Stretch.None }, null, new(30, 0, r.ActualWidth, r.ActualHeight));
            }
            var bmp = new RenderTargetBitmap((int)((r.ActualWidth + 60) * 1.5), (int)((r.ActualHeight + 30) * 1.5), 144, 144, PixelFormats.Pbgra32);
            bmp.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            enc.Save(f);
        }
        async Task<(double Far, bool Rests)> Watch(FrameworkElement e, Func<double> read, double rest, Action start)
        {
            start();
            double far = 0;
            for (var i = 0; i < 40; i++) { far = Math.Max(far, Math.Abs(read() - rest)); await Task.Delay(15); }
            return (far, Math.Abs(read() - rest) < 0.001 && e.Opacity == 1);
        }
        static double X(FrameworkElement e) => e.RenderTransform.Value.OffsetX;
        w.DemoState("Home");
        var (still, _) = await Watch(w.ControlPage, () => X(w.ControlPage), 0, () => w.ShowPage("Control"));
        Check("animations off: pages change at once", still == 0);
        data.Settings.Motion = true;
        var (slid, rests) = await Watch(w.HomePage, () => X(w.HomePage), 0, () => w.ShowPage("Home"));
        Check($"animations: pages slide in and settle ({slid:0} px)", slid > 5 && rests);
        w.ShowPage("Settings"); w.UpdateLayout();
        var knob = (FrameworkElement)w.SetFloat.Template.FindName("K", w.SetFloat);
        (slid, rests) = await Watch(knob, () => X(knob), 0, () => w.SetFloat.IsChecked = w.SetFloat.IsChecked != true);
        Check($"animations: switches slide and settle ({slid:0} px)", slid > 5 && rests);
        w.SetFloat.IsChecked = w.SetFloat.IsChecked != true;
        void Mouse(RoutedEvent ev) => w.SettingsBtn.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = ev });
        double Size() => w.SettingsBtn.RenderTransform.Value.M11;
        Mouse(UIElement.PreviewMouseLeftButtonDownEvent); await Task.Delay(200);
        var held = Size();
        Mouse(UIElement.PreviewMouseLeftButtonUpEvent); await Task.Delay(300);
        Check($"animations: buttons press in and come back ({held:0.00} to {Size():0.00})", held < 0.97 && Size() == 1);
        w.DemoState("Pill"); await Task.Delay(50);
        w.DemoToggle(); // opens for real
        double tall = w.Island.ActualHeight, mid = 0;
        for (var i = 0; i < 40; i++) { await Task.Delay(15); if (w.Island.ActualHeight > tall + 10 && mid == 0) mid = w.Island.ActualHeight; }
        Check($"animations: the island grows smoothly ({tall:0}, {mid:0}, {w.Island.ActualHeight:0})", mid > tall && mid < w.Island.ActualHeight - 10);
        w.DemoToggle(); await Task.Delay(500);
        Check("animations: and closes fully", Math.Abs(w.Island.ActualHeight - tall) < 1 && w.Panel.Visibility == Visibility.Collapsed);
        var (swing, _) = await Watch(w.AlertBell, () => w.AlertBell.RenderTransform.Value.M12, 0, () => w.ShowAlert(new Reminder { Text = "x" }, "x", "x", false));
        await Task.Delay(500);
        Check($"animations: the reminder bell rings, then hangs straight ({swing:0.00})", swing > 0.1 && w.AlertBell.RenderTransform.Value.M12 == 0);
        w.DemoState("Pill");
        data.Settings.Motion = false;

        w.DemoFocusExpires();
        Check("focus timer resets and alerts when it ends", (string)w.FocusBtn.Content == "Start" && w.AlertText.Text == "Focus time is up");
        await Snap("1-pill", "Pill");
        await Snap("2-home-silent", "Home");
        await Snap("3-clip-empty", "Clip");
        await Snap("4-shelf-empty", "Shelf");

        var art = new DrawingVisual();
        using (var dc = art.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(20, 60, 110), Color.FromRgb(40, 170, 190), 60), null, new(0, 0, 240, 240));
            dc.DrawEllipse(Brushes.Khaki, null, new(150, 95), 48, 48);
        }
        var cover = new RenderTargetBitmap(240, 240, 96, 96, PixelFormats.Pbgra32);
        cover.Render(art); cover.Freeze();
        (w.Media.Title, w.Media.Artist, w.Media.Art, w.Media.ArtColor, w.Media.Playing, w.Media.Duration) = ("Harbour Lights After the Rain", "The Sample Band", cover, Color.FromRgb(110, 215, 225), true, TimeSpan.FromSeconds(214));
        w.RefreshMedia();
        w.AddClip(Clip.FromImage(cover));
        w.AddClip(Clip.FromImage(cover));
        var back = Clip.Decode(w.Clips[0].Picture!);
        Check("a picture survives compression at full size", back.PixelWidth == 240 && Clip.FromImage(back).Same(w.Clips[0]));
        w.AddClip(new() { Text = "https://example.com/a/very/long/link/that/keeps/going/and/going/until/it/needs/to/be/cut/off/somewhere" });
        w.AddClip(new() { Text = "Meeting notes:\n  - ship the thing" });
        w.AddClip(new() { Text = "Meeting notes:\n  - ship the thing" });
        Check("duplicate copies collapse", w.Clips.Count == 3);
        w.Clips[0].Pinned = true;
        w.AddToShelf([Path.Combine(dir, "a & b.txt"), Path.Combine(dir, "1-pill.png"), Environment.GetFolderPath(Environment.SpecialFolder.Windows)]);
        w.ShowMic(true);
        w.ShowSample(new(23, 61, 14.2, 31.9, 4.2e6, 310e3));
        async Task<double> Travel(bool interrupt)
        {
            var bar = (ScaleTransform)((System.Windows.Shapes.Rectangle)w.Bars.Children[0]).RenderTransform;
            double low = 9, high = 0;
            for (var i = 0; i < 24; i++) { await Task.Delay(50); if (interrupt) w.RefreshMedia(); low = Math.Min(low, bar.ScaleY); high = Math.Max(high, bar.ScaleY); }
            return high - low;
        }
        data.Settings.BarsMove = false; w.DemoState("Pill");
        Check("music bars stay still when switched off", await Travel(false) == 0);
        data.Settings.BarsMove = true; w.DemoState("Pill");
        Out.Add($"info windows animations on: {SystemParameters.ClientAreaAnimation}");
        Check("music bars move when switched on", await Travel(false) > 0.5);
        Check("progress updates don't restart the bars", await Travel(true) > 0.5);
        w.Media.Playing = false; w.RefreshMedia();
        Check("bars go away when paused", w.Bars.Visibility == Visibility.Collapsed);
        w.Media.Playing = true; w.RefreshMedia();
        await Snap("5-pill-playing", "Pill");
        await Snap("6-home", "Home");
        await Snap("7-clip", "Clip");
        w.ShowQr("http://192.168.1.20:51234/0123456789abcdef01234567");
        await Snap("8-shelf", "Shelf");
        await Snap("9-reminders", "Remind");
        Native.Screen Mon(int n) => new(n, "M" + n, default, default, n == 1);
        w.DemoLevels([(Mon(1), 40), (Mon(2), 80)], [new(@"C:\Windows\explorer.exe", "Windows Explorer", 0.7f, false), new(@"C:\Windows\notepad.exe", "An app with a very long name", 0.3f, true), new(Mixer.SystemKey, "System sounds", 1, false)]);
        await Snap("10-controls", "Control");
        var (every, each) = w.DemoAllBright(25);
        Check($"brightness: the All slider moves every monitor ({string.Join(", ", each)})", every == 25 && each.SequenceEqual([25.0, 25.0]));
        Check("brightness: one monitor moves alone, All shows the average", w.DemoOneBright(1, 75) == 50 && w.DemoOneBright(0, 25) == 50);
        w.DemoLevels([(Mon(1), null), (Mon(2), 80)], []);
        Check("brightness: All skips a monitor that can't be controlled", w.DemoAllBright(60).Each.SequenceEqual([25.0, 60.0]));
        await Snap("10b-controls-empty", "Control");
        await Snap("11-settings", "Settings");
        w.ShowAlert(data.Reminders[0], "Call the dentist", "Today 3:30 PM", true);
        await Snap("12-alert", "Alert");
        w.DemoState("Pill");
        w.DemoExtras();
        var st = data.Settings;
        (st.Agents, st.Notifications, st.City, st.Clocks, st.Sites, st.Twitch) = (true, true, "Lisbon", ["Tokyo|Tokyo Standard Time", "New York|Eastern Standard Time"], ["https://wikipedia.org/", "https://www.youtube.com/"], "somechannel");
        data.Todos = [new() { Text = "Water the plants" }, new() { Text = "Send invoice", Done = true }];
        foreach (var (n, p) in new[] { ("n1", "Apps"), ("n2", "Widgets"), ("n3", "Inbox"), ("n4", "Agents"), ("n5", "Stream"), ("n6", "Web") }) { if (p == "Apps") { w.DemoState(p); await Task.Delay(1500); } await Snap(n, p); }
        st.HideAtRest = true; w.DemoState("Pill");
        Check("hidden at rest leaves only a thin strip", w.Island.Height == 4);
        w.DemoToggle(); w.DemoState("Home");
        Check("a hidden island opens in full", w.Island.Height > 150);
        st.HideAtRest = false; w.DemoState("Pill");
        st.Theme = "Glass"; w.ApplySettings();
        await Snap("n7", "Control");
        w.DemoState("Settings"); w.SettingsPage.ScrollToVerticalOffset(0);
        await Snap("n8", "Settings");
        w.SettingsPage.ScrollToVerticalOffset(520);
        await Snap("n9", "Settings");
        data.Settings.Theme = "Midnight"; data.Settings.Floating = true;
        w.Media.ArtColor = null;
        w.ApplySettings(); w.RefreshMedia();
        await Snap("13-floating", "Home");
        w.Close();
    }
}
