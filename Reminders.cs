using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Islet;

public enum Repeat { None, Daily, Weekdays, Weekly }

public class Reminder
{
    public string Text { get; set; } = "";
    public DateTime Due { get; set; }
    public DateTime? SnoozedTo { get; set; }
    public Repeat Repeat { get; set; }

    [JsonIgnore] public DateTime FireAt => SnoozedTo ?? Due;
    [JsonIgnore] public string When
    {
        get
        {
            var d = FireAt;
            var day = d.Date == DateTime.Today ? "Today" : d.Date == DateTime.Today.AddDays(1) ? "Tomorrow" : d.ToString("ddd") + " " + d.ToString("M");
            var rep = Repeat switch { Repeat.Daily => ", every day", Repeat.Weekdays => ", weekdays", Repeat.Weekly => ", every week", _ => "" };
            return $"{day} {d:t}{rep}";
        }
    }

    /// Moves a repeating reminder to its next slot. Returns false when it is finished.
    public bool Advance(DateTime now)
    {
        SnoozedTo = null;
        if (Repeat == Repeat.None) return false;
        do { Due = Due.AddDays(Repeat == Repeat.Weekly ? 7 : 1); }
        while (Due <= now || (Repeat == Repeat.Weekdays && Due.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday));
        return true;
    }

    /// Understands "call mum in 20m", "standup at 9:30 weekdays", "bins tomorrow at 7pm".
    public static Reminder? Parse(string input, DateTime now)
    {
        const RegexOptions I = RegexOptions.IgnoreCase;
        var s = " " + input.Trim() + " ";
        string Cut(Match m) => s.Remove(m.Index, m.Length).Insert(m.Index, " ");

        var repeat = Repeat.None;
        var m = Regex.Match(s, @"\b(every\s*day|daily|every\s+weekday|(?:on\s+)?weekdays|every\s+week|weekly)\b", I);
        if (m.Success)
        {
            var r = m.Value.ToLowerInvariant();
            repeat = r.Contains("weekday") ? Repeat.Weekdays : r.Contains("week") ? Repeat.Weekly : Repeat.Daily;
            s = Cut(m);
        }

        DateTime due;
        m = Regex.Match(s, @"\bin\s+(\d{1,4}|an?)\s*(minutes?|mins?|m|hours?|hrs?|h|days?|d)\b", I);
        if (m.Success)
        {
            var n = int.TryParse(m.Groups[1].Value, out var v) ? v : 1;
            due = char.ToLowerInvariant(m.Groups[2].Value[0]) switch { 'h' => now.AddHours(n), 'd' => now.AddDays(n), _ => now.AddMinutes(n) };
            s = Cut(m);
        }
        else
        {
            var tomorrow = Regex.Match(s, @"\btomorrow\b", I);
            if (tomorrow.Success) s = Cut(tomorrow);
            m = Regex.Match(s, @"\bat\s+(\d{1,2})(?:[:.](\d{2}))?\s*(am|pm)?\b|\b(\d{1,2}):(\d{2})\s*(am|pm)?\b|\b(\d{1,2})\s*(am|pm)\b", I);
            if (!m.Success && !tomorrow.Success) return null;
            int h = 9, min = 0; var half = "";
            if (m.Success)
            {
                string G(params int[] ix) => ix.Select(i => m.Groups[i].Value).FirstOrDefault(x => x != "") ?? "";
                h = int.Parse(G(1, 4, 7));
                min = G(2, 5) is { Length: > 0 } mm ? int.Parse(mm) : 0;
                half = G(3, 6, 8).ToLowerInvariant();
                s = Cut(m);
                if (h > 23 || min > 59 || (half != "" && h is 0 or > 12 && half != "")) return null;
                if (half == "pm" && h < 12) h += 12;
                if (half == "am" && h == 12) h = 0;
            }
            due = now.Date.AddHours(h).AddMinutes(min);
            if (tomorrow.Success) due = due.AddDays(1);
            else
            {
                // With no am/pm, "at 5" means whichever 5 o'clock comes next. A repeating
                // one can't mean "next", so 1 to 6 is read as afternoon and 7 to 11 as morning.
                if (half == "" && h is > 0 and < 12 && (repeat == Repeat.None ? due <= now : h < 7)) due = due.AddHours(12);
                if (due <= now) due = repeat == Repeat.None ? now.Date.AddDays(1).AddHours(h).AddMinutes(min) : due.AddDays(1);
            }
            while (repeat == Repeat.Weekdays && due.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                due = due.AddDays(1);
        }
        var text = Regex.Replace(s, @"\s+", " ").Trim(' ', ',', '-');
        text = Regex.Replace(text, @"^remind me( to)?\s*", "", I);
        return new Reminder { Text = text == "" ? "Reminder" : char.ToUpper(text[0]) + text[1..], Due = due, Repeat = repeat };
    }
}
