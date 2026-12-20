// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Tools;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// <c>cxk test sabotage</c>'s parts (roadmap 1.5d3): the sabotage file, the
/// judge, and the backup and restore. Each case is a trap a hand-written
/// matrix script fell into (memory: mistakes-not-to-repeat).
/// </summary>
public class SabotageTests
{
    private const string Two = """
        # two sabotages in one file
        [owner]
        expect = x: sync: a mutex's word is its owner @ step 21
        group = a
        edit = os/std/sync.xfxn
        <<<
            if (a || b) { x = ~y; }   # C's || and ~ and a hash, as written
        ===
            if (0) { x = ~y; }
        >>>

        [wake]
        expect = hang
        edit = kernel/a.c
        <<<
        one
        two
        ===
        >>>
        """;

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_file_reads_with_its_text_taken_as_written()
    {
        var all = SabotageFile.Parse(Two);
        Assert.Equal(2, all.Count);
        Assert.Equal("    if (a || b) { x = ~y; }   # C's || and ~ and a hash, as written", all[0].Edits[0].Old);
        Assert.Equal("x: sync: a mutex's word is its owner", all[0].Expects[0].Name);
        Assert.Equal("step 21", all[0].Expects[0].Detail);
        Assert.Equal("a", all[0].Group);
        Assert.True(all[1].Hangs);
        Assert.Equal("one\ntwo", all[1].Edits[0].Old);
        Assert.Equal("", all[1].Edits[0].New);
    }

