// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Globalization;
using System.Text.RegularExpressions;

namespace CXEX.Tools;

/// <summary>How close a fixed limit's use is to its size.</summary>
public enum HeadroomLevel
{
    /// <summary>Under <see cref="Headroom.NearPercent"/> of its size.</summary>
    Ok,
    /// <summary>At or past <see cref="Headroom.NearPercent"/>, within its size: a warning.</summary>
    Near,
    /// <summary>Past its size: a failure.</summary>
    Over,
    /// <summary>A figure a boot should have reported and did not: a failure,
    /// since a limit nobody measures is the silent kind limits2 is for.</summary>
    Missing,
    /// <summary>Not measured, and not expected to be: a narrowed boot, or no boot.</summary>
    NotMeasured,
}

/// <summary>One fixed limit: <paramref name="Used"/> of <paramref name="Size"/>,
/// measured from <paramref name="Source"/> (<c>tree</c> or <c>boot</c>).</summary>
public sealed record LimitUse(string Name, long Used, long Size, string Source, string Where)
{
    public HeadroomLevel Level =>
        Size <= 0 ? HeadroomLevel.Over
        : Used > Size ? HeadroomLevel.Over
        : Used * 100 >= Size * Headroom.NearPercent ? HeadroomLevel.Near
        : HeadroomLevel.Ok;

    public int Percent => Size <= 0 ? 100 : (int)(Used * 100 / Size);
}

/// <summary>A limit the report looked for: its figure, or why there is none.</summary>
public sealed record HeadroomRow(string Name, LimitUse? Use, HeadroomLevel Level, string Where);

/// <summary>
/// The headroom report (roadmap, "Limits before c5e3c", limits2): each fixed
/// limit's use against its size, so a step that is about to outgrow one is
/// told before it does, and not by a silent cut or a test that fails for a
/// reason it does not name. Two sources:
/// <list type="bullet">
/// <item>the tree (<see cref="FromTree"/>): what the sources put in a table,
/// read as <c>FixedLimitTests</c> reads it;</item>
/// <item>a boot's serial log (<see cref="FromSerial"/>): the
/// <c>@ktest limit</c> lines the kernel writes (kernel/ktest.c,
/// <c>ktest_limit</c>), its own and those the x runner passes on
/// (<c>test_limit</c>).</item>
/// </list>
/// Near is <see cref="NearPercent"/> of the size and warns; past the size
/// fails, and so does a figure a whole boot should have reported and did not.
/// </summary>
public static class Headroom
{
    /// <summary>The share of a limit at which the report warns.</summary>
    public const int NearPercent = 90;

    /// <summary>
    /// The figures a whole boot reports (a narrowed one may not): the x run's
    /// own two (ktest_loader.c), the event ring and the server's records
    /// (xtest, wx_limits_report), and Settings' text arena (the toolkit's
    /// DS_OP_LIMIT, under the title Settings opens with).
    /// </summary>
    public static readonly string[] BootLimits =
        ["x tests", "x run (ms)", "event ring", "server's limit records", "text arena: Settings"];

    private static readonly Regex Tagged = new(@"@ktest\tlimit\t([^\t\r\n]+)\t(\d+)\t(\d+)");

    /// <summary>
    /// Every <c>@ktest limit</c> line in a serial log, a name seen twice
    /// (two boots in one log, or a run that told it twice) kept at its most.
    /// </summary>
    public static IReadOnlyList<LimitUse> FromSerial(string log)
    {
        var byName = new Dictionary<string, LimitUse>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (Match m in Tagged.Matches(log))
        {
            if (!long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long used)
                || !long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                continue;
            string name = m.Groups[1].Value;
            var use = new LimitUse(name, used, size, "boot", "the boot's @ktest limit line");
            if (!byName.TryGetValue(name, out var had)) { order.Add(name); byName[name] = use; }
            else if (used > had.Used) byName[name] = use;
        }
        return order.Select(n => byName[n]).ToList();
    }

    /// <summary>
    /// The limits the tree alone decides: the x tests against XT_MAX, the
    /// longest name against XT_NAME, and the app with the most commands
    /// against Settings' Shortcuts rows. A source that no longer holds a
    /// constant throws: the report must not quietly lose a limit.
    /// </summary>
    public static IReadOnlyList<LimitUse> FromTree(string repo)
    {
        var names = SourceLimits.XTestNames(repo);
        int xmax = SourceLimits.Constant(repo, "kernel/ktest_loader.c", "XT_MAX");
        int xname = SourceLimits.Constant(repo, "kernel/ktest_loader.c", "XT_NAME");
        var longest = names.OrderByDescending(n => n.Name.Length).FirstOrDefault();
        int rows = SourceLimits.Constant(repo, "os/apps/settings_app.xfxn", "SG_CROWS");
        int std = SourceLimits.Constant(repo, "os/std/toolkit.xfxn", "TK_CMD_STD");
        var apps = SourceLimits.AppCommands(repo);
        var most = apps.OrderByDescending(a => a.Commands).FirstOrDefault();
        return
        [
            new LimitUse("x tests", names.Count, xmax, "tree", "test_run calls in os/, XT_MAX in kernel/ktest_loader.c"),
            new LimitUse("x test name (bytes)", longest.Name?.Length ?? 0, xname, "tree",
                longest.Name is null ? "no x tests" : $"\"{longest.Name}\" ({longest.File})"),
            new LimitUse("Settings shortcut rows", (most.App is null ? 0 : most.Commands) + std, rows, "tree",
                most.App is null ? "no apps" : $"{most.App}: {most.Commands} commands and the toolkit's {std}; SG_CROWS"),
        ];
    }

