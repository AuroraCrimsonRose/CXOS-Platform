// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text.Json;

namespace CXEX.Tools;

/// <summary>One text replacement: <paramref name="Old"/> must occur exactly once in the file.</summary>
public sealed record SabotageEdit(string File, string Old, string New, int Line);

/// <summary>
/// Where a sabotage must turn a boot red: a self-test whose name is
/// <paramref name="Name"/> (or starts with it, when <paramref name="Prefix"/>),
/// and, when <paramref name="Detail"/> is set, one of whose logged lines
/// contains it ("step 21").
/// </summary>
public sealed record SabotageExpect(string Name, bool Prefix, string? Detail)
{
    public bool Matches(BootTestResult r) =>
        r.Failed && Names(r) && (Detail is null || r.Detail.Any(d => d.Contains(Detail, StringComparison.Ordinal)));

    /// <summary>Whether <paramref name="r"/> is a test this names, whatever its result.</summary>
    public bool Names(BootTestResult r) => Prefix ? r.Name.StartsWith(Name, StringComparison.Ordinal) : r.Name == Name;

    /// <summary>This as a line of ktest.only (kernel/ktest.h): the name, and a <c>*</c> for a prefix.</summary>
    public string OnlyLine => Name + (Prefix ? "*" : "");

    public override string ToString() => Name + (Prefix ? "*" : "") + (Detail is null ? "" : " @ " + Detail);
}

/// <summary>
/// One deliberate break of the tree and where it must be caught
/// (roadmap 1.5d3, safety/CX_SAFETY.md §7). <paramref name="Hangs"/>: the
/// sabotage removes a wakeup or a deadlock refusal, so a caught boot hangs
/// (INCONCLUSIVE) instead of failing; it is booted alone. <paramref name="Narrow"/>:
/// booted with only the tests its run expects (<see cref="SabotageNarrowing"/>).
/// <paramref name="FullBoot"/>: the sabotage breaks what only a full boot
/// checks (the executive's banner, the shell's prompt, a grant refused after
/// start), so a caught boot fails or stops with every self-test passing and
/// a reason containing this text; it is booted alone, like a hang.
/// <paramref name="Judge"/>: what turns red, a boot or a host suite
/// (<see cref="SabotageJudgeKind"/>). <paramref name="Fast"/>: run by
/// <c>--fast</c> (<c>speed = fast</c>; a host-judged sabotage is fast
/// unless it says otherwise). <paramref name="Headroom"/>: the sabotage breaks
/// a fixed limit's report (limits2), which no self-test reads, so a caught
/// boot passes and the headroom report on it (<see cref="CXEX.Tools.Headroom"/>)
/// fails with a summary containing this text; booted alone and whole.
/// </summary>
public sealed record Sabotage(string Name, IReadOnlyList<SabotageEdit> Edits, IReadOnlyList<SabotageExpect> Expects,
                              bool Hangs, string? Group, IReadOnlyList<string> BootArgs, int Line, bool Narrow = false,
                              string? FullBoot = null, SabotageJudgeKind Judge = SabotageJudgeKind.Boot, bool Fast = false,
                              string? Headroom = null);

/// <summary>
/// What judges a sabotage, from its expects' prefixes: a boot's self-tests
/// (the default), the kernel's host tests (<c>expect = host: name</c>,
/// kernel/test/host, built with Ninja and run in about a second), or the
/// DevKit's tests (<c>expect = dotnet: name</c>, <c>dotnet test</c> on
/// devkit/CXEX.Tests, read from its TRX file). A sabotage is judged one way.
/// </summary>
public enum SabotageJudgeKind { Boot, Host, Dotnet }

/// <summary>A self-test's result as <c>cxk verify-boot --json</c> prints it.</summary>
public sealed record BootTestResult(int Index, string Name, bool Passed, IReadOnlyList<string> Detail, bool Skipped = false)
{
    /// <summary>Ran and failed: a skipped test is never red.</summary>
    public bool Failed => !Passed && !Skipped;
}

