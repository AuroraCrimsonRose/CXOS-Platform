// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CXEX.Build.Time;

/// <summary>When a time of day is measured: by the wall clock, standard time or UTC.</summary>
public enum TzClock : byte { Wall = 0, Standard = 1, Universal = 2 }

/// <summary>Which day of the month a rule names: a date, the first weekday on
/// or after a date, the last on or before one, or the month's last weekday.</summary>
public enum TzDayKind : byte { Date = 0, OnOrAfter = 1, OnOrBefore = 2, Last = 3 }

/// <summary>A day of a month and a time on it, as a Rule's IN ON AT or a
/// Zone's UNTIL names it. The time may be negative or past 24:00.</summary>
public sealed record TzWhen(int Month, TzDayKind Kind, int Weekday, int Day, int Seconds, TzClock Clock);

/// <summary>A Rule line: in the years From to To, at When, the saving becomes Save.</summary>
public sealed record TzRule(string Name, int From, int To, TzWhen When, int Save, bool IsDst, string Letters, string Where);

/// <summary>A Zone line or a continuation: a stretch of a zone's history with
/// one standard offset. Rules is null for "-" (Save then holds the fixed saving,
/// 0) or names the rules; Until is null on the last line.</summary>
public sealed record TzEra(int StdOff, string? Rules, int Save, bool IsDst, string Format, int UntilYear, TzWhen? Until, string Where);

public sealed record TzZone(string Name, List<TzEra> Eras);

/// <summary>
/// The tz database's source files (vendor/tzdata) read as zic reads them
/// (zic.8, "INPUT FILE FORMAT"): Rule, Zone and its continuation lines, and
/// Link. Only the full keywords and the forms the database uses are taken;
/// anything else is an error naming the file and line, never skipped.
/// </summary>
public sealed class TzSource
{
    public const int MaxYear = int.MaxValue;     // "max"
    public const int MinYear = int.MinValue;     // "min"

    public Dictionary<string, List<TzRule>> Rules { get; } = new(StringComparer.Ordinal);
    public List<TzZone> Zones { get; } = new();
    public List<(string Target, string Name, string Where)> Links { get; } = new();

    /// <summary>The data files zic is given for the system's zones, in this order.</summary>
    public static readonly string[] DataFiles =
        { "africa", "antarctica", "asia", "australasia", "europe", "northamerica", "southamerica", "etcetera", "backward" };

    public static TzSource LoadDirectory(string dir)
    {
        var s = new TzSource();
        foreach (string f in DataFiles)
        {
            string p = Path.Combine(dir, f);
            if (!File.Exists(p)) throw new FileNotFoundException($"no tz source file {p}");
            s.Parse(File.ReadAllText(p), f);
        }
        return s;
    }