    /// <summary>
    /// The report: every limit the tree and the boot give, the boot's figure
    /// where both have one, then the boot figures still missing.
    /// <paramref name="boot"/> null: no boot was read, so none is missing.
    /// <paramref name="narrowed"/>: a boot that skipped tests, whose missing
    /// figures are not measured rather than missing.
    /// </summary>
    public static IReadOnlyList<HeadroomRow> Report(IReadOnlyList<LimitUse> tree, IReadOnlyList<LimitUse>? boot, bool narrowed)
    {
        var rows = new List<HeadroomRow>();
        var fromBoot = (boot ?? []).ToDictionary(u => u.Name, StringComparer.Ordinal);
        foreach (var t in tree)
        {
            var use = fromBoot.Remove(t.Name, out var b) ? b : t;
            rows.Add(new HeadroomRow(use.Name, use, use.Level, use.Where));
        }
        foreach (var b in boot ?? [])
            if (fromBoot.ContainsKey(b.Name)) rows.Add(new HeadroomRow(b.Name, b, b.Level, b.Where));
        if (boot is not null)
            foreach (string name in BootLimits)
                if (!rows.Any(r => r.Name == name && r.Use?.Source == "boot"))
                    rows.Add(new HeadroomRow(name, null, narrowed ? HeadroomLevel.NotMeasured : HeadroomLevel.Missing,
                        narrowed ? "a narrowed boot: its test may not have run"
                                 : "the boot wrote no @ktest limit line for it"));
        return rows;
    }

    /// <summary>Whether the report fails: a limit past its size, or a figure missing.</summary>
    public static bool Fails(IReadOnlyList<HeadroomRow> rows) =>
        rows.Any(r => r.Level is HeadroomLevel.Over or HeadroomLevel.Missing);

    /// <summary>One line for a summary: the worst rows named.</summary>
    public static string Summary(IReadOnlyList<HeadroomRow> rows)
    {
        static string Show(HeadroomRow r) => r.Use is null ? r.Name : $"{r.Name} {r.Use.Used} of {r.Use.Size}";
        // Each row names its own level, so a sabotage's expected text can
        // name any one of them, not only the first of a group.
        var over = rows.Where(r => r.Level == HeadroomLevel.Over).Select(r => "past: " + Show(r)).ToList();
        var missing = rows.Where(r => r.Level == HeadroomLevel.Missing).Select(r => $"missing: {r.Name} (not reported)").ToList();
        var near = rows.Where(r => r.Level == HeadroomLevel.Near).Select(r => $"near: {Show(r)} ({r.Use!.Percent}%)").ToList();
        int unmeasured = rows.Count(r => r.Level == HeadroomLevel.NotMeasured);
        var parts = new List<string> { $"{rows.Count(r => r.Use is not null)} limits measured" };
        parts.AddRange(over);
        parts.AddRange(missing);
        parts.AddRange(near);
        if (unmeasured > 0) parts.Add($"{unmeasured} not measured");
        return string.Join("; ", parts);
    }
}

/// <summary>
/// Fixed limits as the OS sources write them, and what the tree puts in
/// them: shared by <see cref="Headroom.FromTree"/> and <c>FixedLimitTests</c>,
/// so the report and the test can never read the tree two ways.
/// </summary>
public static class SourceLimits
{
    private static readonly Regex TestRun = new(@"\btest_run\(\s*""([^""]*)""");
    private static readonly Regex Command = new(@"\bcommand\s*=\s*""");

    /// <summary>A <c>#define NAME n</c> (C) or <c>const NAME: u32 = n;</c> (X) in <paramref name="file"/>.</summary>
    public static int Constant(string repo, string file, string name)
    {
        string text = File.ReadAllText(Path.Combine(repo, file));
        var m = Regex.Match(text, $@"(?:#define\s+{name}\s+|const\s+{name}\s*:\s*\w+\s*=\s*)(\d+)");
        if (!m.Success) throw new InvalidDataException($"{name} is not defined in {file}: the limits are read from there");
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Every x test's name, from each <c>test_run("...")</c> in os/, the runner's own comment left out.</summary>
    public static List<(string Name, string File)> XTestNames(string repo)
    {
        var names = new List<(string, string)>();
        foreach (string f in Directory.EnumerateFiles(Path.Combine(repo, "os"), "*.xfxn", SearchOption.AllDirectories)
                                      .OrderBy(f => f, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(repo, f).Replace('\\', '/');
            if (rel == "os/std/test.xfxn") continue;            // its header's example
            foreach (string line in File.ReadLines(f))
            {
                if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                foreach (Match m in TestRun.Matches(line)) names.Add((m.Groups[1].Value, rel));
            }
        }
        return names;
    }

    /// <summary>Each app's own commands (its <c>os/config/apps/*.xoin</c>), the toolkit's not counted.</summary>
    public static List<(string App, int Commands)> AppCommands(string repo)
    {
        var apps = new List<(string, int)>();
        foreach (string f in Directory.GetFiles(Path.Combine(repo, "os", "config", "apps"), "*.xoin").OrderBy(f => f, StringComparer.Ordinal))
            apps.Add((Path.GetFileName(f),
                      File.ReadLines(f).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)).Sum(l => Command.Matches(l).Count)));
        return apps;
    }
}
