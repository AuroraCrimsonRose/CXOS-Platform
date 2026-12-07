// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text;
using CXEX.Tests.Differential;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The register report's committed baseline (roadmap 2.8a′4c;
/// language/CX_X_CODEGEN.md §3, §6): <c>cxk asm --regs</c> over every X
/// program in the tree, held to <c>tests/perf/regs.baseline</c>.
///
/// <para>A function is keyed by its name and a hash of its IR text, so a
/// change to an X source changes only its own key: the function is then
/// new, and not compared. A function whose IR is unchanged must report
/// exactly what the baseline says. A cost (spills, reloads, slot loads and
/// stores) that rose is a regression in the back end; anything else that
/// changed is an improvement the baseline has not recorded, and is
/// refused too, so that a later rise back to the old count cannot pass.
/// Regenerate with <c>REGS_BASELINE=update</c> and commit the file with the
/// change that earned it.</para>
///
/// <para>Too few functions found unchanged means the baseline no longer
/// measures the tree; that fails as well.</para>
/// </summary>
[Trait(Categories.Key, Categories.Unit)]
public class RegReportTests
{
    private sealed record Row(string Name, string Hash, long[] Counts)
    {
        /* vregs regs spills reloads loads stores depth, as the report prints them */
        public static readonly string[] Fields = { "vregs", "regs", "spills", "reloads", "loads", "stores", "depth" };
        public const int FirstCost = 2, EndCost = 6;
        public string Key => Name + " " + Hash;
        public string Line => Key + " " + string.Join(' ', Counts);
    }

    private static readonly string[] Header =
    {
        "# The register report's baseline (devkit/CXEX.Tests/Unit/RegReportTests.cs).",
        "# Per function: name, FNV-1a 64 of its IR text, then as `cxk asm --regs` prints:",
        "# vregs regs spills reloads loads stores depth (costs weighted by 8^loop depth).",
        "# Regenerate: REGS_BASELINE=update dotnet test --filter RegReportTests",
    };

    [Fact]
    public void The_register_report_matches_its_baseline_for_every_unchanged_function()
    {
        string repo = Requires.Repo();
        string cxk = Requires.Cxk();
        var now = Measure(repo, cxk);
        string file = Path.Combine(repo, "tests", "perf", "regs.baseline");

        long[] total = new long[Row.Fields.Length];
        foreach (var r in now.Values)
            for (int k = 0; k < total.Length; k++) total[k] += r.Counts[k];
        string summary = $"# {now.Count} functions; total " +
            string.Join(' ', Enumerable.Range(Row.FirstCost, Row.EndCost - Row.FirstCost).Select(k => $"{Row.Fields[k]} {total[k]}"));
        Console.WriteLine(summary);

        if (Environment.GetEnvironmentVariable("REGS_BASELINE") == "update")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var text = new StringBuilder();
            foreach (var h in Header) text.Append(h).Append('\n');
            text.Append(summary).Append('\n');
            foreach (var r in now.Values.OrderBy(r => r.Key, StringComparer.Ordinal)) text.Append(r.Line).Append('\n');
            File.WriteAllText(file, text.ToString());
            return;
        }