/// <summary>What <c>cxk verify-boot --json</c> printed: its outcome (pass, fail, inconclusive), reason and results;
/// <paramref name="Limits"/> the fixed limits the boot reported (<see cref="Headroom"/>; none for a host or dotnet run).</summary>
public sealed record BootJson(string Outcome, string Reason, IReadOnlyList<BootTestResult> Results, IReadOnlyList<LimitUse>? Limits = null)
{
    public static BootJson? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var results = new List<BootTestResult>();
            if (root.TryGetProperty("selfTests", out var st) && st.TryGetProperty("results", out var rs))
                foreach (var r in rs.EnumerateArray())
                    results.Add(new BootTestResult(
                        r.GetProperty("index").GetInt32(),
                        r.GetProperty("name").GetString() ?? "",
                        r.GetProperty("passed").GetBoolean(),
                        r.GetProperty("detail").EnumerateArray().Select(d => d.GetString() ?? "").ToList(),
                        r.TryGetProperty("skipped", out var sk) && sk.GetBoolean()));
            var limits = new List<LimitUse>();
            if (root.TryGetProperty("limits", out var ls))
                foreach (var l in ls.EnumerateArray())
                    limits.Add(new LimitUse(l.GetProperty("name").GetString() ?? "", l.GetProperty("used").GetInt64(),
                                            l.GetProperty("size").GetInt64(), "boot", "the boot's @ktest limit line"));
            return new BootJson(root.GetProperty("outcome").GetString() ?? "",
                                root.GetProperty("reason").GetString() ?? "", results, limits);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// Reads a sabotage file (<c>tests/sabotage/*.sab</c>; the format is in
/// docs/devkit/CX_CXK_PLAN.md, "cxk test sabotage"):
/// <code>
/// # a comment
/// [name]
/// expect = x: sync: a mutex's word is its owner @ step 21
/// expect = x: *            (a trailing * matches a prefix)
/// expect = hang            (caught means the boot hangs; booted alone)
/// expect = full @ prompt   (every self-test passes and the full boot's reason
///                           contains the text; booted alone)
/// group = a                (shares one build and boot with the rest of group a)
/// boot = --cpu max         (more verify-boot arguments)
/// narrow = yes             (boot only the tests the run expects: see SabotageNarrowing)
/// expect = host: name      (judged by the kernel's host tests, no boot)
/// expect = dotnet: CXEX.Tests.Unit.XTests.A_*   (judged by the DevKit's tests, no boot)
/// speed = fast             (run by --fast; host and dotnet sabotages are fast unless slow)
/// edit = os/std/sync.xfxn
/// &lt;&lt;&lt;
/// the text to replace, exactly, every line
/// ===
/// what replaces it
/// &gt;&gt;&gt;
/// </code>
/// The text between the markers is taken as written, with no escapes, so C's
/// <c>||</c>, <c>~</c> and <c>#</c> need nothing (each was a delimiter some
/// hand-written matrix tripped on).
/// </summary>
public static class SabotageFile
{
    public static IReadOnlyList<Sabotage> Parse(string text, string source = "sabotage file")
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var list = new List<Sabotage>();
        string? name = null;
        int nameLine = 0;
        var edits = new List<SabotageEdit>();
        var expects = new List<SabotageExpect>();
        var boot = new List<string>();
        bool hangs = false, narrow = false;
        bool? fast = null;
        string? group = null, full = null, headroom = null;

        void Fail(int line, string msg) => throw new FormatException($"{source}:{line}: {msg}");

