// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CXEX.Tools;

/// <summary>
/// A host suite's results in the shape a boot's take (<see cref="BootJson"/>),
/// so <see cref="SabotageJudge"/> judges a host-judged sabotage by the same
/// rules: red where it said, and nowhere it did not explain. Each result is
/// named with its suite's prefix (<see cref="SabotageFile.HostPrefix"/>,
/// <see cref="SabotageFile.DotnetPrefix"/>), as the expects name them.
/// </summary>
public static class HostSuite
{
    /// <summary>
    /// The kernel host tests' output under <c>-v</c> (kernel/test/host/runner.c):
    /// <c>[run] name</c>, its <c>FAIL</c> lines, then <c>[ok] name</c> or
    /// <c>[FAIL] name</c>. A test started and never finished is red: a
    /// sanitizer report ended the process in it. A nonzero exit with every
    /// test green (a leak found at exit) is a fail with no red test, which
    /// the judge reports as red elsewhere, never as caught.
    /// </summary>
    public static BootJson ParseHost(string stdout, string stderr, int exitCode)
    {
        var results = new List<BootTestResult>();
        string? current = null;
        var detail = new List<string>();
        bool summary = false;
        foreach (string raw in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.StartsWith("[run] ", StringComparison.Ordinal))
            {
                current = line[6..];
                detail = [];
            }
            else if (line.StartsWith("    FAIL ", StringComparison.Ordinal) && current is not null)
                detail.Add(line.Trim());
            else if ((line.StartsWith("[ok] ", StringComparison.Ordinal) || line.StartsWith("[FAIL] ", StringComparison.Ordinal))
                     && current is not null)
            {
                bool ok = line[1] == 'o';
                results.Add(new BootTestResult(results.Count, SabotageFile.HostPrefix + current, ok, detail.ToList()));
                current = null;
            }
            else if (line.StartsWith("host tests: ", StringComparison.Ordinal))
                summary = true;
        }
        if (current is not null)
        {
            var died = new List<string>(detail) { $"the process ended in this test (exit {exitCode})" };
            string? why = FirstReport(stderr);
            if (why is not null) died.Add(why);
            results.Add(new BootTestResult(results.Count, SabotageFile.HostPrefix + current, false, died));
        }

        if (results.Any(r => r.Failed))
            return new BootJson("fail", $"{results.Count(r => r.Failed)} host test(s) failed", results);
        if (exitCode == 0 && summary && results.Count > 0)
            return new BootJson("pass", $"all {results.Count} host tests passed", results);
        if (results.Count == 0)
            return new BootJson("inconclusive", $"no host test ran (exit {exitCode})", results);
        return new BootJson("fail", $"the host tests exited {exitCode} with every test passing" +
                            (FirstReport(stderr) is string r ? ": " + r : ""), results);
    }

    /// <summary>A sanitizer's first report line, if stderr has one.</summary>
    private static string? FirstReport(string stderr) =>
        stderr.Replace("\r\n", "\n").Split('\n')
              .FirstOrDefault(l => l.Contains("ERROR: AddressSanitizer", StringComparison.Ordinal)
                                || l.Contains("runtime error:", StringComparison.Ordinal)
                                || l.Contains("ERROR: LeakSanitizer", StringComparison.Ordinal))?.Trim();

    /// <summary>
    /// <c>dotnet test</c>'s TRX results. Null when there is no report (the
    /// build failed: never a verdict). No test run is inconclusive; a test
    /// skipped is never red.
    /// </summary>
    public static BootJson? FromTrx(TrxReport? report)
    {
        if (report is null) return null;
        var results = report.Tests.Select((t, i) =>
        {
            bool failed = t.Outcome is "Failed" or "Error" or "Timeout" or "Aborted";
            bool passed = t.Outcome == "Passed";
            var detail = t.Message is { Length: > 0 } m ? new List<string> { m.Split('\n')[0].Trim() } : [];
            return new BootTestResult(i, SabotageFile.DotnetPrefix + t.Name, passed, detail, Skipped: !passed && !failed);
        }).ToList();
        if (results.Count == 0) return new BootJson("inconclusive", "dotnet test ran no test", results);
        int red = results.Count(r => r.Failed);
        return red > 0 ? new BootJson("fail", $"{red} DevKit test(s) failed", results)
                       : new BootJson("pass", $"{results.Count(r => r.Passed)} DevKit tests passed", results);
    }

    /// <summary>
    /// <c>dotnet test --filter</c> for a narrowed dotnet run: each name the
    /// list holds (without its prefix) as a FullyQualifiedName to contain.
    /// </summary>
    public static string DotnetFilter(string onlyList) =>
        string.Join("|", onlyList.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('*'))
            .Select(l => l.StartsWith(SabotageFile.DotnetPrefix, StringComparison.Ordinal) ? l[SabotageFile.DotnetPrefix.Length..] : l)
            .Select(l => "FullyQualifiedName~" + l.Replace("(", "\\(").Replace(")", "\\)")));
}

/// <summary>
/// The baselines that passed, so a run on a tree that already passed one
/// skips it (Aurora, 2026-12-16: the clean boot before every run was the
/// longest wait for the shortest matrices). A baseline is the same when
/// the commit, the tree's state (tracked and untracked files, as
/// <see cref="TreeGuard.Fingerprint"/> sees it, the sabotage files left
/// out), what judges it, its test list, its arguments and the tool all
/// are; anything else boots it again. Only passes are kept: a red baseline
/// stops the run and is never remembered. Kept in
/// <c>build/sabotage/baselines.json</c>, the newest 64.
/// </summary>
public sealed class SabotageBaselines
{
    private const int Keep = 64;
    private readonly string _file;

    public SabotageBaselines(string file) => _file = file;

    public static string Key(string head, string tree, SabotageJudgeKind judge, string? filter,
                             IEnumerable<string> args, string tool)
    {
        var sb = new StringBuilder();
        foreach (string part in new[] { head, tree, judge.ToString(), filter ?? "", string.Join(" ", args), tool })
            sb.Append(part.Length).Append(':').Append(part).Append('\0');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>When the baseline with this key passed, or null if none did.</summary>
    public DateTimeOffset? Passed(string key) => Load().TryGetValue(key, out var at) ? at : null;

    /// <summary>Records a pass (written at once; a run that dies later keeps it).</summary>
    public void Record(string key, DateTimeOffset at)
    {
        var all = Load();
        all[key] = at;
        var keep = all.OrderByDescending(kv => kv.Value).Take(Keep).ToDictionary(kv => kv.Key, kv => kv.Value);
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, JsonSerializer.Serialize(keep.ToDictionary(kv => kv.Key, kv => kv.Value.ToString("O"))));
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        try
        {
            if (!File.Exists(_file)) return [];
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_file)) ?? [];
            var got = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var (k, v) in raw)
                if (DateTimeOffset.TryParse(v, out var at)) got[k] = at;
            return got;
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return [];   // an unreadable record forgets every baseline: the run boots them again
        }
    }
}
