using System.Text.Json;

namespace Islet;

public class Settings
{
    public string Theme { get; set; } = "Black";
    public bool Floating { get; set; }
    public bool HideFullscreen { get; set; } = true;
    public bool StatsStrip { get; set; }
    public bool Lyrics { get; set; }
    public bool? Motion { get; set; }               // not chosen yet: follow the Windows animation setting
    public bool? BarsMove { get; set; }             // not chosen yet: follow the Windows animation setting

    public string Monitor { get; set; } = "";       // empty means the main monitor
    public bool PixelShift { get; set; } = true;    // OLED: never leave the same pixels lit
    public bool HideAtRest { get; set; }            // OLED: nothing on screen until you reach for it
    public List<string> HiddenTabs { get; set; } = [];
    public bool Notifications { get; set; }
    public bool Agents { get; set; }
    public bool CallTimer { get; set; } = true;
    public bool Taskbar { get; set; }
    public bool TaskbarReplaces { get; set; }
    public List<AppEntry> PinnedApps { get; set; } = [];
    public List<string> Sites { get; set; } = [];
    public string City { get; set; } = "";
    public double Lat { get; set; }
    public double Lon { get; set; }
    public List<string> Clocks { get; set; } = [];
    public string PhotoFolder { get; set; } = "";
    public string Twitch { get; set; } = "";
    public bool Obs { get; set; }
    public string ObsSecret { get; set; } = "";     // encrypted for this Windows account
}

public class SavedPin
{
    public string? Text { get; set; }
    public List<string>? Files { get; set; }
    public string? Png { get; set; }
}

public class Todo
{
    public string Text { get; set; } = "";
    public bool Done { get; set; }
}

/// A widget pinned to the desktop, in physical pixels.
public class DeskSpot
{
    public string Kind { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
}

public class State
{
    public Settings Settings { get; set; } = new();
    public List<Reminder> Reminders { get; set; } = [];
    public List<string> Shelf { get; set; } = [];
    public List<SavedPin> Pins { get; set; } = [];
    public List<Todo> Todos { get; set; } = [];
    public List<DeskSpot> Desk { get; set; } = [];
}

/// Everything Islet remembers lives in one JSON file in the user's profile.
public static class Store
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("ISLET_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".islet");
    static string FilePath => Path.Combine(Dir, "state.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static State Data { get; private set; } = new();

    public static void Load()
    {
        Directory.CreateDirectory(Dir);
        if (!File.Exists(FilePath)) return;
        try { Data = JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath)) ?? new(); }
        catch (JsonException) { File.Copy(FilePath, FilePath + ".broken", true); }
    }

    public static void Save()
    {
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Data, Opts));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(e); }
    }

    public static void Log(Exception e)
    {
        try { File.AppendAllText(Path.Combine(Dir, "error.log"), $"{DateTime.Now:s} {e}\n\n"); } catch (Exception) { }
    }
}