        void Finish()
        {
            if (name is null) return;
            var kinds = expects.Select(e => KindOf(e.Name)).Distinct().ToList();
            if (kinds.Count > 1)
                Fail(nameLine, $"[{name}] expects reds from a boot, the host tests or the DevKit's tests together; a sabotage is judged one way");
            var judge = kinds.Count == 1 ? kinds[0] : SabotageJudgeKind.Boot;
            if (judge != SabotageJudgeKind.Boot)
            {
                string by = judge == SabotageJudgeKind.Host ? "the host tests" : "the DevKit's tests";
                if (hangs || full is not null) Fail(nameLine, $"[{name}] is judged by {by}: it cannot also expect a hang or a full boot");
                if (boot.Count > 0) Fail(nameLine, $"[{name}] is judged by {by}: it has no boot to give arguments to");
                if (narrow && judge == SabotageJudgeKind.Host)
                    Fail(nameLine, $"[{name}] is judged by the host tests, which all run in a second: narrow is for boots and dotnet");
            }
            if (edits.Count == 0) Fail(nameLine, $"[{name}] has no edit");
            if (headroom is not null && (hangs || full is not null || expects.Count > 0))
                Fail(nameLine, $"[{name}] expects the headroom report to fail, which has every self-test passing: it can expect nothing else");
            if (headroom is not null && group is not null) Fail(nameLine, $"[{name}] expects the headroom report to fail: it is booted alone, never in a group");
            if (headroom is not null && narrow) Fail(nameLine, $"[{name}] expects the headroom report to fail: a narrowed boot's missing figures are not measured");
            if (expects.Count == 0 && !hangs && full is null && headroom is null)
                Fail(nameLine, $"[{name}] has no expect: say which self-test must go red");
            if (hangs && expects.Count > 0) Fail(nameLine, $"[{name}] expects a hang and a red test; a hang has no results to name");
            if (hangs && group is not null) Fail(nameLine, $"[{name}] expects a hang: it is booted alone, never in a group");
            if (hangs && narrow) Fail(nameLine, $"[{name}] expects a hang: it names no test to narrow the boot to");
            if (full is not null && (hangs || expects.Count > 0))
                Fail(nameLine, $"[{name}] expects a full-boot failure, which has every self-test passing: it can expect nothing else");
            if (full is not null && group is not null) Fail(nameLine, $"[{name}] expects a full-boot failure: it is booted alone, never in a group");
            if (full is not null && narrow) Fail(nameLine, $"[{name}] expects a full-boot failure: it names no test to narrow the boot to");
            list.Add(new Sabotage(name, edits.ToList(), expects.ToList(), hangs, group, boot.ToList(), nameLine, narrow, full,
                                  judge, fast ?? judge != SabotageJudgeKind.Boot, headroom));
            name = null;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            int ln = i + 1;
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                Finish();
                name = line[1..^1].Trim();
                if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                    Fail(ln, $"a sabotage name is letters, digits, '-', '_' and '.', not '{name}'");
                if (list.Any(s => s.Name == name)) Fail(ln, $"[{name}] is named twice");
                nameLine = ln;
                edits.Clear(); expects.Clear(); boot.Clear();
                hangs = false; group = null; narrow = false; full = null; headroom = null; fast = null;
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq < 0) Fail(ln, $"expected 'key = value', '[name]' or a comment, not '{line}'");
            if (name is null) Fail(ln, "a key before the first [name]");
            string key = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "expect" when value == "hang":
                    hangs = true;
                    break;
                case "expect" when value == "full" || value.StartsWith("full @", StringComparison.Ordinal):
                {
                    string reason = value == "full" ? "" : value["full @".Length..].Trim();
                    if (reason.Length == 0)
                        Fail(ln, "expect = full needs '@ <text>' from the reason verify-boot gives (\"the shell's prompt\")");
                    if (full is not null) Fail(ln, $"[{name}] expects two full-boot failures; a boot gives one reason");
                    full = reason;
                    break;
                }
                case "expect" when value == "headroom" || value.StartsWith("headroom @", StringComparison.Ordinal):
                {
                    string said = value == "headroom" ? "" : value["headroom @".Length..].Trim();
                    if (said.Length == 0)
                        Fail(ln, "expect = headroom needs '@ <text>' from the report's summary (\"missing: event ring\")");
                    if (headroom is not null) Fail(ln, $"[{name}] expects two headroom failures; say the one the report names");
                    headroom = said;
                    break;
                }
                case "expect":
                {
                    string? detail = null;
                    int at = value.IndexOf(" @ ", StringComparison.Ordinal);
                    if (at >= 0) { detail = value[(at + 3)..].Trim(); value = value[..at].Trim(); }
                    bool prefix = value.EndsWith('*');
                    if (prefix) value = value[..^1];
                    if (value.Length == 0 && !prefix) Fail(ln, "expect names no test");
                    expects.Add(new SabotageExpect(value, prefix, detail));
                    break;
                }
                case "group":
                    group = value;
                    break;
                case "narrow" when value is "yes" or "no":
                    narrow = value == "yes";
                    break;
                case "narrow":
                    Fail(ln, $"narrow is yes or no, not '{value}'");
                    break;
                case "speed" when value is "fast" or "slow":
                    fast = value == "fast";
                    break;
                case "speed":
                    Fail(ln, $"speed is fast or slow, not '{value}'");
                    break;
                case "boot":
                    boot.AddRange(value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "edit":
                {
                    if (value.Length == 0 || Path.IsPathRooted(value) || value.Split('/', '\\').Contains(".."))
                        Fail(ln, $"an edit names a file inside the tree, relative to it, not '{value}'");
                    if (i + 1 >= lines.Length || lines[i + 1] != "<<<") Fail(ln + 1, "an edit's text starts with a line '<<<'");
                    int j = i + 2;
                    var old = new List<string>();
                    while (j < lines.Length && lines[j] != "===") old.Add(lines[j++]);
                    if (j >= lines.Length) Fail(ln, "an edit's text has no '===' line");
                    j++;
                    var neu = new List<string>();
                    while (j < lines.Length && lines[j] != ">>>") neu.Add(lines[j++]);
                    if (j >= lines.Length) Fail(ln, "an edit's text has no '>>>' line");
                    if (old.Count == 0 || string.Join("\n", old).Trim().Length == 0) Fail(ln, "an edit replaces nothing");
                    string o = string.Join("\n", old), n = string.Join("\n", neu);
                    if (o == n) Fail(ln, "an edit that changes nothing");
                    edits.Add(new SabotageEdit(value.Replace('\\', '/'), o, n, ln));
                    i = j;
                    break;
                }
                default:
                    Fail(ln, $"unknown key '{key}' (expect, group, boot, narrow, speed, edit)");
                    break;
            }
        }
        Finish();
        if (list.Count == 0) throw new FormatException($"{source}: no sabotages");
        return list;
    }

    /// <summary>The prefix of a host test's result name, as <see cref="HostSuite"/> names them.</summary>
    public const string HostPrefix = "host: ";
    /// <summary>The prefix of a DevKit test's result name, as <see cref="HostSuite"/> names them.</summary>
    public const string DotnetPrefix = "dotnet: ";

    /// <summary>What judges a test of this name: its prefix says.</summary>
    public static SabotageJudgeKind KindOf(string expectName) =>
        expectName.StartsWith(HostPrefix, StringComparison.Ordinal) ? SabotageJudgeKind.Host
        : expectName.StartsWith(DotnetPrefix, StringComparison.Ordinal) ? SabotageJudgeKind.Dotnet
        : SabotageJudgeKind.Boot;

    /// <summary>
    /// The runs: a sabotage with no group alone, a group's sabotages together,
    /// in the order the file first names each. A group's boot arguments must agree.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Sabotage>> Runs(IReadOnlyList<Sabotage> all)
    {
        var runs = new List<List<Sabotage>>();
        var byGroup = new Dictionary<string, List<Sabotage>>();
        foreach (var s in all)
        {
            if (s.Group is null) { runs.Add([s]); continue; }
            if (!byGroup.TryGetValue(s.Group, out var g))
            {
                byGroup[s.Group] = g = [];
                runs.Add(g);
            }
            else if (!g[0].BootArgs.SequenceEqual(s.BootArgs))
                throw new FormatException($"[{s.Name}] and [{g[0].Name}] share group {s.Group} but boot differently");
            else if (g[0].Narrow != s.Narrow)
                throw new FormatException($"[{s.Name}] and [{g[0].Name}] share group {s.Group} but only one is narrowed");
            else if (g[0].Judge != s.Judge)
                throw new FormatException($"[{s.Name}] and [{g[0].Name}] share group {s.Group} but are judged differently ({s.Judge}, {g[0].Judge})");
            else if (g[0].Fast != s.Fast)
                throw new FormatException($"[{s.Name}] and [{g[0].Name}] share group {s.Group} but only one is fast");
            g.Add(s);
        }
        return runs;
    }

    /// <summary>
    /// <paramref name="content"/> with <paramref name="edit"/> applied, or why
    /// it cannot be: the old text must occur exactly once (a second match is
    /// how a pattern lands on an older function's identical check), and the
    /// file must be LF, as the tree is.
    /// </summary>
    public static (string? Result, string? Problem) Apply(string content, SabotageEdit edit)
    {
        if (content.Contains('\r')) return (null, $"{edit.File} has CR line endings; the tree is LF");
        int n = 0;
        for (int at = content.IndexOf(edit.Old, StringComparison.Ordinal); at >= 0;
             at = content.IndexOf(edit.Old, at + 1, StringComparison.Ordinal))
            n++;
        if (n != 1) return (null, $"the text at line {edit.Line} occurs {n} times in {edit.File}, not once");
        int i = content.IndexOf(edit.Old, StringComparison.Ordinal);
        return (content[..i] + edit.New + content[(i + edit.Old.Length)..], null);
    }
}

