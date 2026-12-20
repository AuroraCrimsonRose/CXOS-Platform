// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Disk;
using CXEX.Tools;
using Spectre.Console;
using Spectre.Console.Cli;
using System.ComponentModel;
using System.Threading;

namespace CXEX.CLI.Commands;

/// <summary>
/// Boots an image headless and reports the verdict from the serial console:
/// PASS, FAIL or INCONCLUSIVE, as exit codes 0, 1 and 2. The gate a kernel
/// change has to pass, and the step that lets the CI image prove Linux can
/// build CXOS *and* boot it. Replaces serialboot.ps1 and bootverify.py, which
/// lived outside the repository (HARDENING_PLAN D2).
/// </summary>
public class VerifyBootCommand : Command<VerifyBootCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<IMAGE_PATH>")]
        [Description("The disk image to boot. Booted with -snapshot: the image is never modified")]
        public string ImagePath { get; set; } = string.Empty;

        [CommandOption("--full")]
        [Description("Also wait for the executive's banner and the shell's prompt, not just the kernel self-tests")]
        public bool Full { get; set; }

        [CommandOption("-t|--timeout")]
        [Description("Seconds to wait for a verdict before calling it inconclusive")]
        [DefaultValue(120)]
        public int TimeoutSeconds { get; set; } = 120;

        [CommandOption("--cpu")]
        [Description("QEMU CPU model, e.g. pentium (minimal) or max (every feature). Default: QEMU's own")]
        public string? Cpu { get; set; }

        [CommandOption("--smp")]
        [Description("QEMU -smp value. Default: 4 CPUs at APIC IDs 0, 1, 2 and 4, with two more the MADT lists disabled (BootVerifier.X86_64Smp); 1 boots one")]
        public string? Smp { get; set; }

        [CommandOption("--stress")]
        [Description("The SMP stress boot (1.9f): 8 CPUs under QEMU's multi-threaded TCG, without -icount, so they run at once. Timing is the host's; --smp still overrides the count")]
        public bool Stress { get; set; }

        [CommandOption("--log")]
        [Description("Where to write the serial log. Default: beside the image, <image>.serial.log")]
        public string? LogPath { get; set; }

        [CommandOption("--usb")]
        [Description("Boot the image as a USB stick on this host controller: xhci, ehci or ohci. Default: IDE")]
        public string? Usb { get; set; }

        [CommandOption("--foreign-disk")]
        [Description("Put a copy of the image under another disk id ahead of it, as a machine's own drive with CXOS on it already, and fail if the boot changes a byte of it")]
        public bool ForeignDisk { get; set; }

        [CommandOption("--arch")]
        [Description("The kernel the image carries: x86_64 (default), or x86_32 for an image from the retired 32-bit line, which boots it on qemu-system-i386")]
        public string? Arch { get; set; }

        [CommandOption("--narrowed")]
        [Description("Accept skipped self-tests (the image's /System/Config/ktest.only names some, kernel/ktest.h). Without it a skip fails the boot: a gate runs every test")]
        public bool Narrowed { get; set; }

        [CommandOption("--parts")]
        [Description("Split the x run over this many boots of copies of the image, booted at once and judged as one (limits3a): each runs every kernel self-test and its share of the x tests, dealt by their deadlines. Default: 2 on x86-64, 1 with --usb, --foreign-disk, --stress or --arch x86_32, which take only 1")]
        public int? Parts { get; set; }

        [CommandOption("--json")]
        [Description("Print the verdict and every self-test's result (the kernel's @ktest lines) as one JSON object, and nothing else. Exit codes are unchanged")]
        public bool Json { get; set; }
    }

    // With --json, stdout is the JSON object alone: errors go to stderr, and
    // the progress lines nowhere.
    private static void Error(Settings settings, string message)
    {
        if (settings.Json) Console.Error.WriteLine("error: " + Markup.Remove(message));
        else AnsiConsole.MarkupLine("[red]error:[/] " + message);
    }

    private static void Say(Settings settings, string markup)
    {
        if (!settings.Json) AnsiConsole.MarkupLine(markup);
    }

    protected override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (!File.Exists(settings.ImagePath))
        {
            Error(settings, $"disk image not found: '{Markup.Escape(settings.ImagePath)}'");
            return 1;
        }

        if (settings.Cpu is { Length: > 0 } c && (c[0] == '-' || !c.All(ch => char.IsAsciiLetterOrDigit(ch) || "_-.,+=".Contains(ch))))
        {
            Error(settings, $"not a CPU model: '{Markup.Escape(c)}'");
            return 1;
        }

        UsbHost? usb = null;
        if (settings.Usb is not null && (usb = QemuTool.ParseUsbHost(settings.Usb)) is null)
        {
            Error(settings, $"--usb takes xhci, ehci or ohci, not '{Markup.Escape(settings.Usb)}'");
            return 1;
        }

        QemuArch arch = QemuArch.X86_64;
        if (settings.Arch is not null)
        {
            if (QemuTool.ParseArch(settings.Arch) is not QemuArch a)
            {
                Error(settings, $"--arch takes x86_32 or x86_64, not '{Markup.Escape(settings.Arch)}'");
                return 1;
            }
            arch = a;
        }

        string log = settings.LogPath is { Length: > 0 } l ? l : settings.ImagePath + ".serial.log";

        // limits3a: the x run over n boots at once. Only plain x86-64 boots:
        // the USB, foreign-disk and stress boots judge other things, once.
        bool single = usb is not null || settings.ForeignDisk || settings.Stress || arch != QemuArch.X86_64;
        int parts = settings.Parts ?? (single ? 1 : XParts.DefaultParts);
        if (parts < 1 || parts > XParts.MaxParts)
        {
            Error(settings, $"--parts takes 1 to {XParts.MaxParts}, not {parts}");
            return 1;
        }
        if (parts > 1 && single)
        {
            Error(settings, "--parts above 1 needs a plain x86-64 boot: not with --usb, --foreign-disk, --stress or --arch x86_32");
            return 1;
        }
        if (parts > 1) return RunParts(settings, log, parts);

        string? foreign = settings.ForeignDisk ? settings.ImagePath + ".foreign.img" : null;
        byte[]? foreignHash = foreign is null ? null : CXEX.Tools.ForeignDisk.Create(foreign, File.ReadAllBytes(settings.ImagePath));
        long foreignSize = foreign is null ? 0 : new FileInfo(foreign).Length;
        Say(settings, $"[grey]booting[/] {Markup.Escape(settings.ImagePath)} [grey](snapshot, serial -> {Markup.Escape(log)})[/]");
        Say(settings, $"[grey]{Markup.Escape(QemuTool.CommandLine(BootVerifier.ConfigFor(settings.ImagePath, log, settings.Cpu, usb: usb, foreignDisk: foreign, arch: arch, smp: settings.Smp, stress: settings.Stress)))}[/]");

        BootVerdict v;
        try
        {
            v = BootVerifier.Run(settings.ImagePath, log, TimeSpan.FromSeconds(settings.TimeoutSeconds), settings.Full,
                                 line => Say(settings, $"[grey]{Markup.Escape(line)}[/]"), settings.Cpu, usb, foreign, arch, settings.Smp, settings.Stress, settings.Narrowed);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Error(settings, $"could not start {QemuTool.ExecutableFor(arch)}: {Markup.Escape(ex.Message)}");
            if (foreign is not null) DeleteQuietly(foreign);   // nothing ran, so nothing to keep
            return 1;
        }

        // Decided after the boot whatever its verdict: a write to a disk that
        // is not CXOS's fails the boot even if every self-test passed.
        if (foreign is not null && foreignHash is not null)
        {
            bool? unchanged = CXEX.Tools.ForeignDisk.Unchanged(foreign, foreignHash);
            if (unchanged is null)
                v = v with { Outcome = BootOutcome.Inconclusive, Reason = $"the foreign disk could not be read back (kept at {foreign})" };
            else if (unchanged is false)
                v = v with { Outcome = BootOutcome.Fail, Reason = $"the boot wrote to the foreign disk (kept at {foreign})" };
            else
            {
                DeleteQuietly(foreign);
                bool seen = CXEX.Tools.ForeignDisk.Seen(File.Exists(log) ? File.ReadAllText(log) : "", foreignSize);
                if (!seen && v.Outcome == BootOutcome.Pass)
                    v = v with { Outcome = BootOutcome.Inconclusive, Reason = "the kernel never named the foreign disk as left read-only: it was never seen" };
                else if (v.Outcome == BootOutcome.Pass)
                    v = v with { Reason = v.Reason + "; the foreign disk was seen, refused and is unchanged" };
            }
        }

        if (settings.Json)
        {
            string text = File.Exists(log) ? ReadShared(log) : "";
            var tests = SelfTestReport.Parse(text);
            Console.Out.WriteLine(SelfTestReport.Json(v, tests, settings.ImagePath, log, settings.Full, settings.Cpu, Headroom.FromSerial(text)));
            return (int)v.Outcome;
        }
        return Report(v, log);
    }

    /// <summary>
    /// The x run in <paramref name="n"/> parts (limits3a): n copies of the
    /// image beside the log, each with its part asked for in its crash area
    /// (<see cref="CrashLog.ArmXPart"/>), booted at once, each judged as a
    /// narrowed boot, then all of them as one (<see cref="XParts.Merge"/>).
    /// Each part's log is kept (<c>serial.part1.log</c>, ...), and the log
    /// path gets them joined, for what reads one log. The copies are deleted:
    /// each is the image and one sector.
    /// </summary>
    private static int RunParts(Settings settings, string log, int n)
    {
        string stem = log.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ? log[..^4] : log;
        var images = Enumerable.Range(1, n).Select(k => $"{stem}.part{k}.img").ToArray();
        var logs = Enumerable.Range(1, n).Select(k => $"{stem}.part{k}.log").ToArray();
        try
        {
            for (int k = 1; k <= n; k++)
            {
                File.Copy(settings.ImagePath, images[k - 1], overwrite: true);
                using var fs = new FileStream(images[k - 1], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                CrashLog.ArmXPart(fs, k, n);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error(settings, $"could not make the parts' copies of the image: {Markup.Escape(e.Message)}");
            foreach (string i in images) DeleteQuietly(i);
            return 1;
        }

        Say(settings, $"[grey]booting[/] {Markup.Escape(settings.ImagePath)} [grey]in {n} parts at once (snapshot, serial -> {Markup.Escape(stem)}.part<k>.log)[/]");
        Say(settings, $"[grey]{Markup.Escape(QemuTool.CommandLine(BootVerifier.ConfigFor(images[0], logs[0], settings.Cpu, smp: settings.Smp)))}[/]");
        var verdicts = new BootVerdict[n];
        var gate = new object();
        try
        {
            Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = n }, k =>
            {
                verdicts[k] = BootVerifier.Run(images[k], logs[k], TimeSpan.FromSeconds(settings.TimeoutSeconds),
                    text => BootVerdict.Classify(text, settings.Full, results: true, narrowed: true),
                    line => { lock (gate) Say(settings, $"[grey]part {k + 1}: {Markup.Escape(line)}[/]"); },
                    settings.Cpu, snapshot: true, smp: settings.Smp);
            });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is System.ComponentModel.Win32Exception))
        {
            Error(settings, $"could not start {QemuTool.ExecutableFor(QemuArch.X86_64)}: {Markup.Escape(ex.InnerExceptions[0].Message)}");
            return 1;
        }
        finally
        {
            foreach (string i in images) DeleteQuietly(i);
        }

        var texts = logs.Select(p => File.Exists(p) ? ReadShared(p) : "").ToArray();
        var (v, tests) = XParts.Merge(Enumerable.Range(0, n).Select(k => new XParts.Part(k + 1, verdicts[k], texts[k])).ToList(),
                                      settings.Narrowed, settings.Full);
        string joined = XParts.JoinLogs(Enumerable.Range(0, n).Select(k => (k + 1, logs[k], texts[k])).ToList(), n);
        File.WriteAllText(log, joined);

        if (settings.Json)
        {
            Console.Out.WriteLine(SelfTestReport.Json(v, tests, settings.ImagePath, log, settings.Full, settings.Cpu, Headroom.FromSerial(joined)));
            return (int)v.Outcome;
        }
        return Report(v, log);
    }

    private static int Report(BootVerdict v, string log)
    {
        switch (v.Outcome)
        {
            case BootOutcome.Pass:
                AnsiConsole.MarkupLine($"[green]VERDICT: PASS[/] - {Markup.Escape(v.Reason)}");
                return 0;
            case BootOutcome.Fail:
                AnsiConsole.MarkupLine($"[red]VERDICT: FAIL[/] - {Markup.Escape(v.Reason)}");
                AnsiConsole.MarkupLine($"[grey]  full log: {Markup.Escape(log)}[/]");
                return 1;
            default:
                AnsiConsole.MarkupLine($"[yellow]VERDICT: INCONCLUSIVE[/] - {Markup.Escape(v.Reason)}");
                AnsiConsole.MarkupLine($"[grey]  full log: {Markup.Escape(log)}[/]");
                return 2;
        }
    }

    // The QEMU that wrote the log may not have let go of it yet.
    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    // A 32 MB scratch file left behind is untidy, not a reason to lose the verdict.
    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
