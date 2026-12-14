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
/// The display mode at the next boot, end to end (2.8c5c1): a copy of the
/// image is booted three times, with the boot mode record set before the
/// first and the last. Boot 1 finds a mode on trial: the loader must set it
/// and the kernel mark it as tried. Boot 2, nobody having kept it, must be
/// the loader's own choice again with the record cleared. Boot 3 finds on
/// trial a mode the firmware does not offer: the loader must fall back to
/// its own choice and the kernel put the record back. The image itself is
/// never touched. Keeping a mode is held by the self-test of SYS_BOOT_MODE.
/// </summary>
public class VerifyBootModeCommand : Command<VerifyBootModeCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<IMAGE_PATH>")]
        [Description("The disk image. A copy is booted three times; the image is never modified")]
        public string ImagePath { get; set; } = string.Empty;

        [CommandOption("-t|--timeout")]
        [Description("Seconds to wait for each boot's verdict")]
        [DefaultValue(600)]
        public int TimeoutSeconds { get; set; } = 600;

        [CommandOption("--cpu")]
        [Description("QEMU CPU model. Default: QEMU's own")]
        public string? Cpu { get; set; }
    }

    // A mode QEMU's VGA BIOS offers and the loader's own list does not put first.
    private const ushort TrialW = 800, TrialH = 600;
    // One no firmware offers.
    private const ushort NoW = 1000, NoH = 700;

    protected override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (!File.Exists(settings.ImagePath))
        {
            AnsiConsole.MarkupLine($"[red]error:[/] disk image not found: '{Markup.Escape(settings.ImagePath)}'");
            return 1;
        }
        string copy = settings.ImagePath + ".bootmode.img";
        var timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        File.Copy(settings.ImagePath, copy, overwrite: true);
        string Log(int n) => settings.ImagePath + $".bootmode{n}.serial.log";

        try
        {
            using (var fs = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite))
            {
                if (BootModeRecord.FindArea(fs) is null) return Verdict(BootOutcome.Fail, "the image has no BOOTCFG partition", null);
                BootModeRecord.Write(fs, new(BootModeRecord.Trial, TrialW, TrialH, 0, 0));
            }

            string? why = Boot(copy, 1, Log(1), timeout, settings.Cpu,
                $"this boot's mode, as stored: {TrialW}x{TrialH}",
                $"mode on trial, kept only if kept this boot: {TrialW}x{TrialH}",
                new(BootModeRecord.Trying, TrialW, TrialH, 0, 0));
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 1: " + why, Log(1));

            why = Boot(copy, 2, Log(2), timeout, settings.Cpu,
                "this boot's mode, the loader's own choice:",
                $"mode never kept, back from {TrialW}x{TrialH}",
                new(BootModeRecord.None, 0, 0, 0, 0));
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 2: " + why, Log(2));

            using (var fs = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite))
                BootModeRecord.Write(fs, new(BootModeRecord.Trial, NoW, NoH, 0, 0));
            why = Boot(copy, 3, Log(3), timeout, settings.Cpu,
                "this boot's mode, the loader's own choice:",
                $"mode not set by the loader, back from {NoW}x{NoH}",
                new(BootModeRecord.None, 0, 0, 0, 0));
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 3: " + why, Log(3));

            File.Delete(copy);
            return Verdict(BootOutcome.Pass, $"{TrialW}x{TrialH} was set on its trial and, never kept, gone the boot after; {NoW}x{NoH}, not offered, was not set and its trial undone", null);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] could not start {QemuTool.Executable}: {Markup.Escape(ex.Message)}");
            return 1;
        }
    }

    /// <summary>One boot of the copy: it must pass, say both lines, and leave <paramref name="after"/>. Null, or why not.</summary>
    private static string? Boot(string copy, int n, string log, TimeSpan timeout, string? cpu, string said, string moved, BootModeRecord.Record after)
    {
        AnsiConsole.MarkupLine($"[grey]boot {n}: expecting \"{Markup.Escape(moved)}\" (serial -> {Markup.Escape(log)})[/]");
        var v = BootVerifier.Run(copy, log, timeout, l => BootVerdict.Classify(l, full: false), null, cpu, snapshot: false);
        if (v.Outcome != BootOutcome.Pass) return v.Reason;
        // The console wraps at its width, so a line can arrive in pieces.
        string text = File.ReadAllText(log).Replace("\r", "").Replace("\n", "");
        if (!text.Contains(said)) return $"the log does not say \"{said}\"";
        if (!text.Contains(moved)) return $"the log does not say \"{moved}\"";
        BootModeRecord.Record? r;
        using (var fs = new FileStream(copy, FileMode.Open, FileAccess.Read)) r = BootModeRecord.Read(fs);
        if (r != after) return $"the record after it is {(r is null ? "none" : r.ToString())}, not {after}";
        return null;
    }

    private static int Verdict(BootOutcome o, string reason, string? log)
    {
        string what = o switch { BootOutcome.Pass => "[green]VERDICT: PASS[/]", BootOutcome.Fail => "[red]VERDICT: FAIL[/]", _ => "[yellow]VERDICT: INCONCLUSIVE[/]" };
        AnsiConsole.MarkupLine($"{what} - {Markup.Escape(reason)}");
        if (log is not null) AnsiConsole.MarkupLine($"[grey]  log: {Markup.Escape(log)}[/]");
        return (int)o;
    }
}
