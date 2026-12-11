// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Build.Emitters;
using CXEX.Tools;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// How <c>cxk verify-boot</c> reads a serial log. The lines are real ones from
/// boots on 2026-10-16. The rules came over from bootverify.py, which learned
/// them the hard way: a panic beats a summary, the self-tests' deliberate
/// refusals are not failures, and silence is never a pass.
/// </summary>
public class BootVerdictTests
{
    private const string SummaryLine = "[KTEST   ] - [OK  ] - self-tests: all 45 passed\n";

    /// <summary>A hardware report as kernel/platform/pc/hwreport.c prints it: CR LF around each line.</summary>
    private static string Serial(string text) =>
        string.Concat(text.TrimEnd('\n').Split('\n').Select(l => "\r\n" + l + "\r\n"));
    private static readonly string HwText = HwReport.Seal(["@hw\tboot\tbios\t00000000\t00000000000f5a10", "@hw\tpcisum\t6\t256"]);
    private static readonly string Hw = Serial(HwText);

    // since 1.5d a summary needs the per-test lines behind it (SelfTestReport),
    // and since 1.8a the hardware report before them (HwReport); after Hw,
    // since static fields are set in the order written
    private static readonly string Summary = Hw + Results(45, failAt: -1) + SummaryLine;

    /// <summary>The @ktest lines kernel/ktest.c writes for n tests, one failing at failAt.</summary>
    private static string Results(int n, int failAt, int endPassed = -1)
    {
        var s = new System.Text.StringBuilder("\r\n@ktest\tbegin\r\n");
        for (int i = 0; i < n; i++)
            s.Append($"\r\n@ktest\tresult\t{i}\t{(i == failAt ? "fail" : "pass")}\t{i % 7}\ttest number {i}\r\n");
        int passed = endPassed >= 0 ? endPassed : (failAt >= 0 ? n - 1 : n);
        s.Append($"\r\n@ktest\tend\t{passed}\t{n}\t0\r\n");
        return s.ToString();
    }
    private const string Refusal = "-> signature check failed - unsigned, or signed by a key this kernel does not trust\n";
    private const string Executive = "[EXEC    ] - [OK  ] - executive started, pid 1\n";
    private const string Banner = "CXK executive online (.xoex) - brokering\n";
    // the default session's witness (2.8c1): the console shell no longer prompts
    private const string Prompt = "terminal: the session's shell prompted\n";
    private const string Panic =
        "*** KERNEL PANIC ***\nInvariant violated: no esp0 stack for thread 0 (PROCESS_MODEL.md section 8)\n" +
        "Called from EIP: 0xC0100317\nSystem halted.";

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_summary_passes_and_carries_the_count()
    {
        var v = BootVerdict.Classify(Refusal + Summary, full: false);
        Assert.Equal(BootOutcome.Pass, v.Outcome);
        Assert.Equal(45, v.TestsPassed);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_panic_fails_even_after_a_summary()
    {
        var v = BootVerdict.Classify(Summary + Executive + Panic, full: true);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.Contains("no esp0 stack", v.Reason);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Failed_self_tests_fail()
    {
        var v = BootVerdict.Classify("[KTEST   ] - [FAIL] - esp0 follows the running thread\n" +
                                     "[KTEST   ] - [FAIL] - self-tests failed: 1 failure(s)\n", full: false);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_self_tests_deliberate_refusals_are_not_failures()
    {
        Assert.Equal(BootOutcome.Inconclusive, BootVerdict.Classify(Refusal, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_summary_without_its_per_test_lines_fails()
    {
        // 1.5d: the summary is checked against the @ktest lines, so a kernel
        // that stopped writing them, or wrote them wrong, cannot pass
        var bare = BootVerdict.Classify(SummaryLine, full: false);
        Assert.Equal(BootOutcome.Fail, bare.Outcome);
        Assert.Contains("missing", bare.Reason);

        string noEnd = Results(45, -1).Replace("\r\n@ktest\tend\t45\t45\t0\r\n", "");
        Assert.Contains("no end line", BootVerdict.Classify(noEnd + SummaryLine, full: false).Reason);

        var fewer = BootVerdict.Classify(Results(44, -1) + SummaryLine, full: false);
        Assert.Equal(BootOutcome.Fail, fewer.Outcome);
        Assert.Contains("44 of 44", fewer.Reason);

        // an end line that agrees, over results one of which failed
        var hidden = BootVerdict.Classify(Results(45, 3, endPassed: 45) + SummaryLine, full: false);
        Assert.Equal(BootOutcome.Fail, hidden.Outcome);
        Assert.Contains("test number 3", hidden.Reason);

        string skipped = Results(45, -1).Replace("\tresult\t7\t", "\tresult\t8\t");
        Assert.Contains("result 7 is numbered 8", BootVerdict.Classify(skipped + SummaryLine, full: false).Reason);

        // a retired x86-32 image never wrote them
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(SummaryLine, full: false, results: false).Outcome);
    }

    /// <summary>A narrowed boot's lines (kernel/ktest.h): result 1 skipped, then the end and summary given.</summary>
    private static string Narrowed(string end, string summary) =>
        Hw + "\r\n@ktest\tbegin\r\n" +
        "\r\n@ktest\tresult\t0\tpass\t1\tpaging maps\r\n" +
        "\r\n@ktest\tresult\t1\tskip\t0\tx: one\r\n" +
        "\r\n@ktest\tresult\t2\tpass\t0\tCR0.WP\r\n" +
        end + summary;

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_skipped_test_passes_only_a_boot_told_it_is_narrowed()
    {
        const string end = "\r\n@ktest\tend\t2\t3\t1\r\n";
        const string summary = "[KTEST   ] - [OK  ] - self-tests: all 2 passed, 1 skipped\n";
        // a gate: a ktest.only left behind must not pass quietly
        var gate = BootVerdict.Classify(Narrowed(end, summary), full: false);
        Assert.Equal(BootOutcome.Fail, gate.Outcome);
        Assert.Contains("narrowed boot", gate.Reason);
        var v = BootVerdict.Classify(Narrowed(end, summary), full: false, narrowed: true);
        Assert.Equal(BootOutcome.Pass, v.Outcome);
        Assert.Equal("self-tests: all 2 passed, 1 skipped", v.Reason);
        Assert.Equal(1, SelfTestReport.Parse(Narrowed(end, summary)).Skipped);

        // the counts must agree: a skip the summary hides, or one the end line does
        Assert.Equal(BootOutcome.Fail, BootVerdict.Classify(Narrowed(end, "[KTEST   ] - [OK  ] - self-tests: all 2 passed\n"),
                                                            full: false, narrowed: true).Outcome);
        Assert.Contains("end line", BootVerdict.Classify(Narrowed("\r\n@ktest\tend\t2\t3\t0\r\n", summary),
                                                         full: false, narrowed: true).Reason);
        // an end line without the skipped count is no end line
        Assert.Contains("no end line", BootVerdict.Classify(Narrowed("\r\n@ktest\tend\t2\t3\r\n", summary),
                                                            full: false, narrowed: true).Reason);

        // a failure beside a skip names the failure, and a gate still refuses the skip
        string failed = Narrowed(end, "").Replace("\tresult\t2\tpass\t", "\tresult\t2\tfail\t").Replace("\tend\t2\t3\t1", "\tend\t1\t3\t1")
                        + "[KTEST   ] - [FAIL] - self-tests failed: 1 failure(s)\n";
        var red = BootVerdict.Classify(failed, full: false, narrowed: true);
        Assert.Equal(BootOutcome.Fail, red.Outcome);
        Assert.EndsWith("CR0.WP", red.Reason);
        Assert.Equal(1, SelfTestReport.Parse(failed).Failed);

        // a failure not judged here (the stress boot) beside a skip: passed over
        // only when narrowed, and only with an end line that counts the skip
        var cr0 = new HashSet<string> { "CR0.WP" };
        var over = BootVerdict.Classify(failed, full: false, notJudged: cr0, narrowed: true);
        Assert.Equal(BootOutcome.Pass, over.Outcome);
        Assert.StartsWith("self-tests: 1 of 2 passed, the rest not judged here (CR0.WP), 1 skipped", over.Reason);
        var gated = BootVerdict.Classify(failed, full: false, notJudged: cr0);
        Assert.Equal(BootOutcome.Fail, gated.Outcome);
        Assert.Contains("1 skipped", gated.Reason);
        var uncounted = BootVerdict.Classify(failed.Replace("\tend\t1\t3\t1", "\tend\t1\t3\t0"), full: false, notJudged: cr0, narrowed: true);
        Assert.Equal(BootOutcome.Fail, uncounted.Outcome);
        Assert.DoesNotContain("not judged", uncounted.Reason);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_failed_self_test_is_named_with_what_it_logged()
    {
        const string log =
            "\r\n@ktest\tbegin\r\n" +
            "\r\n@ktest\tresult\t0\tpass\t1\tpaging maps\r\n" +
            "[KTEST   ] - [ERR ] - futex: ended 1\r\n" +
            "[KTEST   ] - [INFO] - not a problem\r\n" +
            "[KTEST   ] - [ERR ] - futex failed at step 1\r\n" +
            "[KTEST   ] - [FAIL] - futexes and std/sync, from disk\r\n" +
            // a line another thread was halfway through when the result came
            "[PROC    ] - [INFO] - half a li\r\n@ktest\tresult\t1\tfail\t5040\tfutexes and std/sync, from disk\r\nne\r\n" +
            "\r\n@ktest\tresult\t2\tpass\t0\tCR0.WP\r\n" +
            "\r\n@ktest\tend\t2\t3\t0\r\n" +
            "[KTEST   ] - [FAIL] - self-tests failed: 1 failure(s)\r\n";
        var v = BootVerdict.Classify(log, full: false);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.EndsWith("futexes and std/sync, from disk", v.Reason);

        var r = SelfTestReport.Parse(log);
        Assert.Equal(3, r.Results.Count);
        Assert.Equal(1, r.Failed);
        var f = r.Results[1];
        Assert.False(f.Passed);
        Assert.Equal(5040, f.Ms);
        Assert.Equal(["futex: ended 1", "futex failed at step 1"], f.Detail);
        Assert.Empty(r.Results[0].Detail);
        Assert.Equal((2, 3), (r.EndPassed, r.EndTotal));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_stress_boot_names_the_tests_it_does_not_judge_and_judges_the_rest()
    {
        static string Log(string end) =>
            "\r\n@ktest\tbegin\r\n" +
            "\r\n@ktest\tresult\t0\tpass\t1\tpaging maps\r\n" +
            "[KTEST   ] - [FAIL] - slack: a timer fires at a later one's interrupt\r\n" +
            "\r\n@ktest\tresult\t1\tfail\t11\tslack: a timer fires at a later one's interrupt\r\n" +
            "\r\n@ktest\tresult\t2\tpass\t0\tCR0.WP\r\n" +
            end +
            "[KTEST   ] - [FAIL] - self-tests failed: 1 failure(s)\r\n";
        string log = Log("\r\n@ktest\tend\t2\t3\t0\r\n");

        // judged everywhere but a stress boot
        Assert.Equal(BootOutcome.Fail, BootVerdict.Classify(log, full: false).Outcome);
        // under --stress, named and passed over; the boot's other checks still apply
        var v = BootVerdict.Classify(log, full: false, notJudged: BootVerifier.StressNotJudged);
        Assert.StartsWith("self-tests: 2 of 3 passed, the rest not judged here (slack: a timer fires at a later one's interrupt)", v.Reason);
        Assert.Contains("hardware report is missing", v.Reason);
        // a set that does not name it still fails it
        var other = BootVerdict.Classify(log, full: false, notJudged: new HashSet<string> { "CR0.WP" });
        Assert.Equal(BootOutcome.Fail, other.Outcome);
        Assert.EndsWith("slack: a timer fires at a later one's interrupt", other.Reason);
        // an end line that disagrees with the results is no pass of any kind
        var torn = BootVerdict.Classify(Log("\r\n@ktest\tend\t1\t3\t0\r\n"), full: false, notJudged: BootVerifier.StressNotJudged);
        Assert.Equal(BootOutcome.Fail, torn.Outcome);
        Assert.DoesNotContain("not judged", torn.Reason);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_json_report_carries_every_result()
    {
        var log = Results(3, failAt: 1) + "[KTEST   ] - [FAIL] - self-tests failed: 1 failure(s)\n";
        var v = BootVerdict.Classify(log, full: false);
        using var doc = System.Text.Json.JsonDocument.Parse(
            SelfTestReport.Json(v, SelfTestReport.Parse(log), "a.img", "a.log", full: false, cpu: null));
        var root = doc.RootElement;
        Assert.Equal("fail", root.GetProperty("outcome").GetString());
        Assert.Equal(1, root.GetProperty("exitCode").GetInt32());
        var t = root.GetProperty("selfTests");
        Assert.Equal(3, t.GetProperty("total").GetInt32());
        Assert.Equal(1, t.GetProperty("failed").GetInt32());
        var results = t.GetProperty("results");
        Assert.Equal(3, results.GetArrayLength());
        Assert.False(results[1].GetProperty("passed").GetBoolean());
        Assert.Equal("test number 1", results[1].GetProperty("name").GetString());
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Silence_is_inconclusive_never_a_pass()
    {
        Assert.Equal(BootOutcome.Inconclusive, BootVerdict.Classify("", full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_full_boot_also_needs_the_executive()
    {
        Assert.Equal(BootOutcome.Inconclusive, BootVerdict.Classify(Summary, full: true).Outcome);
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + Banner + Prompt, full: true).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_full_boot_needs_ring_3_output_not_just_a_loaded_executive()
    {
        // "Started" is logged once the image is loaded. A broken x86-64
        // syscall wrapper (2026-10-28) lost the banner and still passed.
        var loaded = BootVerdict.Classify(Summary + Executive, full: true);
        Assert.Equal(BootOutcome.Inconclusive, loaded.Outcome);
        Assert.Contains("banner", loaded.Reason);

        var noShell = BootVerdict.Classify(Summary + Executive + Banner, full: true);
        Assert.Equal(BootOutcome.Inconclusive, noShell.Outcome);
        Assert.Contains("the session's shell has not prompted", noShell.Reason);

        // the prompt alone is not the executive's banner
        Assert.Equal(BootOutcome.Inconclusive, BootVerdict.Classify(Summary + Executive + Prompt, full: true).Outcome);
        // and none of it is needed when the boot is not a full one
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_session_is_witnessed_only_after_the_executive_and_its_end_fails()
    {
        // 2.8c1: the console shell starts displayd and a terminal, whose
        // shell prompts into a pipe; the session's terminal says it on serial.
        // The x tests start terminals before the executive: theirs is not it.
        var early = BootVerdict.Classify(Hw + Results(45, failAt: -1) + Prompt + SummaryLine + Executive + Banner, full: true);
        Assert.Equal(BootOutcome.Inconclusive, early.Outcome);
        Assert.Contains("the session's shell has not prompted", early.Reason);
        // the console shell's own prompt is not the session's
        Assert.Equal(BootOutcome.Inconclusive, BootVerdict.Classify(Summary + Executive + Banner + "cxk> ", full: true).Outcome);

        const string ended = "session: ended; the console shell takes over\r\n";
        var v = BootVerdict.Classify(Summary + Executive + Banner + ended + "cxk> ", full: true);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.Contains("the session ended", v.Reason);
        // ended after it was up is still ended
        Assert.Equal(BootOutcome.Fail, BootVerdict.Classify(Summary + Executive + Banner + Prompt + ended, full: true).Outcome);

        const string noShell = "terminal: the session has no shell\n";
        var n = BootVerdict.Classify(Summary + Executive + Banner + noShell, full: true);
        Assert.Equal(BootOutcome.Fail, n.Outcome);
        Assert.Contains("has no shell", n.Reason);

        // none of it looked at when the boot is not a full one
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + ended + noShell, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_thread_refused_after_the_executive_started_fails_a_full_boot()
    {
        // 2.8c1: max_threads 8 refused the session's terminal while the
        // services ran; spawn said only "no memory".
        const string refused = "[THREAD  ] - [ERR ] - refused: max_threads (kernel.xkco) is 8, all in use\n";
        var v = BootVerdict.Classify(Summary + Executive + Banner + refused + Prompt, full: true);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.Contains("a thread was refused: max_threads is 8", v.Reason);

        // the self-tests' own, before the executive, are theirs
        string tests = Hw + Results(45, failAt: -1) + refused.Replace("[ERR ]", "[EXP ]") + SummaryLine;
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(tests + Executive + Banner + Prompt, full: true).Outcome);
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + refused, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_grant_refused_after_the_executive_started_fails_a_full_boot()
    {
        // 1.7a: a shell built against an old baseline printed its prompt,
        // was refused the keyboard and prompted again, for good.
        const string denied = "[GRANT   ] - [WARN] - input DENIED for pid 2 (no GRANT_INPUT)\n";
        var refused = BootVerdict.Classify(Summary + Executive + Banner + Prompt + denied + Prompt, full: true);
        Assert.Equal(BootOutcome.Fail, refused.Outcome);
        Assert.Contains("input was refused to pid 2", refused.Reason);

        // the self-tests' own refusals, before the executive, are theirs
        string tests = Hw + Results(45, failAt: -1) + denied + SummaryLine;
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(tests + Executive + Banner + Prompt, full: true).Outcome);
        // and a boot that is not a full one does not look
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + denied, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_executive_that_says_a_step_failed_fails_a_full_boot()
    {
        // 2.8a'4b: the endpoint handle kept in rcx across a syscall, the
        // receive failed, and the executive exited; the shell's prompt came
        // anyway and the boot passed.
        const string failed = "executive: ipc_recv failed\r\n";
        var v = BootVerdict.Classify(Summary + Executive + Banner + failed + Prompt, full: true);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.Contains("the executive failed: ipc_recv failed", v.Reason);
        Assert.DoesNotContain("\r", v.Reason);
        // a note that is not a failure, and a line not at a line's start, pass
        const string note = "executive: no service supervisor (/System/Programs/supervisor.xsex)\n";
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + Banner + note + Prompt, full: true).Outcome);
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + Banner + "an executive: x failed\n" + Prompt, full: true).Outcome);
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + Executive + failed, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_executive_refused_at_load_fails_a_full_boot()
    {
        // The lines from a boot whose executive carried a wrong ABI hash
        // (2026-10-26). kmain's "launched" is only a pid; it once said
        // "started", and this boot passed.
        const string log = "[EXEC    ] - [INFO] - executive launched, pid 1\n" +
                           "[PROC    ] - [ERR ] - image was built against a different ABI definition (hash mismatch); rebuild it\n" +
                           "[EXEC    ] - [ERR ] - executive refused at load\n";
        var v = BootVerdict.Classify(Summary + log, full: true);
        Assert.Equal(BootOutcome.Fail, v.Outcome);
        Assert.Contains("refused at load", v.Reason);
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(Summary + log, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void An_image_with_its_self_tests_off_fails_at_once()
    {
        // kmain's line when kernel.xkco says self_tests = false: the boot is
        // refused by name, not left waiting for a summary that never comes.
        const string log = "[KTEST   ] - [INFO] - self-tests off: self_tests = false in kernel.xkco\n" +
                           "[EXEC    ] - [INFO] - executive launched, pid 1\n";
        foreach (bool full in new[] { false, true })
        {
            var v = BootVerdict.Classify(log, full);
            Assert.Equal(BootOutcome.Fail, v.Outcome);
            Assert.Contains("self-tests are off", v.Reason);
        }
        // even with a summary from somewhere else in the log
        Assert.Equal(BootOutcome.Fail, BootVerdict.Classify(Summary + log, full: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Verification_boots_never_write_to_the_image()
    {
        // Booting a release image without -snapshot once broke its SHA256SUMS.
        var args = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log"));
        Assert.Contains("-snapshot", args);
        Assert.Contains("pc", args);   // q35 makes the ATA self-test vacuous
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_cpu_model_reaches_qemu_only_when_asked_for()
    {
        // QEMU's default model unless one is named; a named one as -cpu, so
        // the minimal and the full model boots really differ.
        var plain = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log"));
        Assert.DoesNotContain("-cpu", plain);
        var args = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", "pentium"));
        int i = args.IndexOf("-cpu");
        Assert.True(i >= 0 && i + 1 < args.Count);
        Assert.Equal("pentium", args[i + 1]);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Verification_boots_keep_guest_time_off_the_host_clock()
    {
        // Headless QEMU's host timers are coarsened by Windows 11, which made
        // the cycle-counter self-test fail on a good tree (QemuConfig.ICountNoSleep).
        var args = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log"));
        int i = args.IndexOf("-icount");
        Assert.True(i >= 0 && i + 1 < args.Count);
        Assert.Equal("shift=6,sleep=off", args[i + 1]);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Verification_boots_start_APs_by_a_gapped_topology()
    {
        // 1.9d: APIC IDs 0, 1, 2, 4 and two disabled entries, so a kernel that
        // starts CPUs by count or index rather than the MADT's IDs fails.
        var args = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log"));
        int i = args.IndexOf("-smp");
        Assert.True(i >= 0 && i + 1 < args.Count);
        Assert.Equal("4,maxcpus=6,sockets=2,cores=3,threads=1", args[i + 1]);

        var one = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", smp: "1"));
        Assert.Equal("1", one[one.IndexOf("-smp") + 1]);

        var narrow = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", arch: QemuArch.X86_32));
        Assert.DoesNotContain("-smp", narrow);
    }

    [Theory]
    [Trait(Categories.Key, Categories.Unit)]
    [InlineData(UsbHost.Xhci, "qemu-xhci")]
    [InlineData(UsbHost.Ehci, "usb-ehci")]
    [InlineData(UsbHost.Ohci, "pci-ohci")]
    public void A_usb_boot_puts_the_image_on_a_stick_and_nothing_on_ide(UsbHost host, string device)
    {
        // As the rig boots: the stick is the only disk, so a crash log or a
        // self-test that passes has passed on USB, not on an IDE disk beside it.
        var args = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", usb: host));
        Assert.Contains("usb-storage,bus=usbhc.0,drive=cxkdisk,bootindex=0", args);
        // The stick's controller is not the first of its kind: a kernel that
        // drives only the first controller must fail this boot, as on the rig.
        int empty = args.IndexOf($"{device},id=usbhc_empty");
        int stick = args.IndexOf($"{device},id=usbhc");
        Assert.True(empty >= 0 && stick > empty);
        Assert.DoesNotContain(args, a => a.Contains("if=ide"));
        Assert.Contains("-snapshot", args);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_foreign_disk_comes_first_and_keeps_what_the_guest_writes()
    {
        // The kernel must meet it before its own disk, as a machine's drive,
        // and -snapshot must not hide a write to it.
        var args = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", foreignDisk: "f.img"));
        int foreign = args.IndexOf("format=raw,file=f.img,if=ide,index=0,snapshot=off");
        int boot = args.IndexOf("ide-hd,drive=cxkdisk,bus=ide.0,unit=1,bootindex=0");
        Assert.True(foreign >= 0 && boot > foreign);
        Assert.Contains("-snapshot", args);

        var usb = QemuTool.BuildArguments(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", usb: UsbHost.Xhci, foreignDisk: "f.img"));
        Assert.Contains("format=raw,file=f.img,if=ide,index=0,snapshot=off", usb);
        Assert.Contains("usb-storage,bus=usbhc.0,drive=cxkdisk,bootindex=0", usb);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_foreign_disk_is_the_image_under_another_id_and_any_change_is_seen()
    {
        // a stand-in image: an XBPT header at LBA 1 carrying a stamped disk_id
        var image = new byte[64 * 1024];
        "XBPT"u8.CopyTo(image.AsSpan(512));
        image[1000] = 0x5A;
        XBPTImageWriter.StampDiskId(image, 512);
        ulong id = XBPTImageWriter.DiskId(image, 512);
        Assert.Equal(512 + XBPTImageWriter.DiskIdOffset, ForeignDisk.DiskIdAt);

        string path = Path.Combine(Path.GetTempPath(), $"cxk-foreign-{Guid.NewGuid():N}.img");
        try
        {
            byte[] hash = ForeignDisk.Create(path, image);
            byte[] disk = File.ReadAllBytes(path);
            Assert.Equal(image.Length + ForeignDisk.PadBytes, disk.Length);
            // the same CXOS, but not the same disk
            Assert.Equal(image[1000], disk[1000]);
            Assert.True(disk.AsSpan(0, 512 + 20).SequenceEqual(image.AsSpan(0, 512 + 20)));
            ulong other = XBPTImageWriter.DiskId(disk, 512);
            Assert.NotEqual(0UL, other);
            Assert.NotEqual(id, other);
            Assert.Contains(disk.Skip(image.Length).Take(4096), b => b != 0);   // zeros would hide a write of zeros

            // read back while still held open for writing, as QEMU may hold it
            using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                Assert.True(ForeignDisk.Unchanged(path, hash));
                f.Position = disk.Length - 1;
                f.WriteByte((byte)~disk[^1]);
                f.Flush();
                Assert.False(ForeignDisk.Unchanged(path, hash));
            }
        }
        finally { File.Delete(path); }
        Assert.Null(ForeignDisk.Unchanged(path, [0]));   // gone: no verdict, not a pass

        // Seen by its size, the one the kernel logs for each disk it refuses
        long size = image.Length + ForeignDisk.PadBytes;
        Assert.True(ForeignDisk.Seen($"[STORAGE ] - [INFO] - left read-only, sectors: {size / 512}\n", size));
        Assert.False(ForeignDisk.Seen($"[STORAGE ] - [INFO] - left read-only, sectors: {size / 512}0\n", size));
        Assert.False(ForeignDisk.Seen("[STORAGE ] - [OK  ] - online, disks: 2\n", size));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_disk_id_is_a_hash_of_the_image_and_never_zero()
    {
        var a = new byte[8192];
        a[4000] = 1;
        var b = (byte[])a.Clone();
        XBPTImageWriter.StampDiskId(a, 512);
        XBPTImageWriter.StampDiskId(b, 512);
        Assert.Equal(XBPTImageWriter.DiskId(a, 512), XBPTImageWriter.DiskId(b, 512));   // reproducible
        Assert.NotEqual(0UL, XBPTImageWriter.DiskId(a, 512));

        XBPTImageWriter.StampDiskId(a, 512);   // stamping again hashes with the field cleared
        Assert.Equal(XBPTImageWriter.DiskId(b, 512), XBPTImageWriter.DiskId(a, 512));

        b[4000] = 2;
        XBPTImageWriter.StampDiskId(b, 512);
        Assert.NotEqual(XBPTImageWriter.DiskId(a, 512), XBPTImageWriter.DiskId(b, 512));   // another image, another id
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Only_the_three_host_controllers_parse()
    {
        Assert.Equal(UsbHost.Xhci, QemuTool.ParseUsbHost("XHCI"));
        Assert.Equal(UsbHost.Ehci, QemuTool.ParseUsbHost("ehci"));
        Assert.Equal(UsbHost.Ohci, QemuTool.ParseUsbHost("ohci"));
        Assert.Null(QemuTool.ParseUsbHost("uhci"));
        Assert.Null(QemuTool.ParseUsbHost(""));
        Assert.Null(QemuTool.ParseUsbHost(null));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_default_boot_is_the_64_bit_qemu_and_x86_32_names_the_32_bit_one()
    {
        // The system is x86-64 (roadmap step 6d3b): a verification boot needs
        // no --arch. x86_32 still boots an image from the retired 32-bit line.
        string plain = QemuTool.CommandLine(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log"));
        Assert.StartsWith("qemu-system-x86_64 ", plain);
        // RAM past 4 GB, so the page allocator's high zone exists
        Assert.Contains($"-m {BootVerifier.X86_64MemoryMb}M ", plain);
        Assert.True(BootVerifier.X86_64MemoryMb > 4096);
        // the driver-host self-tests' device (2.2), DMA reaching all of 4 GB
        Assert.Contains("-device edu,dma_mask=0xffffffff ", plain);
        // the virtio-gpu driver's tests' device (2.7b), beside the standard VGA
        Assert.Contains("-device virtio-gpu-pci,id=vgpu0 ", plain);

        string narrow = QemuTool.CommandLine(BootVerifier.ConfigFor("cxk_x86_64.img", "serial.log", arch: QemuArch.X86_32));
        Assert.StartsWith("qemu-system-i386 ", narrow);
        // the same verification boot otherwise, on one CPU and without the
        // edu device (the 32-bit line has no driver host): snapshot, headless, icount
        Assert.DoesNotContain("edu", narrow);
        Assert.DoesNotContain("virtio-gpu", narrow);
        Assert.Equal(plain.Replace($"-m {BootVerifier.X86_64MemoryMb}M ", "-m 256M ")
                          .Replace("-device edu,dma_mask=0xffffffff ", "")
                          .Replace("-device virtio-gpu-pci,id=vgpu0 ", "")
                          .Replace($"-smp {BootVerifier.X86_64Smp} ", "")["qemu-system-x86_64".Length..],
                     narrow["qemu-system-i386".Length..]);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Only_the_two_architectures_parse()
    {
        Assert.Equal(QemuArch.X86_32, QemuTool.ParseArch("x86_32"));
        Assert.Equal(QemuArch.X86_64, QemuTool.ParseArch("X86_64"));
        Assert.Null(QemuTool.ParseArch("amd64"));
        Assert.Null(QemuTool.ParseArch("i386"));
        Assert.Null(QemuTool.ParseArch(""));
        Assert.Null(QemuTool.ParseArch(null));
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_summary_without_a_whole_hardware_report_fails()
    {
        string rest = Results(45, failAt: -1) + SummaryLine;
        var missing = BootVerdict.Classify(rest, full: false);
        Assert.Equal(BootOutcome.Fail, missing.Outcome);
        Assert.Contains("hardware report is missing", missing.Reason);

        var torn = BootVerdict.Classify(Hw.Replace("pcisum\t6", "pcisum\t7") + rest, full: false);
        Assert.Equal(BootOutcome.Fail, torn.Outcome);
        Assert.Contains("hardware report is damaged: its CRC", torn.Reason);

        var noEnd = BootVerdict.Classify(Hw[..Hw.IndexOf("@hw\tend", StringComparison.Ordinal)] + rest, full: false);
        Assert.Equal(BootOutcome.Fail, noEnd.Outcome);
        Assert.Contains("does not end with an end line", noEnd.Reason);

        // a report that came out with another line half written before each of its own
        string interleaved = Hw.Replace("\r\n@hw", "\r\n[NET     ] - [OK  ] - onl@hw");
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(interleaved + rest, full: false).Outcome);
        // an x86-32 log (results off) is not asked for one
        Assert.Equal(BootOutcome.Pass, BootVerdict.Classify(SummaryLine, full: false, results: false).Outcome);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void The_hardware_report_is_checked_as_the_kernel_checks_it()
    {
        Assert.Null(HwReport.Check(HwText));
        var r = HwReport.Parse(HwText);
        Assert.Equal(["bios", "00000000", "00000000000f5a10"], r.Section("boot").Single().Fields);
        Assert.False(r.Truncated);

        // the kernel's refusals (kernel/test/host/test_hwfmt.c), one each
        Assert.Contains("does not start", HwReport.Check(HwText.Replace("begin\t1", "begin\t2")));
        Assert.Contains("no newline", HwReport.Check(HwText[..^1]));
        Assert.Contains("not an @hw line", HwReport.Check(HwText.Replace("@hw\tboot", "@hw\tbo\rot")));
        Assert.Contains("not an @hw line", HwReport.Check(HwText + "junk\n"));
        Assert.Contains("end line", HwReport.Check(HwText + "@hw\tx\n"));
        string recount = HwReport.Seal(["@hw\tboot\tbios\t00000000\t00000000000f5a10"]).Replace("\tend\t2\t", "\tend\t3\t");
        Assert.Contains("counts 3 lines, but 2", HwReport.Check(recount));
        Assert.Throws<FormatException>(() => HwReport.Parse(HwText.Replace("bios", "uefi")));

        // the CRC is xcrl_crc32's, the check value of CRC-32/ISO-HDLC
        Assert.Equal(0xCBF43926u, HwReport.Crc32("123456789"u8));

        // on serial: the last begin wins (a report printed twice), the end ends it
        Assert.Equal(HwText, HwReport.TextFromSerial(Serial(HwText.Replace("bios", "uefi")) + "noise\n" + Hw + "\r\n@hw\tstray\r\n"));
        Assert.Null(HwReport.TextFromSerial("no report here\n"));
    }
}
