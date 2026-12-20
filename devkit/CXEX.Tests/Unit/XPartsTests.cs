// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text;
using System.Text.RegularExpressions;
using CXEX.Disk;
using CXEX.Tests;
using CXEX.Tools;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The x run over more than one boot (limits3a, <see cref="XParts"/>): the
/// parts' boots judged as one, the part's record a copy of the image
/// carries, and both held to the kernel's side of them.
/// </summary>
public class XPartsTests
{
    // Five tests: a kernel one, three x tests, the runner's own.
    private static readonly string[] Names = ["heap kmalloc/kfree", "x: a", "x: b", "x: c", "x tests: the runner ran cleanly"];

    /// <summary>A part's log: each test passes where <paramref name="state"/> says
    /// p, is skipped for s and fails for f; the part's line unless left out.</summary>
    private static string Log(int k, int n, string state, bool partLine = true, string[]? names = null)
    {
        names ??= Names;
        var b = new StringBuilder();
        if (partLine) b.Append($"[CRASHLOG] - [ OK ] - {XParts.PartLine(k, n)}\r\n");
        b.Append("@ktest\tbegin\r\n");
        for (int i = 0; i < names.Length; i++)
            b.Append($"@ktest\tresult\t{i}\t{state[i] switch { 'p' => "pass", 's' => "skip", _ => "fail" }}\t{10 + i}\t{names[i]}\r\n");
        b.Append($"@ktest\tend\t{state.Count(c => c == 'p')}\t{names.Length}\t{state.Count(c => c == 's')}\r\n");
        return b.ToString();
    }