        Assert.True(File.Exists(file), $"no baseline at {file}: make one with REGS_BASELINE=update");
        var was = new Dictionary<string, Row>();
        foreach (var line in File.ReadAllLines(file))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var p = line.Split(' ');
            Assert.True(p.Length == 2 + Row.Fields.Length, $"a baseline line has {p.Length} fields: {line}");
            var r = new Row(p[0], p[1], p.Skip(2).Select(long.Parse).ToArray());
            was.Add(r.Key, r);
        }

        var worse = new List<string>();
        var better = new List<string>();
        int same = 0;
        foreach (var b in was.Values.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            if (!now.TryGetValue(b.Key, out var n)) continue;
            same++;
            if (n.Line == b.Line) continue;
            bool rose = false;
            for (int k = Row.FirstCost; k < Row.EndCost; k++) rose |= n.Counts[k] > b.Counts[k];
            (rose ? worse : better).Add($"  was {b.Line}\n  now {n.Line}");
        }
        Assert.True(worse.Count == 0,
            $"{worse.Count} functions whose IR is unchanged cost more than the baseline says:\n" + string.Join('\n', worse.Take(20)));
        Assert.True(better.Count == 0,
            $"{better.Count} functions whose IR is unchanged report better than the baseline: regenerate it " +
            "(REGS_BASELINE=update) and commit it with the change:\n" + string.Join('\n', better.Take(20)));
        Assert.True(same * 2 >= was.Count,
            $"only {same} of the baseline's {was.Count} functions are still in the tree unchanged: " +
            "it no longer measures the code, so regenerate it (REGS_BASELINE=update)");
    }

    /* Every function of every X program in the tree, as the back end
       reports it, keyed by name and IR. A function imported by several
       programs is one row; the same key reporting two ways is a failure,
       since the report must depend only on the IR. */
    private static Dictionary<string, Row> Measure(string repo, string cxk)
    {
        string os = Path.Combine(repo, "os");
        string[] std = { "-I", Path.Combine(os, "std") };
        string[] xc = HostBuild.XcIncludes(os).Append("--no-prelude").ToArray();
        IEnumerable<string> In(string d) => Directory.Exists(d)
            ? Directory.GetFiles(d, "*.xfxn").OrderBy(p => p, StringComparer.Ordinal) : Array.Empty<string>();
        var groups = new[]
        {
            (Files: In(Path.Combine(os, "apps")).Concat(In(Path.Combine(os, "std"))).ToList(), Args: std),
            /* The programs of os/xc; its other files are their libraries, which `cxk ir` refuses alone. */
            (Files: In(Path.Combine(os, "xc")).Where(p => Path.GetFileNameWithoutExtension(p) is var n
                && (n == "xc" || n.EndsWith("dump", StringComparison.Ordinal))).ToList(), Args: xc),
        };
        Assert.True(groups.Sum(g => g.Files.Count) >= 40, "too few X programs found");

        var rows = new Dictionary<string, Row>();
        foreach (var (files, args) in groups)
            for (int at = 0; at < files.Count; at += 50)
            {
                var chunk = files.Skip(at).Take(50).ToList();
                var ir = HostBuild.Run(cxk, new[] { "ir" }.Concat(args).Concat(chunk), repo);
                var rep = HostBuild.Run(cxk, new[] { "asm", "--regs" }.Concat(args).Concat(chunk), repo);
                Assert.True(ir.ExitCode == 0 && rep.ExitCode == 0, $"cxk failed:\n{ir.StdErr}\n{rep.StdErr}");
                var irs = Sections(ir.StdOut);
                var reps = Sections(rep.StdOut);
                Assert.Equal(irs.Count, reps.Count);
                for (int s = 0; s < irs.Count; s++)
                {
                    var hashes = FunctionHashes(irs[s]);
                    foreach (var line in reps[s].Split('\n'))
                    {
                        if (line.StartsWith("error", StringComparison.Ordinal))
                            Assert.Fail($"a program in the tree does not compile:\n{reps[s][..Math.Min(400, reps[s].Length)]}");
                        if (!line.StartsWith("fn ", StringComparison.Ordinal)) continue;
                        var p = line.Split(' ');
                        Assert.True(p.Length == 2 + 2 * Row.Fields.Length, $"a report line has {p.Length} fields: {line}");
                        for (int k = 0; k < Row.Fields.Length; k++) Assert.Equal(Row.Fields[k], p[2 + 2 * k]);
                        Assert.True(hashes.TryGetValue(p[1], out string? hash), $"`{p[1]}` is reported but not in the IR");
                        var r = new Row(p[1], hash!, Enumerable.Range(0, Row.Fields.Length).Select(k => long.Parse(p[3 + 2 * k])).ToArray());
                        if (rows.TryGetValue(r.Key, out var seen))
                            Assert.True(seen.Line == r.Line, $"one IR reported two ways:\n  {seen.Line}\n  {r.Line}");
                        else rows.Add(r.Key, r);
                    }
                }
            }
        return rows;
    }

    /* The text after each `== path` line, in order. */
    private static List<string> Sections(string output)
    {
        var parts = ("\n" + output.Replace("\r\n", "\n")).Split("\n== ");
        /* The split took each section's last newline with it; put it back,
           or the last function of every program but the last has no
           closing "\n}\n". */
        return parts.Skip(1).Select(p => p[(p.IndexOf('\n') + 1)..] + "\n").ToList();
    }

    /* Per function in a program's IR: FNV-1a 64 of its text, `fn @name(`
       through its closing brace. */
    private static Dictionary<string, string> FunctionHashes(string ir)
    {
        var map = new Dictionary<string, string>();
        int at = 0;
        while ((at = ir.IndexOf("fn @", at, StringComparison.Ordinal)) >= 0)
        {
            if (at > 0 && ir[at - 1] != '\n') { at += 4; continue; }
            int open = ir.IndexOf('(', at);
            int end = ir.IndexOf("\n}\n", at, StringComparison.Ordinal);
            if (open < 0 || end < 0) break;
            string name = ir[(at + 4)..open];
            ulong h = 14695981039346656037UL;
            for (int i = at; i < end + 2; i++) { h ^= ir[i]; h *= 1099511628211UL; }
            map[name] = h.ToString("x16");
            at = end + 2;
        }
        return map;
    }
}