/// <summary>What became of one sabotage.</summary>
public enum SabotageVerdict
{
    /// <summary>Red where it said, and nowhere it did not explain (or hung, when it said it would).</summary>
    Caught,
    /// <summary>The boot passed: nothing covers what was broken.</summary>
    Green,
    /// <summary>Red, but not at every test it named, or also at tests nothing in the run named.</summary>
    RedElsewhere,
    /// <summary>The boot gave no verdict (a hang) when a red was expected, or the reverse.</summary>
    Inconclusive,
    /// <summary>An edit could not be applied: not a result.</summary>
    NotApplied,
    /// <summary>The build failed, or left an old image: not a result.</summary>
    BuildFailed,
}

public sealed record SabotageOutcome(string Name, SabotageVerdict Verdict, string Detail);

/// <summary>Judges a boot of a run against what its sabotages expect.</summary>
public static class SabotageJudge
{
    /// <summary>
    /// <paramref name="tree"/>: the sabotaged tree's own limits
    /// (<see cref="Headroom.FromTree"/>), for a run that expects the headroom
    /// report to fail; the boot's are in <see cref="BootJson.Limits"/>.
    /// </summary>
    public static IReadOnlyList<SabotageOutcome> Judge(IReadOnlyList<Sabotage> run, BootJson boot, IReadOnlyList<LimitUse>? tree = null)
    {
        var red = boot.Results.Where(r => r.Failed).ToList();
        var outcomes = new List<SabotageOutcome>();

        // No self-test reads the limits: the boot must pass, and the report
        // on it fail, naming what the sabotage broke.
        if (run.Count == 1 && run[0].Headroom is string expected)
        {
            var s = run[0];
            if (boot.Outcome != "pass")
                return [new(s.Name, red.Count > 0 ? SabotageVerdict.RedElsewhere : SabotageVerdict.Inconclusive,
                            "the boot did not pass, so its report cannot be judged: " + Names(red, boot.Reason))];
            var rows = Headroom.Report(tree ?? [], boot.Limits ?? [], narrowed: false);
            string summary = Headroom.Summary(rows);
            return [!Headroom.Fails(rows) ? new(s.Name, SabotageVerdict.Green, "the headroom report passed: " + summary)
                    : summary.Contains(expected, StringComparison.Ordinal) ? new(s.Name, SabotageVerdict.Caught, "the headroom report failed, as expected: " + summary)
                    : new(s.Name, SabotageVerdict.RedElsewhere, $"the headroom report failed, but not at '{expected}': " + summary)];
        }

        // A missing banner or prompt leaves verify-boot waiting until its
        // timeout (inconclusive) and a grant refused after start fails it, so
        // either outcome can be the catch; the reason says which check it was.
        if (run.Count == 1 && run[0].FullBoot is string want)
        {
            var s = run[0];
            SabotageOutcome o;
            if (boot.Outcome == "pass")
                o = new(s.Name, SabotageVerdict.Green, "the boot passed");
            else if (red.Count > 0)
                o = new(s.Name, SabotageVerdict.RedElsewhere, "a self-test went red: " + Names(red, boot.Reason));
            else if (boot.Reason.Contains(want, StringComparison.Ordinal))
                o = new(s.Name, SabotageVerdict.Caught, "the full boot stopped, as expected: " + boot.Reason);
            else
                o = new(s.Name, SabotageVerdict.RedElsewhere, $"the full boot stopped, but not at '{want}': " + boot.Reason);
            return [o];
        }

        if (run.Count == 1 && run[0].Hangs)
        {
            var s = run[0];
            return [boot.Outcome switch
            {
                "inconclusive" => new SabotageOutcome(s.Name, SabotageVerdict.Caught, "hung, as expected: " + boot.Reason),
                "pass" => new SabotageOutcome(s.Name, SabotageVerdict.Green, "the boot passed"),
                _ => new SabotageOutcome(s.Name, SabotageVerdict.RedElsewhere,
                                         "red, not hung: " + Names(red, boot.Reason)),
            }];
        }

        if (boot.Outcome == "pass")
            return run.Select(s => new SabotageOutcome(s.Name, SabotageVerdict.Green, "the boot passed")).ToList();
        if (boot.Outcome != "fail")
            return run.Select(s => new SabotageOutcome(s.Name, SabotageVerdict.Inconclusive, boot.Reason)).ToList();

        // A red no expectation in the run names is unexplained: a sabotage
        // may be red only for its own reason (1.1d: a refusal sabotaged into
        // "refuse everything" went red at a later step and looked like a pass).
        var unexplained = red.Where(r => !run.SelectMany(s => s.Expects).Any(e => e.Matches(r))).ToList();
        foreach (var s in run)
        {
            var missing = s.Expects.Where(e => !red.Any(e.Matches)).ToList();
            if (red.Count == 0)
                outcomes.Add(new(s.Name, SabotageVerdict.RedElsewhere, "failed with every self-test passing: " + boot.Reason));
            else if (missing.Count > 0)
                outcomes.Add(new(s.Name, SabotageVerdict.RedElsewhere,
                    "not red at " + string.Join("; ", missing) + " - red: " + Names(red, boot.Reason)));
            else if (unexplained.Count > 0)
                outcomes.Add(new(s.Name, SabotageVerdict.RedElsewhere,
                    "also red at " + Names(unexplained, boot.Reason)));
            else
                outcomes.Add(new(s.Name, SabotageVerdict.Caught,
                    "red at " + Names(red.Where(r => s.Expects.Any(e => e.Matches(r))).ToList(), boot.Reason)));
        }
        return outcomes;
    }