    private static XParts.Part Pass(int k, string log) => new(k, new BootVerdict(BootOutcome.Pass, "self-tests: all passed", 1), log);

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Parts_that_share_out_the_x_tests_pass_as_one_whole_boot()
    {
        // every second x test from the first, and the rest: as test.xfxn deals them
        var (v, tests) = XParts.Merge([Pass(1, Log(1, 2, "ppspp")), Pass(2, Log(2, 2, "pspsp"))], narrowed: false, full: true);
        Assert.Equal(BootOutcome.Pass, v.Outcome);
        Assert.Equal("self-tests: all 5 passed, and the executive and the session's shell ran, the x tests in 2 parts", v.Reason);
        Assert.Equal(5, v.TestsPassed);
        Assert.Equal(Names, tests.Results.Select(r => r.Name));
        Assert.All(tests.Results, r => Assert.True(r.Passed));
        Assert.Equal(Enumerable.Range(0, 5), tests.Results.Select(r => r.Index));
        Assert.Null(tests.DisagreesWith(5));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_x_test_run_in_two_parts_or_in_none_fails_the_boot()
    {
        var (twice, _) = XParts.Merge([Pass(1, Log(1, 2, "pppsp")), Pass(2, Log(2, 2, "ppspp"))], narrowed: false, full: false);
        Assert.Equal(BootOutcome.Fail, twice.Outcome);
        Assert.Contains("x: a ran in parts 1 and 2", twice.Reason);

        var (none, report) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(2, 2, "psspp"))], narrowed: false, full: false);
        Assert.Equal(BootOutcome.Fail, none.Outcome);
        Assert.Contains("x: a ran in no part", none.Reason);
        Assert.True(report.Results[1].Skipped);

        // a narrowed image (ktest.only) may leave a test out, never run one twice
        var (left, _) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(2, 2, "psspp"))], narrowed: true, full: false);
        Assert.Equal(BootOutcome.Pass, left.Outcome);
        Assert.Contains("all 4 passed, 1 skipped", left.Reason);
        var (twiceNarrowed, _) = XParts.Merge([Pass(1, Log(1, 2, "pppsp")), Pass(2, Log(2, 2, "ppspp"))], narrowed: true, full: false);
        Assert.Equal(BootOutcome.Fail, twiceNarrowed.Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_part_runs_every_other_test_and_says_which_part_it_ran()
    {
        var (skipped, _) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(2, 2, "spspp"))], narrowed: true, full: false);
        Assert.Equal(BootOutcome.Fail, skipped.Outcome);
        Assert.Contains("heap kmalloc/kfree skipped in 1 of 2 parts", skipped.Reason);

        // the runner's own test is not an x test: each part's runner must pass
        var (runner, _) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(2, 2, "ppsps"))], narrowed: true, full: false);
        Assert.Equal(BootOutcome.Fail, runner.Outcome);
        Assert.Contains("x tests: the runner ran cleanly skipped in 1 of 2 parts", runner.Reason);

        // a boot that never took its part ran the whole run
        var (unsaid, _) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(2, 2, "ppspp", partLine: false))], narrowed: false, full: false);
        Assert.Equal(BootOutcome.Fail, unsaid.Outcome);
        Assert.Contains("part 2 of 2 never said it ran its part", unsaid.Reason);

        // another part's line is not this part's
        var (wrong, _) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(1, 2, "ppspp"))], narrowed: false, full: false);
        Assert.Equal(BootOutcome.Fail, wrong.Outcome);

        var (other, _) = XParts.Merge([Pass(1, Log(1, 2, "pspsp")), Pass(2, Log(2, 2, "ppspp", names: ["heap kmalloc/kfree", "x: a", "x: B", "x: c", "x tests: the runner ran cleanly"]))],
                                      narrowed: false, full: false);
        Assert.Equal(BootOutcome.Fail, other.Outcome);
        Assert.Contains("named other self-tests", other.Reason);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_part_that_failed_names_its_part_and_its_failure_reaches_the_report()
    {
        var failed = new XParts.Part(2, new BootVerdict(BootOutcome.Fail, "the self-tests reported a failure: x: b", null), Log(2, 2, "psfsp"));
        var late = new XParts.Part(1, new BootVerdict(BootOutcome.Inconclusive, "no self-test summary yet", null), Log(1, 2, "ppspp"));
        var (v, tests) = XParts.Merge([late, failed], narrowed: false, full: true);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.Equal("part 1 of 2: no self-test summary yet; part 2 of 2: the self-tests reported a failure: x: b", v.Reason);
        Assert.True(tests.Results[2].Failed);
        Assert.Equal("x: b", tests.Results[2].Name);
        Assert.True(tests.Results[1].Passed);

        var (waiting, _) = XParts.Merge([late, Pass(2, Log(2, 2, "pspsp"))], narrowed: false, full: true);
        Assert.Equal(BootOutcome.Inconclusive, waiting.Outcome);

        // x: b run in both parts, failing in the first: the report keeps the
        // failure, and the reason names the failed part and the double run
        var first = new XParts.Part(1, new BootVerdict(BootOutcome.Fail, "the self-tests reported a failure: x: b", null), Log(1, 2, "ppfpp"));
        var (both, twice) = XParts.Merge([first, Pass(2, Log(2, 2, "pspsp"))], narrowed: false, full: true);
        Assert.True(twice.Results[2].Failed);
        Assert.Equal("part 1 of 2: the self-tests reported a failure: x: b; the x run's parts: x: b ran in parts 1 and 2", both.Reason);

        // and a part that only stopped, having run a test the other ran too, fails
        var (stopped, _) = XParts.Merge([new XParts.Part(1, late.Verdict, Log(1, 2, "ppppp")), Pass(2, Log(2, 2, "pspsp"))], narrowed: false, full: true);
        Assert.Equal(BootOutcome.Fail, stopped.Outcome);
        Assert.EndsWith("the x run's parts: x: b ran in parts 1 and 2", stopped.Reason);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Joined_logs_keep_each_parts_limits_for_the_headroom_report()
    {
        string a = "@ktest\tlimit\tx run (ms)\t1100000\t2400000\r\n", b = "@ktest\tlimit\tx run (ms)\t1200000\t2400000";
        string joined = XParts.JoinLogs([(1, "p1.log", a), (2, "p2.log", b)], 2);
        Assert.StartsWith("==== cxk verify-boot: part 1 of 2, p1.log ====\n", joined);
        Assert.Contains("==== cxk verify-boot: part 2 of 2, p2.log ====\n", joined);
        Assert.Equal(1200000, Headroom.FromSerial(joined).Single().Used);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_part_record_matches_the_kernels_layout_and_line()
    {
        string repo = Requires.Repo();
        string h = File.ReadAllText(Path.Combine(repo, "kernel", "diag", "crashrec.h"));
        long Define(string name) => long.Parse(Regex.Match(h, $@"#define\s+{name}\s+(\d+)u").Groups[1].Value);
        Assert.Equal(CrashLog.KindXPart, Define("XCRL_KIND_XPART"));
        Assert.Equal(CrashLog.XPartLba, Define("XCRL_XPART_LBA"));
        Assert.Equal(CrashLog.XPartMax, Define("XCRL_XPART_MAX"));
        Assert.Equal(CrashLog.XPartParts, Define("XCRL_XPART_PARTS"));
        Assert.Equal(XParts.MaxParts, CrashLog.XPartParts);
        // the kernel's line, its digits put in at 14 and 19 (crashlog.c, xpart_take)
        string c = File.ReadAllText(Path.Combine(repo, "kernel", "diag", "crashlog.c"));
        Assert.Contains("char line[] = \"x tests: part ? of ?\";", c);
        Assert.Equal('3', XParts.PartLine(3, 7)[14]);
        Assert.Equal('7', XParts.PartLine(3, 7)[19]);
        Assert.Equal("x tests: part ? of ?".Length, XParts.PartLine(3, 7).Length);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Arming_a_part_writes_a_sealed_record_at_its_place()
    {
        // a disk with a CRASH partition: what the build makes, without the build
        using var disk = new MemoryStream(HwDiffTests.Image());
        var area = CrashLog.FindArea(disk)!.Value;
        CrashLog.ArmXPart(disk, 2, 3);
        var hdr = new byte[512];
        disk.Seek((area.Lba + CrashLog.XPartLba) * 512, SeekOrigin.Begin);
        disk.ReadExactly(hdr);
        var text = new byte[3];
        disk.Seek((area.Lba + CrashLog.XPartLba + 1) * 512, SeekOrigin.Begin);
        disk.ReadExactly(text);
        Assert.Equal("2 3", Encoding.ASCII.GetString(text));
        Assert.Equal(CrashLog.Seal(CrashLog.KindXPart, text), hdr);
        // the crash record's own place is untouched: the boot is an ordinary one
        Assert.Equal(CrashAreaState.Empty, CrashLog.Read(disk).State);

        Assert.Throws<ArgumentOutOfRangeException>(() => CrashLog.ArmXPart(disk, 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => CrashLog.ArmXPart(disk, 3, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => CrashLog.ArmXPart(disk, 1, CrashLog.XPartParts + 1));
    }
}
