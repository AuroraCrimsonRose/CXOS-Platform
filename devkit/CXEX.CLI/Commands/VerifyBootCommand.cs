// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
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