    private static string Names(IReadOnlyList<BootTestResult> rs, string reason) =>
        rs.Count == 0 ? reason
        : string.Join("; ", rs.Take(6).Select(r => r.Detail.Count > 0 ? $"{r.Name} ({r.Detail[0]})" : r.Name))
          + (rs.Count > 6 ? $"; and {rs.Count - 6} more" : "");
}

/// <summary>
/// A narrowed run (<c>narrow = yes</c>, or <c>cxk test sabotage --narrow</c>):
/// built with a ktest.only naming only the tests the run expects
/// (kernel/ktest.h), so that a sabotage of one X test boots in minutes, not
/// the whole suite's half hour. What it gives up is the full boot's "and
/// nowhere else": a red at a test it did not run cannot be seen. So it is
/// opt-in, <c>--all</c> stays full, and each list is first booted on the
/// clean tree, where every test it names must run and pass (a test that
/// fails alone would read as caught).
/// </summary>
public static class SabotageNarrowing
{
    /// <summary>Where the build stages ktest.only from (tools/cmake/CMakeLists.txt, KTEST_ONLY).</summary>
    public static string OnlyFile(string root) => Path.Combine(root, "build", "ktest.only");

    /// <summary>
    /// The ktest.only text for <paramref name="run"/>, or null when it boots
    /// every test: not narrowed, or naming no test (a hang, booted alone).
    /// </summary>
    public static string? Filter(IReadOnlyList<Sabotage> run, bool narrowAll)
    {
        if (!(narrowAll || run.Any(s => s.Narrow))) return null;
        if (run[0].Judge == SabotageJudgeKind.Host) return null;   // the whole suite runs in a second
        var lines = run.SelectMany(s => s.Expects).Select(e => e.OnlyLine).Distinct(StringComparer.Ordinal).ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// Null when a clean boot under <paramref name="filter"/> is one a run can be
    /// judged against: it passed, every test the filter names ran, and nothing
    /// else did but the X runner's own test (judged whenever the runner runs,
    /// kernel/ktest_loader.c). Otherwise why not.
    /// </summary>
    public static string? BaselineProblem(string filter, BootJson boot)
    {
        if (boot.Outcome != "pass") return $"the narrowed baseline is not green ({boot.Outcome}: {boot.Reason})";
        var named = filter.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.EndsWith('*') ? new SabotageExpect(line[..^1], true, null) : new SabotageExpect(line, false, null))
            .ToList();
        foreach (var e in named)
            if (!boot.Results.Any(r => !r.Skipped && e.Names(r)))
                return $"the narrowed baseline ran no test named {e.OnlyLine}";
        var extra = boot.Results.Where(r => !r.Skipped && r.Name != RunnerTest && !named.Any(e => e.Names(r))).ToList();
        if (extra.Count > 0)
            return $"the narrowed baseline ran {extra.Count} test(s) the list does not name, {extra[0].Name} first: the boot was not narrowed";
        return null;
    }

    /// <summary>The X runner's own test (kernel/ktest_loader.c, ktest_xtests).</summary>
    public const string RunnerTest = "x tests: the runner ran cleanly";
}
