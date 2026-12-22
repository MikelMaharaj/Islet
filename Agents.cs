using System.Text;
using System.Text.Json;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Islet;

public enum AgentState { Working, NeedsYou, Done }
public record Agent(string Tool, string Project, AgentState State, DateTime At, string Key)
{
    public string Says => State switch { AgentState.Working => "Working", AgentState.NeedsYou => "May need your OK", _ => "Finished, your turn" };
}

/// Works out what each coding agent is doing by reading the log files they already keep.
/// It never changes their settings and nothing leaves the PC.
public class AgentWatch
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Claude = Path.Combine(Home, ".claude", "projects"), Codex = Path.Combine(Home, ".codex", "sessions");
    public static string Custom => Path.Combine(Store.Dir, "agents");
    readonly List<FileSystemWatcher> _watchers = [];
    volatile bool _dirty = true;
    DateTime _last;

    public void Start()
    {
        if (_watchers.Count > 0) return;
        Directory.CreateDirectory(Custom);
        foreach (var (dir, filter) in new[] { (Claude, "*.jsonl"), (Codex, "*.jsonl"), (Custom, "*.json") })
        {
            if (!Directory.Exists(dir)) continue;
            var w = new FileSystemWatcher(dir, filter) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            w.Changed += (_, _) => _dirty = true;
            w.Created += (_, _) => _dirty = true;
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
    }
    public void Stop() { foreach (var w in _watchers) w.Dispose(); _watchers.Clear(); _dirty = true; }

    /// True when a log changed, or often enough to notice an agent that has gone quiet.
    public bool Due(DateTime now)
    {
        var wait = now - _last;
        if (!(_dirty && wait > TimeSpan.FromSeconds(4)) && wait < TimeSpan.FromSeconds(15)) return false;
        (_dirty, _last) = (false, now);
        return true;
    }

    public static List<Agent> Scan(DateTime now)
    {
        var list = new List<Agent>();
        void Each(string dir, string filter, SearchOption depth, Func<FileInfo, Agent?> read)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles(filter, depth).Where(f => now - f.LastWriteTime < TimeSpan.FromHours(3)).OrderByDescending(f => f.LastWriteTime).Take(12))
                try { if (read(f) is { } a) list.Add(a); }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        Each(Claude, "*.jsonl", SearchOption.AllDirectories, f => f.Name.StartsWith("agent-") ? null : Cached(f, n => ReadClaude(Tail(f, n), f.LastWriteTime, now, f.FullName)));
        Each(Codex, "*.jsonl", SearchOption.AllDirectories, f => Cached(f, n => ReadCodex(Tail(f, n), f.LastWriteTime, now, f.FullName)));
        Each(Custom, "*.json", SearchOption.TopDirectoryOnly, f =>
        {
            using var d = JsonDocument.Parse(File.ReadAllText(f.FullName));
            string S(string k) => d.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            return new(S("name") is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(f.Name), S("project"), S("status") switch { "working" => AgentState.Working, "waiting" => AgentState.NeedsYou, _ => AgentState.Done }, f.LastWriteTime, f.FullName);
        });
        return [.. list.OrderByDescending(a => a.At)];
    }

    static readonly Dictionary<string, Agent> Finished = [];

    /// An untouched log of a finished agent is never read twice, and most logs need only their last few lines.
    static Agent? Cached(FileInfo f, Func<int, Agent?> read)
    {
        if (Finished.TryGetValue(f.FullName, out var old) && old.At == f.LastWriteTime) return old;
        var a = read(48 * 1024) ?? read(1024 * 1024);
        if (a?.State == AgentState.Done) Finished[f.FullName] = a; else Finished.Remove(f.FullName);
        return a;
    }

    static List<string> Tail(FileInfo f, int max)
    {
        using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var cut = s.Length > max;
        if (cut) s.Seek(-max, SeekOrigin.End);
        var lines = new StreamReader(s, Encoding.UTF8).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (cut && lines.Count > 0) lines.RemoveAt(0); // first line is cut in half
        return lines;
    }

    static string Folder(string? cwd) => Path.GetFileName((cwd ?? "").TrimEnd('\\', '/'));

    public static Agent? ReadClaude(List<string> lines, DateTime at, DateTime now, string key)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var d = JsonDocument.Parse(lines[i]);
            var r = d.RootElement;
            var type = r.TryGetProperty("type", out var t) ? t.GetString() : "";
            if (type is not ("assistant" or "user") || (r.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True)) continue;
            var stop = type == "assistant" && r.GetProperty("message").TryGetProperty("stop_reason", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var quiet = now - at;
            var state = stop is "end_turn" or "stop_sequence" ? AgentState.Done
                : stop == "tool_use" && quiet > TimeSpan.FromSeconds(45) ? AgentState.NeedsYou // a tool that hasn't come back: slow, or waiting for a yes
                : quiet > TimeSpan.FromMinutes(10) ? AgentState.Done : AgentState.Working;
            return new("Claude Code", Folder(r.TryGetProperty("cwd", out var c) ? c.GetString() : ""), state, at, key);
        }
        return null;
    }

    public static Agent? ReadCodex(List<string> lines, DateTime at, DateTime now, string key)
    {
        AgentState? state = null;
        var cwd = "";
        for (var i = lines.Count - 1; i >= 0 && (state == null || cwd == ""); i--)
        {
            using var d = JsonDocument.Parse(lines[i]);
            if (!d.RootElement.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) continue;
            if (cwd == "" && p.TryGetProperty("cwd", out var c)) cwd = c.GetString() ?? "";
            var type = p.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            state ??= type is "task_complete" or "turn_aborted" ? AgentState.Done : type.EndsWith("approval_request") ? AgentState.NeedsYou : type == "" ? null : AgentState.Working;
        }
        if (state == null) return null;
        if (state == AgentState.Working && now - at > TimeSpan.FromMinutes(10)) state = AgentState.Done;
        return new("Codex", Folder(cwd), state.Value, at, key);
    }
}

public record Notice(uint Id, string App, string Title, string Body, DateTime At)
{
    public string Meta => $"{App}, {At:t}";
}

/// Reads the notifications Windows is already holding.
public static class Notices
{
    static Dictionary<uint, Notice> Known = []; // so only new notifications are read in full

    /// Null when Windows says no.
    public static async Task<List<Notice>?> Read()
    {
        var l = UserNotificationListener.Current;
        if (l.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return null;
        var list = new List<Notice>();
        var next = new Dictionary<uint, Notice>();
        foreach (var n in await l.GetNotificationsAsync(NotificationKinds.Toast))
        {
            if (Known.TryGetValue(n.Id, out var had)) { list.Add(next[n.Id] = had); continue; }
            var app = "";
            try { app = n.AppInfo.DisplayInfo.DisplayName; } catch (Exception) { } // some senders have no details
            var text = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric)?.GetTextElements().Select(t => t.Text).ToList() ?? [];
            list.Add(next[n.Id] = new(n.Id, app == "" ? "Windows" : app, text.FirstOrDefault() ?? app, string.Join(" ", text.Skip(1)), n.CreationTime.LocalDateTime));
        }
        Known = next;
        return [.. list.OrderByDescending(n => n.At)];
    }
    public static async Task<bool> Ask() => await UserNotificationListener.Current.RequestAccessAsync() == UserNotificationListenerAccessStatus.Allowed;
    public static void Dismiss(uint id) { try { UserNotificationListener.Current.RemoveNotification(id); } catch (Exception e) { Store.Log(e); } }
}
