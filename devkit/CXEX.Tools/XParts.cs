// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
namespace CXEX.Tools;

/// <summary>
/// The x run split over more than one boot (limits3a, roadmap "Limits before
/// c5e3c"). <c>cxk verify-boot</c> boots n copies of an image at once, each
/// asked through its crash area to run part k of the x run (XCRL_KIND_XPART,
/// <c>CrashLog.ArmXPart</c>): the x tests dealt to part k by their deadlines,
/// the other parts' skipped. Each boot also runs every kernel self-test. This
/// class judges the boots as one: <see cref="Merge"/>.
/// </summary>
public static class XParts
{
    /// <summary>The parts a whole x86-64 verification boot uses unless told
    /// otherwise (Aurora, 2026-12-19: two, booted at once).</summary>
    public const int DefaultParts = 2;

    /// <summary>The most parts a run is split into (XCRL_XPART_PARTS).</summary>
    public const int MaxParts = 8;

    /// <summary>The line a boot that took its part logs (kernel/diag/crashlog.c,
    /// xpart_take). A boot that never says it ran the whole run.</summary>
    public static string PartLine(int k, int n) => $"x tests: part {k} of {n}";

    /// <summary>An x test, reported by the kernel as "x: name": the tests the
    /// parts share out. "x tests: the runner ran cleanly" is not one: every
    /// part's runner must run cleanly.</summary>
    public static bool IsXTest(string name) => name.StartsWith("x: ", StringComparison.Ordinal);

    /// <summary>One part's boot: its number from 1, its verdict, its serial log.</summary>
    public sealed record Part(int K, BootVerdict Verdict, string Log);

    /// <summary>
    /// The parts' boots as one boot. Every part must pass on its own (each
    /// was judged as narrowed, since it skips the others' tests) and say it
    /// took its part; the parts must name the same self-tests in the same
    /// order. Then each x test must have run in exactly one part, and every
    /// other test in every part, passing in each. With
    /// <paramref name="narrowed"/> (the image's ktest.only names some tests) a
    /// test may have run nowhere; never in two parts. The report is the
    /// parts' results put together, for <c>--json</c>: an x test's from the
    /// part it ran in, any other's from a part where it failed, if one did.
    /// </summary>
    public static (BootVerdict Verdict, SelfTestReport Tests) Merge(IReadOnlyList<Part> parts, bool narrowed, bool full)
    {
        if (parts.Count == 0) throw new ArgumentException("no parts", nameof(parts));
        int n = parts.Count;
        var reports = parts.Select(p => SelfTestReport.Parse(p.Log)).ToList();
        var problems = new List<string>();

        var bad = parts.Where(p => p.Verdict.Outcome != BootOutcome.Pass).ToList();
        foreach (var p in parts)
            if (p.Verdict.Outcome == BootOutcome.Pass && !Joined(p.Log).Contains(PartLine(p.K, n), StringComparison.Ordinal))
                problems.Add($"part {p.K} of {n} never said it ran its part (\"{PartLine(p.K, n)}\"): it ran every x test");

        var merged = new List<SelfTestResult>();
        var first = reports[0].Results;
        int count = first.Count;
        for (int k = 1; k < n; k++)
        {
            var other = reports[k].Results;
            if (other.Count != count || Enumerable.Range(0, count).Any(i => other[i].Name != first[i].Name))
            {
                if (bad.Count == 0) problems.Add($"part {parts[k].K} named other self-tests than part {parts[0].K} ({other.Count} and {count})");
                count = Math.Min(count, other.Count);
            }
        }

        for (int i = 0; i < count; i++)
        {
            string name = first[i].Name;
            var each = reports.Select(r => r.Results[i]).ToList();
            if (IsXTest(name))
            {
                var ran = Enumerable.Range(0, n).Where(k => !each[k].Skipped).ToList();
                if (ran.Count > 1)
                    problems.Add($"{name} ran in parts {string.Join(" and ", ran.Select(k => parts[k].K))}");
                if (ran.Count == 0)
                {
                    if (!narrowed) problems.Add($"{name} ran in no part");
                    merged.Add(each[0] with { Index = i });
                    continue;
                }
                var r = ran.FirstOrDefault(k => each[k].Failed, ran[0]);
                merged.Add(each[r] with { Index = i });
                continue;
            }
            int failedIn = each.FindIndex(r => r.Failed);
            if (failedIn >= 0) { merged.Add(each[failedIn] with { Index = i }); continue; }
            int skipped = each.Count(r => r.Skipped);
            if (skipped > 0 && skipped < n)
                problems.Add($"{name} skipped in {skipped} of {n} parts: every part runs it");
            else if (skipped == n && !narrowed)
                problems.Add($"{name} skipped in every part: a narrowed boot (ktest.only) where every test must run");
            merged.Add(skipped == n ? each[0] with { Index = i } : each[0] with { Index = i, Ms = each.Max(r => r.Ms) });
        }

        int passed = merged.Count(r => r.Passed), skips = merged.Count(r => r.Skipped);
        var report = new SelfTestReport(reports.All(r => r.Begun), merged,
            reports.All(r => r.EndTotal is not null) ? passed : null,
            reports.All(r => r.EndTotal is not null) ? merged.Count : null,
            reports.All(r => r.EndTotal is not null) ? skips : null);

        string said = problems.Count == 0 ? "" : "the x run's parts: " + string.Join("; ", problems.Take(5))
                                                 + (problems.Count > 5 ? $"; and {problems.Count - 5} more" : "");
        if (bad.Count > 0)
        {
            // what the parts' logs show as far as they go is said too: a test
            // run in two parts doubles the run, and may be why a part stopped
            var outcome = problems.Count > 0 || bad.Any(p => p.Verdict.Outcome == BootOutcome.Fail) ? BootOutcome.Fail : BootOutcome.Inconclusive;
            string failed = string.Join("; ", bad.Select(p => $"part {p.K} of {n}: {p.Verdict.Reason}"));
            return (new BootVerdict(outcome, said.Length == 0 ? failed : failed + "; " + said, null), report);
        }
        if (problems.Count > 0)
            return (new BootVerdict(BootOutcome.Fail, said, null), report);

        string head = skips > 0 ? $"self-tests: all {passed} passed, {skips} skipped" : $"self-tests: all {passed} passed";
        return (new BootVerdict(BootOutcome.Pass,
            head + (full ? ", and the executive and the session's shell ran" : "") + $", the x tests in {n} parts", passed), report);
    }

    /// <summary>The serial console wraps at 80 columns: a line may be split.</summary>
    private static string Joined(string log) => log.Replace("\r", "").Replace("\n", "");

    /// <summary>
    /// The parts' serial logs as one file, each under a line naming it, for
    /// what reads one boot's log (<c>cxk test headroom</c> takes each limit's
    /// largest use, so each part's run time is read against its own deadline).
    /// </summary>
    public static string JoinLogs(IReadOnlyList<(int K, string Path, string Text)> logs, int n) =>
        string.Concat(logs.Select(l => $"==== cxk verify-boot: part {l.K} of {n}, {l.Path} ====\n{l.Text}{(l.Text.EndsWith('\n') ? "" : "\n")}"));
}