    public void Parse(string text, string file)
    {
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        TzZone? open = null;           // a Zone whose last line had an UNTIL
        for (int i = 0; i < lines.Length; i++)
        {
            string where = $"{file}:{i + 1}";
            string line = lines[i];
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            string[] f = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 0) continue;

            if (open is not null)
            {
                // a continuation: a line that is not a keyword line
                if (f[0] != "Rule" && f[0] != "Zone" && f[0] != "Link")
                {
                    var era = ParseEra(f, 0, where);
                    open.Eras.Add(era);
                    if (era.Until is null) open = null;
                    continue;
                }
                throw new FormatException($"{where}: the zone {open.Name} has an UNTIL on its last line, so a continuation line must follow");
            }

            switch (f[0])
            {
                case "Rule":
                    if (f.Length != 10) throw new FormatException($"{where}: a Rule line has 10 fields, not {f.Length}");
                    ParseRule(f, where);
                    break;
                case "Zone":
                    if (f.Length < 5 || f.Length > 9) throw new FormatException($"{where}: a Zone line has 5 to 9 fields, not {f.Length}");
                    CheckName(f[1], where);
                    if (Zones.Any(z => z.Name == f[1])) throw new FormatException($"{where}: the zone {f[1]} is defined twice");
                    var zone = new TzZone(f[1], new List<TzEra>());
                    var first = ParseEra(f, 2, where);
                    zone.Eras.Add(first);
                    Zones.Add(zone);
                    if (first.Until is not null) open = zone;
                    break;
                case "Link":
                    if (f.Length != 3) throw new FormatException($"{where}: a Link line has 3 fields, not {f.Length}");
                    CheckName(f[1], where);
                    CheckName(f[2], where);
                    Links.Add((f[1], f[2], where));
                    break;
                default:
                    throw new FormatException($"{where}: '{f[0]}' is not Rule, Zone or Link");
            }
        }
        if (open is not null) throw new FormatException($"{file}: the zone {open.Name} ends with an UNTIL and no line after it");
    }

    /// <summary>A zone or link name: parts of letters, digits, '_', '-', '+',
    /// joined by '/', as the database's Theory file allows.</summary>
    public static void CheckName(string name, string where)
    {
        if (name.Length == 0 || name.Length > Xtz.NameBytes - 1)
            throw new FormatException($"{where}: the name '{name}' is not 1 to {Xtz.NameBytes - 1} bytes");
        foreach (string part in name.Split('/'))
        {
            if (part.Length == 0 || part == "." || part == "..")
                throw new FormatException($"{where}: the name '{name}' has an empty or dot part");
            foreach (char c in part)
                if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '+'))
                    throw new FormatException($"{where}: the name '{name}' has a '{c}'");
        }
    }

    private void ParseRule(string[] f, string where)
    {
        string name = f[1];
        int from = f[2] switch
        {
            "min" or "minimum" => MinYear,
            _ => Year(f[2], where),
        };
        int to = f[3] switch
        {
            "only" => from,
            "max" or "maximum" => MaxYear,
            _ => Year(f[3], where),
        };
        if (from == MinYear && f[3] == "only") throw new FormatException($"{where}: 'min only' names no year");
        if (to < from) throw new FormatException($"{where}: the years run backwards");
        if (f[4] != "-") throw new FormatException($"{where}: the TYPE field must be '-'");
        var when = When(f[5], f[6], f[7], where);
        var (save, isDst) = Save(f[8], where);
        string letters = f[9] == "-" ? "" : f[9];
        if (!Rules.TryGetValue(name, out var list)) Rules[name] = list = new List<TzRule>();
        list.Add(new TzRule(name, from, to, when, save, isDst, letters, where));
    }

    private TzEra ParseEra(string[] f, int at, string where)
    {
        int n = f.Length - at;
        if (n < 3) throw new FormatException($"{where}: a zone line needs STDOFF RULES FORMAT");
        int stdoff = Hms(f[at], where);
        string rulesField = f[at + 1];
        string format = f[at + 2];
        CheckFormat(format, where);
        string? rules = null;
        int save = 0;
        bool isDst = false;
        if (rulesField != "-")
        {
            if (char.IsAsciiDigit(rulesField[0]) || (rulesField[0] == '-' && rulesField.Length > 1 && char.IsAsciiDigit(rulesField[1])))
                (save, isDst) = Save(rulesField, where);
            else
                rules = rulesField;
        }
        if (n == 3) return new TzEra(stdoff, rules, save, isDst, format, 0, null, where);
        int year = Year(f[at + 3], where);
        string month = n > 4 ? f[at + 4] : "Jan";
        string day = n > 5 ? f[at + 5] : "1";
        string time = n > 6 ? f[at + 6] : "0";
        if (n > 7) throw new FormatException($"{where}: too many fields for a zone line");
        return new TzEra(stdoff, rules, save, isDst, format, year, When(month, day, time, where), where);
    }

    private static void CheckFormat(string format, string where)
    {
        int pct = format.Count(c => c == '%');
        if (pct > 1) throw new FormatException($"{where}: the format '{format}' has more than one '%'");
        if (pct == 1)
        {
            int p = format.IndexOf('%');
            if (p + 1 >= format.Length || (format[p + 1] != 's' && format[p + 1] != 'z'))
                throw new FormatException($"{where}: the format '{format}' has a '%' that is not %s or %z");
            if (format.Contains('/')) throw new FormatException($"{where}: the format '{format}' has both '%' and '/'");
        }
        if (format.Count(c => c == '/') > 1) throw new FormatException($"{where}: the format '{format}' has more than one '/'");
    }

    private static readonly string[] Months =
        { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };
    private static readonly string[] Days =
        { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

    // zic takes any unambiguous prefix of a word, in any case
    private static int Word(string s, string[] words, string what, string where)
    {
        int found = -1;
        for (int i = 0; i < words.Length; i++)
            if (s.Length >= 1 && words[i].StartsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                if (found >= 0) throw new FormatException($"{where}: '{s}' is an ambiguous {what}");
                found = i;
            }
        if (found < 0) throw new FormatException($"{where}: '{s}' is not a {what}");
        return found;
    }

    private static int Year(string s, string where)
    {
        if (!int.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int y)
            || y < -9999 || y > 9999)
            throw new FormatException($"{where}: '{s}' is not a year");
        return y;
    }

    public static TzWhen When(string month, string day, string time, string where)
    {
        int m = Word(month, Months, "month", where) + 1;
        TzDayKind kind;
        int wd = 0, d;
        if (day.StartsWith("last", StringComparison.Ordinal))
        {
            kind = TzDayKind.Last;
            wd = Word(day[4..], Days, "weekday", where);
            d = 0;
        }
        else if (day.Contains(">=") || day.Contains("<="))
        {
            kind = day.Contains(">=") ? TzDayKind.OnOrAfter : TzDayKind.OnOrBefore;
            string[] p = day.Split(kind == TzDayKind.OnOrAfter ? ">=" : "<=");
            wd = Word(p[0], Days, "weekday", where);
            d = DayOfMonth(p[1], where);
        }
        else
        {
            kind = TzDayKind.Date;
            d = DayOfMonth(day, where);
        }
        if (d > 0 && d > MonthMax[m - 1]) throw new FormatException($"{where}: {Months[m - 1]} has no day {d}");
        TzClock clock = TzClock.Wall;
        string t = time;
        if (t.Length > 0)
        {
            char c = t[^1];
            if (c is 's') { clock = TzClock.Standard; t = t[..^1]; }
            else if (c is 'u' or 'g' or 'z') { clock = TzClock.Universal; t = t[..^1]; }
            else if (c is 'w') { t = t[..^1]; }
        }
        int secs = Hms(t, where);
        if (secs < -167 * 3600 || secs > 167 * 3600) throw new FormatException($"{where}: the time '{time}' is out of range");
        return new TzWhen(m, kind, wd, d, secs, clock);
    }

    private static readonly int[] MonthMax = { 31, 29, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31 };

    private static int DayOfMonth(string s, string where)
    {
        if (!int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int d) || d < 1 || d > 31)
            throw new FormatException($"{where}: '{s}' is not a day of the month");
        return d;
    }

    /// <summary>[-]h[:mm[:ss]], as seconds. "-" alone is 0, as zic takes it.</summary>
    public static int Hms(string s, string where)
    {
        if (s == "-") return 0;
        bool neg = s.StartsWith('-');
        string body = neg ? s[1..] : s;
        string[] p = body.Split(':');
        if (p.Length < 1 || p.Length > 3 || p.Any(x => x.Length == 0 || !x.All(char.IsAsciiDigit)))
            throw new FormatException($"{where}: '{s}' is not a time");
        long h = long.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture);
        long m = p.Length > 1 ? long.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
        long sec = p.Length > 2 ? long.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture) : 0;
        if (m > 59 || sec > 59 || h > 167) throw new FormatException($"{where}: '{s}' is not a time");
        long v = h * 3600 + m * 60 + sec;
        return (int)(neg ? -v : v);
    }

    /// <summary>A saving: a time, with 's' (standard: not summer time) or
    /// 'd' (summer time) after it, else summer time when it is not zero.</summary>
    public static (int Save, bool IsDst) Save(string s, string where)
    {
        bool? dst = null;
        string t = s;
        if (t.EndsWith('s')) { dst = false; t = t[..^1]; }
        else if (t.EndsWith('d')) { dst = true; t = t[..^1]; }
        int v = Hms(t, where);
        if (v < -24 * 3600 || v > 24 * 3600) throw new FormatException($"{where}: the saving '{s}' is out of range");
        return (v, dst ?? v != 0);
    }
}
