// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Tests;
using CXEX.Tools;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// Fixed limits in the OS sources, held against what the tree puts in them,
/// so a step that outgrows one is told by <c>dotnet test</c> in a second
/// rather than by a boot, or by nothing at all. The sources are read by
/// <see cref="SourceLimits"/>, as <c>cxk headroom</c> reads them.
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
    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_x_test_name_fits_the_kernels_record_and_is_its_own()
    {
        string repo = Requires.Repo();
        int max = SourceLimits.Constant(repo, "kernel/ktest_loader.c", "XT_NAME");
        Assert.Equal(max, SourceLimits.Constant(repo, "os/std/test.xfxn", "TEST_NAME_MAX"));

        var names = SourceLimits.XTestNames(repo);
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
        int max = SourceLimits.Constant(repo, "kernel/ktest_loader.c", "XT_MAX");
        int n = SourceLimits.XTestNames(repo).Count;
        Assert.True(n <= max, $"{n} x tests, past XT_MAX ({max}) in kernel/ktest_loader.c: raise it, its table is {max} names");
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_apps_commands_fit_the_shortcuts_table()
    {
        string repo = Requires.Repo();
        int rows = SourceLimits.Constant(repo, "os/apps/settings_app.xfxn", "SG_CROWS");
        int std = SourceLimits.Constant(repo, "os/std/toolkit.xfxn", "TK_CMD_STD");   // the toolkit's own, a row each after the app's

        var apps = SourceLimits.AppCommands(repo);
        Assert.NotEmpty(apps);
        var problems = apps.Where(a => a.Commands + std > rows)
            .Select(a => $"{a.App}: {a.Commands} commands and the toolkit's {std} need {a.Commands + std} rows; " +
                         $"Settings' Shortcuts table (SG_CROWS) has {rows} and drops the rest unseen")
            .ToList();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// The XT_DEADLINE_MS the headroom report reads the x run against is the
    /// deadline the run is given: one constant, not a number in two places.
    /// </summary>
    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_x_runs_deadline_is_the_one_its_limit_line_reports()
    {
        string repo = Requires.Repo();
        string text = File.ReadAllText(Path.Combine(repo, "kernel", "ktest_loader.c"));
        Assert.Matches(@"deadline = began \+ XT_DEADLINE_MS \* TIMER_NS_PER_TICK;", text);
        Assert.Matches(@"ktest_limit\(""x run \(ms\)"", [^;]*, XT_DEADLINE_MS\);", text);
        Assert.Matches(@"ktest_limit\(""x tests"", r\.cases, XT_MAX\);", text);
    }
}