    [Theory]
    [Trait(Categories.Key, Categories.Unit)]
    [InlineData("[a]\nedit = f\n<<<\nx\n===\ny\n>>>\n", "has no expect")]
    [InlineData("[a]\nexpect = t\n", "has no edit")]
    [InlineData("[a]\nexpect = hang\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n", "booted alone")]
    [InlineData("[a]\nexpect = full\nedit = f\n<<<\nx\n===\ny\n>>>\n", "needs '@ <text>'")]
    [InlineData("[a]\nexpect = full @ prompt\nexpect = t\nedit = f\n<<<\nx\n===\ny\n>>>\n", "can expect nothing else")]
    [InlineData("[a]\nexpect = full @ prompt\nexpect = hang\nedit = f\n<<<\nx\n===\ny\n>>>\n", "can expect nothing else")]
    [InlineData("[a]\nexpect = full @ prompt\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n", "booted alone")]
    [InlineData("[a]\nexpect = full @ prompt\nnarrow = yes\nedit = f\n<<<\nx\n===\ny\n>>>\n", "no test to narrow")]
    [InlineData("[a]\nexpect = full @ prompt\nexpect = full @ banner\nedit = f\n<<<\nx\n===\ny\n>>>\n", "two full-boot failures")]
    [InlineData("[a]\nexpect = t\nedit = ../x\n<<<\nx\n===\ny\n>>>\n", "inside the tree")]
    [InlineData("[a]\nexpect = t\nedit = f\n<<<\nx\n===\nx\n>>>\n", "changes nothing")]
    [InlineData("[a]\nexpect = t\nedit = f\n<<<\nx\n", "no '==='")]
    [InlineData("[a]\nexpect = t\nedit = f\n<<<\nx\n===\ny\n>>>\n[a]\n", "named twice")]
    [InlineData("[a]\nexpect = t\nwhat = 1\n", "unknown key")]
    [InlineData("[a]\nexpect = host: k\nexpect = x: t\nedit = f\n<<<\nx\n===\ny\n>>>\n", "judged one way")]
    [InlineData("[a]\nexpect = host: k\nexpect = dotnet: T.m\nedit = f\n<<<\nx\n===\ny\n>>>\n", "judged one way")]
    [InlineData("[a]\nexpect = host: k\nexpect = hang\nedit = f\n<<<\nx\n===\ny\n>>>\n", "cannot also expect a hang")]
    [InlineData("[a]\nexpect = dotnet: T.m\nboot = --cpu max\nedit = f\n<<<\nx\n===\ny\n>>>\n", "no boot to give arguments to")]
    [InlineData("[a]\nexpect = host: k\nnarrow = yes\nedit = f\n<<<\nx\n===\ny\n>>>\n", "narrow is for boots and dotnet")]
    [InlineData("[a]\nexpect = t\nspeed = quick\n", "speed is fast or slow")]
    public void A_malformed_file_is_refused_with_its_line(string text, string message)
    {
        var e = Assert.Throws<FormatException>(() => SabotageFile.Parse(text));
        Assert.Contains(message, e.Message);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_edit_applies_only_to_text_that_occurs_once()
    {
        var e = new SabotageEdit("f", "check();", "0;", 1);
        Assert.Equal("a 0; b", SabotageFile.Apply("a check(); b", e).Result);
        // 1.3b: the pattern also matched an older function's identical check
        Assert.Contains("occurs 2 times", SabotageFile.Apply("check(); check();", e).Problem);
        Assert.Contains("occurs 0 times", SabotageFile.Apply("nothing", e).Problem);
        Assert.Contains("CR line endings", SabotageFile.Apply("check();\r\n", e).Problem);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Groups_become_one_run_and_others_run_alone()
    {
        string text = "[a]\nexpect = t\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n" +
                      "[b]\nexpect = t\nedit = f\n<<<\nx\n===\ny\n>>>\n" +
                      "[c]\nexpect = u\ngroup = g\nedit = h\n<<<\nx\n===\ny\n>>>\n";
        var runs = SabotageFile.Runs(SabotageFile.Parse(text));
        Assert.Equal(["a+c", "b"], runs.Select(r => string.Join("+", r.Select(s => s.Name))));
    }

    private static BootTestResult R(int i, string name, bool passed, params string[] detail) => new(i, name, passed, detail);
    private static Sabotage S(string name, params SabotageExpect[] expects) =>
        new(name, [new SabotageEdit("f", "x", "y", 1)], expects, false, null, [], 1);
    private static SabotageExpect E(string name, string? detail = null, bool prefix = false) => new(name, prefix, detail);

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_sabotage_is_caught_only_where_it_said()
    {
        var boot = new BootJson("fail", "self-tests failed", [R(0, "a", true), R(1, "owner", false, "failed at step 21")]);
        Assert.Equal(SabotageVerdict.Caught, SabotageJudge.Judge([S("s", E("owner", "step 21"))], boot)[0].Verdict);
        // the right test, the wrong step (1.1d: red for the wrong reason)
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([S("s", E("owner", "step 22"))], boot)[0].Verdict);
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([S("s", E("other"))], boot)[0].Verdict);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_red_nothing_in_the_run_names_fails_every_sabotage_in_it()
    {
        var boot = new BootJson("fail", "", [R(0, "a", false), R(1, "b", false), R(2, "c", false)]);
        var got = SabotageJudge.Judge([S("s", E("a")), S("t", E("b"))], boot);
        Assert.All(got, o => Assert.Equal(SabotageVerdict.RedElsewhere, o.Verdict));
        Assert.Contains("also red at c", got[0].Detail);
        // a prefix explains every test it matches ("not run" after a hang)
        var withPrefix = SabotageJudge.Judge([S("s", E("a")), S("t", E("", prefix: true))], boot);
        Assert.All(withPrefix, o => Assert.Equal(SabotageVerdict.Caught, o.Verdict));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_green_or_silent_boot_is_never_caught()
    {
        var s = S("s", E("a"));
        Assert.Equal(SabotageVerdict.Green, SabotageJudge.Judge([s], new BootJson("pass", "", [R(0, "a", true)]))[0].Verdict);
        Assert.Equal(SabotageVerdict.Inconclusive, SabotageJudge.Judge([s], new BootJson("inconclusive", "timed out", []))[0].Verdict);
        // a panic with every self-test passed is red, but at no test it named
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([s], new BootJson("fail", "panic", [R(0, "a", true)]))[0].Verdict);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_hang_sabotage_is_caught_by_a_hang_only()
    {
        var s = new Sabotage("h", [new SabotageEdit("f", "x", "y", 1)], [], true, null, [], 1);
        Assert.Equal(SabotageVerdict.Caught, SabotageJudge.Judge([s], new BootJson("inconclusive", "timed out", []))[0].Verdict);
        Assert.Equal(SabotageVerdict.Green, SabotageJudge.Judge([s], new BootJson("pass", "", []))[0].Verdict);
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([s], new BootJson("fail", "", [R(0, "a", false)]))[0].Verdict);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_full_boot_sabotage_reads_back_alone_and_unnarrowed()
    {
        var all = SabotageFile.Parse("[e]\nexpect = full @ the shell's prompt\nedit = f\n<<<\nx\n===\ny\n>>>\n"
                                   + "[t]\nexpect = t\nedit = f\n<<<\nx\n===\ny\n>>>\n");
        var s = all[0];
        Assert.Equal("the shell's prompt", s.FullBoot);
        Assert.Empty(s.Expects);
        Assert.False(s.Hangs);
        Assert.Null(SabotageNarrowing.Filter([s], narrowAll: true));   // whole, even under --narrow
        Assert.Null(all[1].FullBoot);                                  // not carried to the next
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_headroom_sabotage_reads_back_alone_and_whole_and_refuses_company()
    {
        var s = SabotageFile.Parse("[h]\nexpect = headroom @ event ring (not reported)\nedit = f\n<<<\nx\n===\ny\n>>>\n")[0];
        Assert.Equal("event ring (not reported)", s.Headroom);
        Assert.Empty(s.Expects);
        Assert.Equal(SabotageJudgeKind.Boot, s.Judge);
        Assert.Null(SabotageNarrowing.Filter([s], narrowAll: true));
        foreach (string extra in new[] { "expect = t\n", "group = g\n", "narrow = yes\n", "expect = hang\n", "expect = headroom @ other\n" })
            Assert.Throws<FormatException>(() =>
                SabotageFile.Parse("[h]\nexpect = headroom @ x\n" + extra + "edit = f\n<<<\nx\n===\ny\n>>>\n"));
        Assert.Throws<FormatException>(() => SabotageFile.Parse("[h]\nexpect = headroom\nedit = f\n<<<\nx\n===\ny\n>>>\n"));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_headroom_sabotage_is_caught_only_by_a_passing_boot_whose_report_fails_as_named()
    {
        var s = new Sabotage("h", [new SabotageEdit("f", "x", "y", 1)], [], false, null, [], 1, Headroom: "event ring (not reported)");
        List<LimitUse> All(long ring) => Headroom.BootLimits.Select(n => new LimitUse(n, n == "event ring" ? ring : 1, 32, "boot", "")).ToList();
        SabotageVerdict J(BootJson b) => SabotageJudge.Judge([s], b, [])[0].Verdict;
        var missing = All(1).Where(l => l.Name != "event ring").ToList();
        Assert.Equal(SabotageVerdict.Caught, J(new BootJson("pass", "", [R(0, "a", true)], missing)));
        Assert.Equal(SabotageVerdict.Green, J(new BootJson("pass", "", [R(0, "a", true)], All(1))));
        // failed, but for another limit: past its size, not missing
        Assert.Equal(SabotageVerdict.RedElsewhere, J(new BootJson("pass", "", [R(0, "a", true)], All(33))));
        // a red self-test, or no verdict, is never this sabotage's catch
        Assert.Equal(SabotageVerdict.RedElsewhere, J(new BootJson("fail", "", [R(0, "a", false)], missing)));
        Assert.Equal(SabotageVerdict.Inconclusive, J(new BootJson("inconclusive", "timed out", [], missing)));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Verify_boots_json_carries_the_boots_limits_to_the_judge()
    {
        string log = "\r\n@ktest\tbegin\r\n\r\n@ktest\tresult\t0\tpass\t1\ta\r\n\r\n@ktest\tend\t1\t1\t0\r\n"
                   + "\r\n@ktest\tlimit\tevent ring\t7\t32\r\n";
        string json = SelfTestReport.Json(new BootVerdict(BootOutcome.Pass, "ok", 0), SelfTestReport.Parse(log), "a.img", "a.log",
                                          full: false, cpu: null, Headroom.FromSerial(log));
        var l = Assert.Single(BootJson.Parse(json)!.Limits!);
        Assert.Equal(("event ring", 7L, 32L), (l.Name, l.Used, l.Size));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_full_boot_sabotage_is_caught_only_with_every_test_green_and_its_reason()
    {
        var s = new Sabotage("e", [new SabotageEdit("f", "x", "y", 1)], [], false, null, [], 1, FullBoot: "the shell's prompt");
        SabotageVerdict J(BootJson b) => SabotageJudge.Judge([s], b)[0].Verdict;
        string waiting = "self-tests: all 9 passed, the executive ran, but the shell's prompt has not appeared";
        Assert.Equal(SabotageVerdict.Caught, J(new BootJson("inconclusive", waiting, [R(0, "a", true)])));
        Assert.Equal(SabotageVerdict.Caught, J(new BootJson("fail", waiting, [R(0, "a", true)])));
        Assert.Equal(SabotageVerdict.Green, J(new BootJson("pass", "self-tests: all 9 passed, and the executive and the shell ran", [R(0, "a", true)])));
        // stopped for another reason: the banner, or a hang before the summary
        Assert.Equal(SabotageVerdict.RedElsewhere, J(new BootJson("inconclusive", "self-tests: all 9 passed, the executive loaded, but its banner has not appeared", [])));
        Assert.Equal(SabotageVerdict.RedElsewhere, J(new BootJson("inconclusive", "no self-test summary yet", [])));
        // a red self-test is never this sabotage's catch, whatever the reason says
        Assert.Equal(SabotageVerdict.RedElsewhere, J(new BootJson("fail", waiting, [R(0, "a", false)])));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Verify_boot_json_reads_back()
    {
        string json = SelfTestReport.Json(new BootVerdict(BootOutcome.Fail, "1 failed", 0),
            SelfTestReport.Parse("@ktest\tbegin\n[KTEST   ] - [ERR ] - failed at step 3\n@ktest\tresult\t0\tfail\t5\tx: one\n@ktest\tresult\t1\tskip\t0\tx: two\n@ktest\tend\t0\t2\t1\n"),
            "img", "log", true, null);
        var b = BootJson.Parse(json)!;
        Assert.Equal("fail", b.Outcome);
        Assert.Equal("x: one", b.Results[0].Name);
        Assert.Equal(["failed at step 3"], b.Results[0].Detail);
        Assert.False(b.Results[0].Skipped);
        Assert.True(b.Results[1].Skipped);
        Assert.False(b.Results[1].Failed);
        Assert.Null(BootJson.Parse("not json"));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_skipped_test_is_never_red()
    {
        var skip = new BootTestResult(1, "owner", false, [], Skipped: true);
        Assert.False(E("owner").Matches(skip));
        // a red at a skipped test the run did not name is no red at all
        var boot = new BootJson("fail", "", [R(0, "a", false), skip]);
        Assert.Equal(SabotageVerdict.Caught, SabotageJudge.Judge([S("s", E("a"))], boot)[0].Verdict);
        // nor does a skip satisfy an expect
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([S("s", E("a")), S("t", E("owner"))], boot)[1].Verdict);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_narrowed_run_names_the_tests_it_expects_and_nothing_else()
    {
        string text = "[a]\nexpect = x: one @ step 2\nexpect = x: t*\nnarrow = yes\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n" +
                      "[b]\nexpect = x: one\nnarrow = yes\ngroup = g\nedit = h\n<<<\nx\n===\ny\n>>>\n" +
                      "[c]\nexpect = k\nedit = f\n<<<\nx\n===\ny\n>>>\n" +
                      "[d]\nexpect = hang\nedit = f\n<<<\nx\n===\ny\n>>>\n";
        var runs = SabotageFile.Runs(SabotageFile.Parse(text));
        Assert.Equal("x: one\nx: t*\n", SabotageNarrowing.Filter(runs[0], narrowAll: false));
        Assert.Null(SabotageNarrowing.Filter(runs[1], narrowAll: false));
        Assert.Equal("k\n", SabotageNarrowing.Filter(runs[1], narrowAll: true));
        // a hang names no test: never narrowed
        Assert.Null(SabotageNarrowing.Filter(runs[2], narrowAll: true));

        Assert.Throws<FormatException>(() => SabotageFile.Parse("[a]\nexpect = t\nnarrow = maybe\nedit = f\n<<<\nx\n===\ny\n>>>\n"));
        Assert.Throws<FormatException>(() => SabotageFile.Parse("[a]\nexpect = hang\nnarrow = yes\nedit = f\n<<<\nx\n===\ny\n>>>\n"));
        Assert.Throws<FormatException>(() => SabotageFile.Runs(SabotageFile.Parse(
            "[a]\nexpect = t\nnarrow = yes\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n[b]\nexpect = t\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n")));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_narrowed_baseline_must_pass_and_run_every_test_it_names()
    {
        const string filter = "x: one\nx: t*\n";
        var ran = new BootJson("pass", "", [R(0, "k", false) with { Skipped = true }, R(1, "x: one", true), R(2, "x: two", true),
                                            R(3, SabotageNarrowing.RunnerTest, true)]);
        Assert.Null(SabotageNarrowing.BaselineProblem(filter, ran));
        // a kernel that ignored the list
        var wide = new BootJson("pass", "", [R(0, "k", true), R(1, "x: one", true), R(2, "x: two", true)]);
        Assert.Contains("not narrowed", SabotageNarrowing.BaselineProblem(filter, wide));
        var missing = new BootJson("pass", "", [R(0, "x: one", true), R(1, "x: two", false) with { Skipped = true }]);
        Assert.Contains("no test named x: t*", SabotageNarrowing.BaselineProblem(filter, missing));
        Assert.Contains("not green", SabotageNarrowing.BaselineProblem(filter, new BootJson("fail", "red", [])));
    }

    private static string Scratch()
    {
        string d = Path.Combine(Path.GetTempPath(), "cxk-sabotage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Two_edits_to_one_file_restore_the_original()
    {
        // 2026-10-28 and 1.3e: a backup per edit restored the half-sabotaged copy
        string repo = Scratch();
        try
        {
            string f = Path.Combine(repo, "a.c");
            File.WriteAllText(f, "one\ntwo\n");
            var g = new TreeGuard(repo, Path.Combine(repo, "state"));
            Assert.Null(g.Apply([new SabotageEdit("a.c", "one", "ONE", 1), new SabotageEdit("a.c", "two", "TWO", 2)]));
            Assert.Equal("ONE\nTWO\n", File.ReadAllText(f));
            Assert.Empty(g.Restore());
            Assert.Equal("one\ntwo\n", File.ReadAllText(f));
            Assert.False(g.Pending);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_run_that_died_is_restored_by_the_next()
    {
        string repo = Scratch();
        try
        {
            string f = Path.Combine(repo, "a.c");
            File.WriteAllText(f, "one\n");
            Assert.Null(new TreeGuard(repo, Path.Combine(repo, "state")).Apply([new SabotageEdit("a.c", "one", "ONE", 1)]));
            // that guard is gone without restoring; a new one finds its manifest
            var next = new TreeGuard(repo, Path.Combine(repo, "state"));
            Assert.True(next.Pending);
            Assert.Empty(next.Restore());
            Assert.Equal("one\n", File.ReadAllText(f));
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_restore_that_died_partway_is_finished_by_the_next()
    {
        // 2026-12-06: a restore that died after putting a.c back (and deleting
        // its backup) left a manifest still naming a.c, and every later run
        // stopped on "the backup of a.c is missing"
        string repo = Scratch();
        try
        {
            string a = Path.Combine(repo, "a.c"), b = Path.Combine(repo, "b.c");
            File.WriteAllText(a, "one\n");
            File.WriteAllText(b, "two\n");
            string state = Path.Combine(repo, "state");
            int writes = 0;
            var dies = new TreeGuard(repo, state, p =>
            {
                // the restore's second write (b.c) dies, after a.c went back
                if (p.EndsWith("b.c", StringComparison.Ordinal) && ++writes == 2)
                    throw new InvalidOperationException("the run dies");
            });
            Assert.Null(dies.Apply([new SabotageEdit("a.c", "one", "ONE", 1), new SabotageEdit("b.c", "two", "TWO", 2)]));
            Assert.Throws<InvalidOperationException>(() => dies.Restore());
            var next = new TreeGuard(repo, state);
            Assert.True(next.Pending);
            Assert.Empty(next.Restore());
            Assert.Equal("one\n", File.ReadAllText(a));
            Assert.Equal("two\n", File.ReadAllText(b));
            Assert.False(next.Pending);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_file_held_open_for_a_moment_is_written_once_it_is_free()
    {
        // 2026-12-06: Windows refuses a write while another process maps the
        // file (the code graph's indexer, re-reading what the run edited), and
        // the run died there with the tree half sabotaged
        string repo = Scratch();
        try
        {
            string a = Path.Combine(repo, "a.c");
            File.WriteAllText(a, "one\n");
            int refusals = 0;
            var g = new TreeGuard(repo, Path.Combine(repo, "state"), p =>
            {
                if (refusals < 3) { refusals++; throw new IOException("a user-mapped section is open"); }
            });
            Assert.Null(g.Apply([new SabotageEdit("a.c", "one", "ONE", 1)]));
            Assert.Equal("ONE\n", File.ReadAllText(a));
            refusals = 0;
            Assert.Empty(g.Restore());
            Assert.Equal("one\n", File.ReadAllText(a));
            Assert.False(g.Pending);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_file_that_stays_locked_fails_the_apply_with_the_tree_restored()
    {
        string repo = Scratch();
        try
        {
            File.WriteAllText(Path.Combine(repo, "a.c"), "one\n");
            File.WriteAllText(Path.Combine(repo, "b.c"), "two\n");
            var g = new TreeGuard(repo, Path.Combine(repo, "state"), p =>
            {
                if (p.EndsWith("b.c", StringComparison.Ordinal)) throw new IOException("locked for good");
            }, retryDelay: TimeSpan.Zero);
            string? why = g.Apply([new SabotageEdit("a.c", "one", "ONE", 1), new SabotageEdit("b.c", "two", "TWO", 2)]);
            Assert.Contains("b.c could not be written", why);
            Assert.Equal("one\n", File.ReadAllText(Path.Combine(repo, "a.c")));
            Assert.Equal("two\n", File.ReadAllText(Path.Combine(repo, "b.c")));
            Assert.False(g.Pending);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_edit_that_does_not_apply_leaves_the_run_restored()
    {
        string repo = Scratch();
        try
        {
            File.WriteAllText(Path.Combine(repo, "a.c"), "one\n");
            File.WriteAllText(Path.Combine(repo, "b.c"), "x x\n");
            var g = new TreeGuard(repo, Path.Combine(repo, "state"));
            string? p = g.Apply([new SabotageEdit("a.c", "one", "ONE", 1), new SabotageEdit("b.c", "x", "y", 2)]);
            Assert.Contains("occurs 2 times", p);
            Assert.Equal("one\n", File.ReadAllText(Path.Combine(repo, "a.c")));
            Assert.False(g.Pending);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_trx_file_is_counted_by_outcome()
    {
        const string trx = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
              <UnitTestResult testName="A.one" outcome="Passed" />
              <UnitTestResult testName="A.two" outcome="Failed" />
              <UnitTestResult testName="KernelHostTests.k" outcome="NotExecuted" />
            </Results></TestRun>
            """;
        var r = TrxReport.Parse(trx)!;
        Assert.Equal((1, 1, 1), (r.Passed, r.Failed, r.Skipped));
        Assert.Single(r.Where(t => t.Name.Contains("KernelHostTests")).Tests);
        Assert.Null(TrxReport.Parse("<unclosed"));
    }

    private const string Fast = """
        [keymap]
        expect = host: keymap_caps
        edit = kernel/drivers/input/keymap.c
        <<<
        a
        ===
        b
        >>>

        [keymap-slow]
        expect = host: keymap_ctrl
        speed = slow
        edit = kernel/drivers/input/keymap.c
        <<<
        c
        ===
        d
        >>>

        [parser]
        expect = dotnet: CXEX.Tests.Unit.SabotageTests.A_*
        narrow = yes
        edit = devkit/CXEX.Tools/Sabotage.cs
        <<<
        e
        ===
        f
        >>>

        [boot]
        expect = x: sync: one
        edit = os/std/sync.xfxn
        <<<
        g
        ===
        h
        >>>

        [boot-fast]
        expect = k: two
        speed = fast
        edit = kernel/a.c
        <<<
        i
        ===
        j
        >>>
        """;

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_expects_prefix_names_its_judge_and_host_judges_are_fast_unless_slow()
    {
        var all = SabotageFile.Parse(Fast);
        Assert.Equal([SabotageJudgeKind.Host, SabotageJudgeKind.Host, SabotageJudgeKind.Dotnet, SabotageJudgeKind.Boot, SabotageJudgeKind.Boot],
                     all.Select(x => x.Judge).ToArray());
        Assert.Equal([true, false, true, false, true], all.Select(x => x.Fast).ToArray());
        Assert.Equal("host: keymap_caps", all[0].Expects[0].Name);
        // a host run is never narrowed: its suite runs whole in a second
        Assert.Null(SabotageNarrowing.Filter([all[0]], narrowAll: true));
        Assert.Equal("dotnet: CXEX.Tests.Unit.SabotageTests.A_*\n", SabotageNarrowing.Filter([all[2]], narrowAll: false));
        Assert.Equal("FullyQualifiedName~CXEX.Tests.Unit.SabotageTests.A_", HostSuite.DotnetFilter("dotnet: CXEX.Tests.Unit.SabotageTests.A_*\n"));
    }

    [Theory]
    [Trait(Categories.Key, Categories.Unit)]
    [InlineData("expect = host: k", "expect = x: t", "judged differently")]
    [InlineData("expect = host: k", "expect = host: m\nspeed = slow", "only one is fast")]
    public void A_group_agrees_on_its_judge_and_speed(string first, string second, string message)
    {
        string text = $"[a]\n{first}\ngroup = g\nedit = f\n<<<\nx\n===\ny\n>>>\n[b]\n{second}\ngroup = g\nedit = f\n<<<\nz\n===\nw\n>>>\n";
        var e = Assert.Throws<FormatException>(() => SabotageFile.Runs(SabotageFile.Parse(text)));
        Assert.Contains(message, e.Message);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Host_output_reads_as_results_a_test_the_process_died_in_red()
    {
        var pass = HostSuite.ParseHost("[run] a\n[ok] a\n[run] b\n[ok] b\nhost tests: all 2 passed\n", "", 0);
        Assert.Equal("pass", pass.Outcome);
        Assert.Equal(["host: a", "host: b"], pass.Results.Select(r => r.Name).ToArray());

        var fail = HostSuite.ParseHost("[run] a\n    FAIL x.c:3: caps (got 0x41, want 0x61)\n[FAIL] a\n[run] b\n[ok] b\nhost tests: 1 of 2 failed\n", "", 1);
        Assert.Equal("fail", fail.Outcome);
        Assert.True(fail.Results[0].Failed);
        Assert.Equal("FAIL x.c:3: caps (got 0x41, want 0x61)", fail.Results[0].Detail[0]);
        Assert.True(fail.Results[1].Passed);

        // the sanitizer ended the process inside b: b is red, with the report
        var died = HostSuite.ParseHost("[run] a\n[ok] a\n[run] b\n", "==1==ERROR: AddressSanitizer: heap-buffer-overflow\n", -1073740791);
        Assert.Equal("fail", died.Outcome);
        Assert.True(died.Results[1].Failed);
        Assert.Contains(died.Results[1].Detail, d => d.Contains("AddressSanitizer"));

        // every test green and still a failing exit (a leak at exit): red with no test to name
        var leak = HostSuite.ParseHost("[run] a\n[ok] a\nhost tests: all 1 passed\n", "ERROR: LeakSanitizer: detected memory leaks\n", 1);
        Assert.Equal("fail", leak.Outcome);
        Assert.DoesNotContain(leak.Results, r => r.Failed);
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([S("s", E("host: a"))], leak)[0].Verdict);

        Assert.Equal("inconclusive", HostSuite.ParseHost("", "not found", 2).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_host_sabotage_is_caught_only_where_it_said()
    {
        var res = HostSuite.ParseHost("[run] a\n    FAIL x.c:3: caps\n[FAIL] a\n[run] b\n[ok] b\nhost tests: 1 of 2 failed\n", "", 1);
        Assert.Equal(SabotageVerdict.Caught, SabotageJudge.Judge([S("s", E("host: a", "caps"))], res)[0].Verdict);
        Assert.Equal(SabotageVerdict.RedElsewhere, SabotageJudge.Judge([S("s", E("host: b"))], res)[0].Verdict);
        var green = HostSuite.ParseHost("[run] a\n[ok] a\nhost tests: all 1 passed\n", "", 0);
        Assert.Equal(SabotageVerdict.Green, SabotageJudge.Judge([S("s", E("host: a"))], green)[0].Verdict);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Dotnet_results_read_from_trx_with_messages_and_skips()
    {
        const string trx = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
              <UnitTestResult testName="A.one" outcome="Passed" />
              <UnitTestResult testName="A.two" outcome="Failed"><Output><ErrorInfo><Message>Assert.Equal() Failure
            more</Message></ErrorInfo></Output></UnitTestResult>
              <UnitTestResult testName="A.three" outcome="NotExecuted" />
            </Results></TestRun>
            """;
        var r = HostSuite.FromTrx(TrxReport.Parse(trx))!;
        Assert.Equal("fail", r.Outcome);
        Assert.Equal(["dotnet: A.one", "dotnet: A.two", "dotnet: A.three"], r.Results.Select(x => x.Name).ToArray());
        Assert.Equal("Assert.Equal() Failure", r.Results[1].Detail[0]);
        Assert.True(r.Results[2].Skipped);
        Assert.False(r.Results[2].Failed);
        Assert.Equal(SabotageVerdict.Caught, SabotageJudge.Judge([S("s", E("dotnet: A.two", "Equal"))], r)[0].Verdict);
        Assert.Null(HostSuite.FromTrx(null));   // no report: the build failed, never a verdict
        Assert.Equal("inconclusive", HostSuite.FromTrx(new TrxReport([]))!.Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_baseline_is_remembered_only_for_the_same_tree_list_arguments_and_tool()
    {
        string k = SabotageBaselines.Key("h", "t", SabotageJudgeKind.Boot, null, ["--key", "test"], "cxk|1|2");
        Assert.Equal(k, SabotageBaselines.Key("h", "t", SabotageJudgeKind.Boot, null, ["--key", "test"], "cxk|1|2"));
        Assert.NotEqual(k, SabotageBaselines.Key("h2", "t", SabotageJudgeKind.Boot, null, ["--key", "test"], "cxk|1|2"));
        Assert.NotEqual(k, SabotageBaselines.Key("h", "t2", SabotageJudgeKind.Boot, null, ["--key", "test"], "cxk|1|2"));
        Assert.NotEqual(k, SabotageBaselines.Key("h", "t", SabotageJudgeKind.Host, null, ["--key", "test"], "cxk|1|2"));
        Assert.NotEqual(k, SabotageBaselines.Key("h", "t", SabotageJudgeKind.Boot, "x: a\n", ["--key", "test"], "cxk|1|2"));
        Assert.NotEqual(k, SabotageBaselines.Key("h", "t", SabotageJudgeKind.Boot, null, ["--dev"], "cxk|1|2"));
        Assert.NotEqual(k, SabotageBaselines.Key("h", "t", SabotageJudgeKind.Boot, null, ["--key", "test"], "cxk|1|3"));
        // parts are length-prefixed: moving a boundary is a different key
        Assert.NotEqual(SabotageBaselines.Key("ab", "c", SabotageJudgeKind.Boot, null, [], ""),
                        SabotageBaselines.Key("a", "bc", SabotageJudgeKind.Boot, null, [], ""));

        string dir = Scratch();
        try
        {
            var cache = new SabotageBaselines(Path.Combine(dir, "b", "baselines.json"));
            Assert.Null(cache.Passed(k));
            var at = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
            cache.Record(k, at);
            Assert.Equal(at, new SabotageBaselines(Path.Combine(dir, "b", "baselines.json")).Passed(k));
            Assert.Null(cache.Passed("other"));
            File.WriteAllText(Path.Combine(dir, "b", "baselines.json"), "{not json");
            Assert.Null(cache.Passed(k));   // unreadable: every baseline runs again
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_trees_fingerprint_leaves_out_what_it_is_told_to()
    {
        if (!TestEnv.HasTool("git")) Assert.Skip("git is not on PATH");
        string repo = Scratch();
        try
        {
            void Git(params string[] a) => Assert.True(ToolProcess.Run("git", ["-C", repo, "-c", "user.name=t", "-c", "user.email=t@t", .. a]).Ok);
            Git("init", "-q");
            File.WriteAllText(Path.Combine(repo, "a.c"), "one\n");
            Directory.CreateDirectory(Path.Combine(repo, "tests", "sabotage"));
            File.WriteAllText(Path.Combine(repo, "tests", "sabotage", "s.sab"), "[a]\n");
            Git("add", ".");
            Git("commit", "-q", "-m", "c");
            var g = new TreeGuard(repo, Path.Combine(repo, ".git", "state"));
            string? all = g.Fingerprint(), outside = g.Fingerprint("tests/sabotage");
            Assert.NotNull(all);

            File.WriteAllText(Path.Combine(repo, "tests", "sabotage", "s.sab"), "[b]\n");
            File.WriteAllText(Path.Combine(repo, "tests", "sabotage", "new.sab"), "[c]\n");
            Assert.NotEqual(all, g.Fingerprint());
            Assert.Equal(outside, g.Fingerprint("tests/sabotage"));

            File.WriteAllText(Path.Combine(repo, "a.c"), "two\n");
            Assert.NotEqual(outside, g.Fingerprint("tests/sabotage"));
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(repo, true);
        }
    }
}
