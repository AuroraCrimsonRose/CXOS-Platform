// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text.RegularExpressions;
using CXEX.Tests;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// Fixed limits in the OS sources, held against what the tree puts in them,
/// so a step that outgrows one is told by <c>dotnet test</c> in a second
/// rather than by a boot, or by nothing at all.
///
/// <para>Each limit here once failed silently (HANDOFF, 2.8c5d): an x test's
/// name past 47 bytes was cut, and a narrowed boot then skipped it while
/// saying "3 passed"; Settings' Shortcuts table shows the first
/// <c>SG_CROWS</c> commands of an app and drops the rest without a word. The
/// kernel refuses an over-long or repeated name at run time too
/// (ktest_loader.c, xt_line), for a name these patterns cannot see.</para>
/// </summary>
public class FixedLimitTests
{
    private static readonly Regex TestRun = new(@"\btest_run\(\s*""([^""]*)""");
    private static readonly Regex Command = new(@"\bcommand\s*=\s*""");

    /// <summary>A <c>#define NAME n</c> (C) or <c>const NAME: u32 = n;</c> (X) in <paramref name="file"/>.</summary>
    private static int Constant(string repo, string file, string name)
    {
        string text = File.ReadAllText(Path.Combine(repo, file));
        var m = Regex.Match(text, $@"(?:#define\s+{name}\s+|const\s+{name}\s*:\s*\w+\s*=\s*)(\d+)");
        Assert.True(m.Success, $"{name} is not defined in {file}: this test reads it from there");
        return int.Parse(m.Groups[1].Value);
    }

    /// <summary>Every x test's name, from each <c>test_run("...")</c> in os/, the runner's own comment left out.</summary>
    private static List<(string Name, string File)> XTestNames(string repo)
    {
        var names = new List<(string, string)>();
        foreach (string f in Directory.EnumerateFiles(Path.Combine(repo, "os"), "*.xfxn", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(repo, f).Replace('\\', '/');
            if (rel == "os/std/test.xfxn") continue;            // its header's example
            foreach (string line in File.ReadLines(f))
            {
                if (line.TrimStart().StartsWith("//")) continue;
                foreach (Match m in TestRun.Matches(line)) names.Add((m.Groups[1].Value, rel));
            }
        }
        return names;
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_x_test_name_fits_the_kernels_record_and_is_its_own()
    {
        string repo = Requires.Repo();
        int max = Constant(repo, "kernel/ktest_loader.c", "XT_NAME");
        Assert.Equal(max, Constant(repo, "os/std/test.xfxn", "TEST_NAME_MAX"));

        var names = XTestNames(repo);
        Assert.True(names.Count > 100, $"found only {names.Count} test_run calls: the pattern no longer matches the sources");

        var problems = new List<string>();
        foreach (var (name, file) in names)
        {
            if (name.Length == 0) problems.Add($"{file}: a test with no name");
            else if (name.Length > max)
                problems.Add($"{file}: \"{name}\" is {name.Length} bytes, past XT_NAME ({max}): the kernel refuses it");
            if (name.Any(c => c < 0x20 || c > 0x7E)) problems.Add($"{file}: \"{name}\" has a byte the kernel shows as '?'");
        }
        foreach (var g in names.GroupBy(n => n.Name).Where(g => g.Count() > 1))
            problems.Add($"\"{g.Key}\" names {g.Count()} tests ({string.Join(", ", g.Select(n => n.File).Distinct())}): ktest.only could not tell them apart");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_x_tests_fit_the_kernels_table()
    {
        string repo = Requires.Repo();
        int max = Constant(repo, "kernel/ktest_loader.c", "XT_MAX");
        int n = XTestNames(repo).Count;
        Assert.True(n <= max, $"{n} x tests, past XT_MAX ({max}) in kernel/ktest_loader.c: raise it, its table is {max} names");
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_apps_commands_fit_the_shortcuts_table()
    {
        string repo = Requires.Repo();
        int rows = Constant(repo, "os/apps/settings_app.xfxn", "SG_CROWS");
        int std = Constant(repo, "os/std/toolkit.xfxn", "TK_CMD_STD");   // the toolkit's own, a row each after the app's

        var apps = Directory.GetFiles(Path.Combine(repo, "os", "config", "apps"), "*.xoin");
        Assert.NotEmpty(apps);
        var problems = new List<string>();
        foreach (string f in apps)
        {
            int own = File.ReadLines(f).Where(l => !l.TrimStart().StartsWith("//")).Sum(l => Command.Matches(l).Count);
            if (own + std > rows)
                problems.Add($"{Path.GetFileName(f)}: {own} commands and the toolkit's {std} need {own + std} rows; " +
                             $"Settings' Shortcuts table (SG_CROWS) has {rows} and drops the rest unseen");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
