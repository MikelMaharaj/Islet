using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;

namespace Islet;

/// Follows whatever Windows says is playing: Spotify, a browser tab, any player.
public class MediaService(Dispatcher ui)
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    Manager? _manager;
    Session? _session;
    int _version;
    string _lyricsFor = "";
    List<(TimeSpan At, string Line)> _lyrics = [];

    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public BitmapSource? Art { get; set; }
    public Color? ArtColor { get; set; }
    public bool Playing { get; set; }
    public TimeSpan Duration { get; set; }
    public bool Active => Title != "";
    public event Action? Changed;
    public event Action? TrackChanged;

    public async Task Start()
    {
        _manager = await Manager.RequestAsync();
        _manager.CurrentSessionChanged += (_, _) => ui.BeginInvoke(Attach);
        Attach();
    }

    void Attach()
    {
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnProps;
            _session.PlaybackInfoChanged -= OnPlayback;
            _session.TimelinePropertiesChanged -= OnTimeline;
        }
        _session = _manager?.GetCurrentSession();
        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnProps;
            _session.PlaybackInfoChanged += OnPlayback;
            _session.TimelinePropertiesChanged += OnTimeline;
        }
        _ = LoadProps();
        ReadPlayback();
    }

    void OnProps(Session s, MediaPropertiesChangedEventArgs e) => ui.BeginInvoke(() => _ = LoadProps());
    void OnPlayback(Session s, PlaybackInfoChangedEventArgs e) => ui.BeginInvoke(ReadPlayback);
    void OnTimeline(Session s, TimelinePropertiesChangedEventArgs e) => ui.BeginInvoke(ReadPlayback);

    void ReadPlayback()
    {
        try
        {
            Playing = _session?.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var t = _session?.GetTimelineProperties();
            Duration = t == null ? TimeSpan.Zero : t.EndTime - t.StartTime;
        }
        catch (Exception e) { Store.Log(e); Playing = false; }
        Changed?.Invoke();
    }

    async Task LoadProps()
    {
        var version = ++_version;
        string title = "", artist = "";
        BitmapSource? art = null;
        try
        {
            if (_session != null && await _session.TryGetMediaPropertiesAsync() is { } p)
            {
                (title, artist) = (p.Title ?? "", p.Artist ?? "");
                if (p.Thumbnail != null)
                {
                    using var ras = await p.Thumbnail.OpenReadAsync();
                    using var ms = new MemoryStream();
                    await ras.AsStreamForRead().CopyToAsync(ms);
                    art = Decode(ms);
                }
            }
        }
        catch (Exception e) { Store.Log(e); } // players can vanish half way through a read
        if (version != _version) return;
        var isNew = title != "" && title != Title;
        (Title, Artist, Art, ArtColor) = (title, artist, art, art == null ? null : Vivid(art));
        ReadPlayback();
        if (isNew) TrackChanged?.Invoke();
        await LoadLyrics();
    }

    static BitmapSource? Decode(MemoryStream ms)
    {
        try
        {
            ms.Position = 0;
            var b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 240; b.StreamSource = ms; b.EndInit();
            b.Freeze();
            return b;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException) { return null; }
    }

    /// Picks the cover's strongest colour and lifts it so it reads on a dark island.
    static Color? Vivid(BitmapSource art)
    {
        var small = new FormatConvertedBitmap(new TransformedBitmap(art, new ScaleTransform(24.0 / art.PixelWidth, 24.0 / art.PixelHeight)), PixelFormats.Bgra32, null, 0);
        var stride = small.PixelWidth * 4;
        var px = new byte[stride * small.PixelHeight];
        small.CopyPixels(px, stride, 0);
        double r = 0, g = 0, b = 0, w = 0;
        for (var i = 0; i < px.Length; i += 4)
        {
            int max = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2])), min = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
            var k = Math.Pow((max - min) / 255.0, 2) + 1e-6;
            b += px[i] * k; g += px[i + 1] * k; r += px[i + 2] * k; w += k;
        }
        if (w < 1) return null; // a grey cover: keep the theme colour
        (r, g, b) = (r / w, g / w, b / w);
        var lift = Math.Max(1, 225 / Math.Max(r, Math.Max(g, b)));
        byte L(double c) => (byte)Math.Min(255, c * lift * 0.85 + 38);
        return Color.FromRgb(L(r), L(g), L(b));
    }

    public TimeSpan Position
    {
        get
        {
            try
            {
                if (_session?.GetTimelineProperties() is not { } t) return TimeSpan.Zero;
                var p = t.Position - t.StartTime;
                if (Playing && t.LastUpdatedTime.Year > 2000) p += DateTimeOffset.Now - t.LastUpdatedTime;
                return p < TimeSpan.Zero ? TimeSpan.Zero : p > Duration ? Duration : p;
            }
            catch (Exception) { return TimeSpan.Zero; }
        }
    }

    async Task Try(Func<Session, Task> act)
    {
        if (_session == null) return;
        try { await act(_session); } catch (Exception e) { Store.Log(e); }
    }
    public Task Toggle() => Try(s => s.TryTogglePlayPauseAsync().AsTask());
    public Task Next() => Try(s => s.TrySkipNextAsync().AsTask());
    public Task Previous() => Try(s => s.TrySkipPreviousAsync().AsTask());
    public Task Seek(TimeSpan to) => Try(s => s.TryChangePlaybackPositionAsync((s.GetTimelineProperties().StartTime + to).Ticks).AsTask());

    /// Off unless the user turns it on: this is the only feature that contacts a website.
    public async Task LoadLyrics()
    {
        var key = $"{Artist}|{Title}";
        if (!Store.Data.Settings.Lyrics || Title == "" || Artist == "") { _lyrics = []; _lyricsFor = ""; return; }
        if (key == _lyricsFor) return;
        (_lyrics, _lyricsFor) = ([], key);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(Title)}&artist_name={Uri.EscapeDataString(Artist)}");
            req.Headers.TryAddWithoutValidation("User-Agent", "Islet/1.0");
            using var res = await Http.SendAsync(req);
            if (!res.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var secs = Duration.TotalSeconds;
            var best = doc.RootElement.EnumerateArray()
                .Where(e => e.TryGetProperty("syncedLyrics", out var l) && l.ValueKind == JsonValueKind.String)
                .Select(e => (Lrc: e.GetProperty("syncedLyrics").GetString()!, Off: secs > 0 && e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? Math.Abs(d.GetDouble() - secs) : 0))
                .OrderBy(e => e.Off).FirstOrDefault();
            if (best.Lrc != null && best.Off < 6 && key == _lyricsFor) _lyrics = ParseLrc(best.Lrc);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { }
    }

    public static List<(TimeSpan, string)> ParseLrc(string lrc) =>
        [.. Regex.Matches(lrc, @"^\[(\d+):(\d+(?:\.\d+)?)\](.*)$", RegexOptions.Multiline)
            .Select(m => (TimeSpan.FromSeconds(int.Parse(m.Groups[1].Value) * 60 + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)), m.Groups[3].Value.Trim()))
            .OrderBy(x => x.Item1)];

    public string Lyric
    {
        get { var p = Position; return _lyrics.LastOrDefault(l => l.At <= p).Line ?? ""; }
    }
}
