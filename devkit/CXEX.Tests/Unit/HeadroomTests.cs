// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Tests;
using CXEX.Tools;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The headroom report (limits2, <see cref="Headroom"/>): the kernel's
/// <c>@ktest limit</c> lines read, each limit judged ok, near or past, and a
/// figure a whole boot should have written failing when it is not there.
/// </summary>
public class HeadroomTests
{
    private static string Line(string name, long used, long size) => $"\r\n@ktest\tlimit\t{name}\t{used}\t{size}\r\n";

    private static string WholeBoot(long arena = 9000, long ring = 20) =>
        Line("x tests", 163, 200) + Line("x run (ms)", 2150000, 2400000) + Line("event ring", ring, 32)
        + Line("text arena: Settings", arena, 12288) + Line("server's limit records", 3, 8);

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Limit_lines_are_read_anywhere_in_a_line_and_a_repeat_keeps_its_most()
    {
        string log = "[KTEST   ] - [INFO] - half a line@ktest\tlimit\tevent ring\t12\t32\r\n"
                   + Line("event ring", 9, 32) + Line("x tests", 5, 200)
                   + "@ktest\tlimit\tbroken\tten\t32\r\n";        // not digits: not a figure
        var uses = Headroom.FromSerial(log);
        Assert.Equal(["event ring", "x tests"], uses.Select(u => u.Name));
        Assert.Equal(12, uses[0].Used);
        Assert.Equal(32, uses[0].Size);
        Assert.All(uses, u => Assert.Equal("boot", u.Source));
    }

    [Theory]
    [Trait(Categories.Key, Categories.Unit)]
    [InlineData(89, 100, HeadroomLevel.Ok)]
    [InlineData(90, 100, HeadroomLevel.Near)]
    [InlineData(100, 100, HeadroomLevel.Near)]
    [InlineData(101, 100, HeadroomLevel.Over)]
    [InlineData(28, 32, HeadroomLevel.Ok)]           // 87.5%
    [InlineData(29, 32, HeadroomLevel.Near)]         // 90.6%
    [InlineData(0, 0, HeadroomLevel.Over)]           // no size is no room
    public void A_limit_is_near_from_ninety_percent_and_past_beyond_its_size(long used, long size, HeadroomLevel want)
    {
        Assert.Equal(want, new LimitUse("l", used, size, "boot", "").Level);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_whole_boot_with_every_figure_in_room_passes_and_the_boot_wins_over_the_tree()
    {
        var tree = new List<LimitUse> { new("x tests", 150, 200, "tree", "") };
        var rows = Headroom.Report(tree, Headroom.FromSerial(WholeBoot()), narrowed: false);
        Assert.False(Headroom.Fails(rows));
        var x = Assert.Single(rows, r => r.Name == "x tests");
        Assert.Equal(163, x.Use!.Used);
        Assert.Equal(Headroom.BootLimits.Length, rows.Count);
        var run = Assert.Single(rows, r => r.Name == "x run (ms)");
        Assert.Equal((HeadroomLevel.Ok, 89), (run.Level, run.Use!.Percent));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_limit_past_its_size_fails_and_one_near_only_warns()
    {
        var past = Headroom.Report([], Headroom.FromSerial(WholeBoot(arena: 12289)), narrowed: false);
        Assert.True(Headroom.Fails(past));
        Assert.Contains("past: text arena: Settings 12289 of 12288", Headroom.Summary(past));

        var near = Headroom.Report([], Headroom.FromSerial(WholeBoot(ring: 31)), narrowed: false);
        Assert.False(Headroom.Fails(near));
        Assert.Contains("near: event ring 31 of 32 (96%)", Headroom.Summary(near));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_row_of_the_summary_names_its_own_level_so_a_sabotage_can_name_any_one()
    {
        var s = Headroom.Summary(Headroom.Report([], Headroom.FromSerial(WholeBoot(arena: 12289, ring: 33)), narrowed: false));
        Assert.Contains("past: event ring 33 of 32", s);
        Assert.Contains("past: text arena: Settings 12289 of 12288", s);
        var near = Headroom.Summary(Headroom.Report([], Headroom.FromSerial(WholeBoot(arena: 12000, ring: 31)), narrowed: false));
        Assert.Contains("near: event ring 31 of 32 (96%)", near);
        Assert.Contains("near: text arena: Settings 12000 of 12288 (97%)", near);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_figure_a_whole_boot_left_out_fails_and_a_narrowed_boots_is_not_measured()
    {
        string log = WholeBoot().Replace(Line("event ring", 20, 32), "");
        var whole = Headroom.Report([], Headroom.FromSerial(log), narrowed: false);
        Assert.True(Headroom.Fails(whole));
        Assert.Equal(HeadroomLevel.Missing, Assert.Single(whole, r => r.Name == "event ring").Level);

        var narrowed = Headroom.Report([], Headroom.FromSerial(log), narrowed: true);
        Assert.False(Headroom.Fails(narrowed));
        Assert.Equal(HeadroomLevel.NotMeasured, Assert.Single(narrowed, r => r.Name == "event ring").Level);

        // no boot read at all: nothing is missing
        Assert.DoesNotContain(Headroom.Report([], null, narrowed: false), r => r.Level == HeadroomLevel.Missing);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_limit_line_between_a_tests_failure_and_its_result_leaves_the_failure_its_own()
    {
        string log = "\r\n@ktest\tbegin\r\n"
                   + "[KTEST   ] - [ERR ] - x: something\r\n[KTEST   ] - [ERR ] -   failed at step 7\r\n"
                   + Line("event ring", 3, 32)
                   + "\r\n@ktest\tresult\t0\tfail\t10\tx: something\r\n";
        var r = Assert.Single(SelfTestReport.Parse(log).Results);
        Assert.Contains("failed at step 7", r.Detail);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_tree_gives_each_of_its_limits_a_size()
    {
        var tree = Headroom.FromTree(Requires.Repo());
        Assert.Equal(["x tests", "x test name (bytes)", "Settings shortcut rows"], tree.Select(t => t.Name));
        Assert.All(tree, t => { Assert.True(t.Size > 0, t.Name); Assert.True(t.Used > 0, t.Name); });
    }
}
