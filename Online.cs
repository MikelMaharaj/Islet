using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Islet;

public record WeatherNow(string City, double Temp, double High, double Low, string Sky, DateTime At)
{
    static readonly bool Metric = RegionInfo.CurrentRegion.IsMetric;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static string SkyFor(int code) => code switch
    {
        0 => "Clear", 1 or 2 => "Partly cloudy", 3 => "Cloudy", 45 or 48 => "Fog", >= 51 and <= 57 => "Drizzle", >= 61 and <= 67 => "Rain",
        >= 71 and <= 77 or 85 or 86 => "Snow", >= 80 and <= 82 => "Showers", >= 95 => "Thunderstorm", _ => ""
    };

    /// Finds a place by name. Returns null when nothing matches.
    public static async Task<(string Name, double Lat, double Lon)?> Find(string city)
    {
        using var d = JsonDocument.Parse(await Http.GetStringAsync("https://geocoding-api.open-meteo.com/v1/search?count=1&name=" + Uri.EscapeDataString(city)));
        if (!d.RootElement.TryGetProperty("results", out var r) || r.GetArrayLength() == 0) return null;
        return (r[0].GetProperty("name").GetString()!, r[0].GetProperty("latitude").GetDouble(), r[0].GetProperty("longitude").GetDouble());
    }

    public static async Task<WeatherNow> Load(string name, double lat, double lon)
    {
        var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat:0.##}&longitude={lon:0.##}&current=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto");
        using var d = JsonDocument.Parse(await Http.GetStringAsync(url + (Metric ? "" : "&temperature_unit=fahrenheit")));
        var (now, day) = (d.RootElement.GetProperty("current"), d.RootElement.GetProperty("daily"));
        return new(name, now.GetProperty("temperature_2m").GetDouble(), day.GetProperty("temperature_2m_max")[0].GetDouble(), day.GetProperty("temperature_2m_min")[0].GetDouble(), SkyFor(now.GetProperty("weather_code").GetInt32()), DateTime.Now);
    }
}

static class Ws
{
    public static async Task<string?> Read(WebSocket ws, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (ms.Length > 1 << 20) return null;
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
    public static Task Write(WebSocket ws, string s, CancellationToken ct) => ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, ct);
}

public record ChatLine(string Who, string Color, string Text);

/// Reads a Twitch channel's chat without an account.
public class TwitchChat
{
    CancellationTokenSource? _cts;
    public event Action<ChatLine>? Line;
    public event Action<string>? Status;

    public static ChatLine? Parse(string raw)
    {
        var m = Regex.Match(raw, @"^(?:@(\S+) )?:(\w+)!\S+ PRIVMSG #\w+ :(.*)$");
        if (!m.Success) return null;
        string Tag(string n) => m.Groups[1].Value.Split(';').FirstOrDefault(t => t.StartsWith(n + "="))?[(n.Length + 1)..] ?? "";
        var text = m.Groups[3].Value;
        if (text.StartsWith("\u0001ACTION ")) text = text[8..].TrimEnd('\u0001');
        return new(Tag("display-name") is { Length: > 0 } d ? d : m.Groups[2].Value, Regex.IsMatch(Tag("color"), "^#[0-9A-Fa-f]{6}$") ? Tag("color") : "", text);
    }

    public async Task Run(string channel)
    {
        Stop();
        var cts = _cts = new();
        channel = Regex.Replace(channel.Trim().Split('/').Last().ToLowerInvariant(), @"[^\w]", "");
        while (!cts.IsCancellationRequested && channel != "")
        {
            try
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new("wss://irc-ws.chat.twitch.tv:443"), cts.Token);
                await Ws.Write(ws, "CAP REQ :twitch.tv/tags", cts.Token);
                await Ws.Write(ws, "NICK justinfan" + Random.Shared.Next(10000, 99999), cts.Token);
                await Ws.Write(ws, "JOIN #" + channel, cts.Token);
                while (await Ws.Read(ws, cts.Token) is { } batch)
                    foreach (var l in batch.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                        if (l.StartsWith("PING")) await Ws.Write(ws, "PONG" + l[4..], cts.Token);
                        else if (l.Contains(" 366 ")) Status?.Invoke("Watching " + channel);
                        else if (Parse(l) is { } c) Line?.Invoke(c);
            }
            catch (OperationCanceledException) { return; }
            catch (WebSocketException) { }
            Status?.Invoke("Reconnecting to Twitch");
            try { await Task.Delay(5000, cts.Token); } catch (OperationCanceledException) { return; }
        }
    }
    public void Stop() { _cts?.Cancel(); _cts = null; }
}

/// Watches OBS through its built-in WebSocket server and reports when recording starts and stops.
public class ObsWatch
{
    CancellationTokenSource? _cts;
    public DateTime? RecordingSince { get; private set; }
    public string State { get; private set; } = "";
    public event Action? Changed;

    public static string Auth(string password, string salt, string challenge)
    {
        static string H(string s) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
        return H(H(password + salt) + challenge);
    }

    void Set(string state, DateTime? since) { (State, RecordingSince) = (state, since); Changed?.Invoke(); }

    public async Task Run(string password, string url = "ws://127.0.0.1:4455")
    {
        Stop();
        var cts = _cts = new();
        while (!cts.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new(url), cts.Token);
                while (await Ws.Read(ws, cts.Token) is { } msg)
                {
                    using var doc = JsonDocument.Parse(msg);
                    var d = doc.RootElement.GetProperty("d");
                    switch (doc.RootElement.GetProperty("op").GetInt32())
                    {
                        case 0:
                            var auth = d.TryGetProperty("authentication", out var a) ? Auth(password, a.GetProperty("salt").GetString()!, a.GetProperty("challenge").GetString()!) : "";
                            await Ws.Write(ws, JsonSerializer.Serialize(new { op = 1, d = new { rpcVersion = 1, authentication = auth, eventSubscriptions = 64 } }), cts.Token);
                            break;
                        case 2:
                            Set("Connected to OBS", null);
                            await Ws.Write(ws, """{"op":6,"d":{"requestType":"GetRecordStatus","requestId":"1"}}""", cts.Token);
                            break;
                        case 5 when d.GetProperty("eventType").GetString() == "RecordStateChanged":
                            var on = d.GetProperty("eventData").GetProperty("outputActive").GetBoolean();
                            if (on != (RecordingSince != null)) Set(State, on ? DateTime.Now : null);
                            break;
                        case 7 when d.TryGetProperty("responseData", out var r) && r.TryGetProperty("outputActive", out var active) && active.GetBoolean():
                            Set(State, DateTime.Now.AddMilliseconds(-r.GetProperty("outputDuration").GetDouble()));
                            break;
                    }
                }
                if ((int?)ws.CloseStatus == 4009) { Set("OBS didn't accept that password", null); return; }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is WebSocketException or JsonException or KeyNotFoundException) { }
            Set("Waiting for OBS", null);
            try { await Task.Delay(8000, cts.Token); } catch (OperationCanceledException) { return; }
        }
    }
    public void Stop() { _cts?.Cancel(); _cts = null; RecordingSince = null; }
}
