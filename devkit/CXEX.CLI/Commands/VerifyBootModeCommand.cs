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
/// The display mode at the next boot, end to end (2.8c5c1, 2.8c5c2): a copy
/// of the image is booted four times, the boot mode record set before the
/// first, the second and the last. Boot 1 finds a mode on trial: the loader
/// must set it, the kernel mark it as tried, and the session open Settings
/// asking to keep it; Enter, pressed on the guest's keyboard as a user
/// would, must keep it (Settings' Keep has the focus). Boot 2 finds another
/// mode on trial, to go back to the kept one: set, asked about, and left
/// unkept. Boot 3 must be the kept mode again, from the loader, with the
/// record put back to it. Boot 4 finds on trial a mode the firmware does
/// not offer: the loader must fall back to its own choice and the kernel
/// put the record back. The image itself is never touched.
/// </summary>
public class VerifyBootModeCommand : Command<VerifyBootModeCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<IMAGE_PATH>")]
        [Description("The disk image. A copy is booted four times; the image is never modified")]
        public string ImagePath { get; set; } = string.Empty;

        [CommandOption("-t|--timeout")]
        [Description("Seconds to wait for each boot's verdict")]
        [DefaultValue(600)]
        public int TimeoutSeconds { get; set; } = 600;

        [CommandOption("--cpu")]
        [Description("QEMU CPU model. Default: QEMU's own")]
        public string? Cpu { get; set; }
    }

    // Modes QEMU's VGA BIOS offers and the loader's own list does not put first.
    private const ushort TrialW = 800, TrialH = 600;
    private const ushort NextW = 640, NextH = 480;
    // One no firmware offers.
    private const ushort NoW = 1000, NoH = 700;

    // What the session's display server says when it asks (os/apps/displayd.xfxn),
    // and what the kernel says when a trial is kept (kernel/drivers/video/bootmode.c).
    private const string Asked = "displayd: the display mode is on trial: Settings asks to keep it";
    private const string KeptLine = "the trial's mode kept:";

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
        void Store(BootModeRecord.Record r)
        {
            using var fs = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite);
            BootModeRecord.Write(fs, r);
        }

        try
        {
            using (var fs = new FileStream(copy, FileMode.Open, FileAccess.Read))
                if (BootModeRecord.FindArea(fs) is null) return Verdict(BootOutcome.Fail, "the image has no BOOTCFG partition", null);

            Store(new(BootModeRecord.Trial, TrialW, TrialH, 0, 0));
            string? why = Boot(copy, 1, Log(1), timeout, settings.Cpu,
                $"this boot's mode, as stored: {TrialW}x{TrialH}",
                $"mode on trial, kept only if kept this boot: {TrialW}x{TrialH}",
                new(BootModeRecord.Kept, TrialW, TrialH, TrialW, TrialH), Ask.AndKeep);
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 1: " + why, Log(1));

            Store(new(BootModeRecord.Trial, NextW, NextH, TrialW, TrialH));
            why = Boot(copy, 2, Log(2), timeout, settings.Cpu,
                $"this boot's mode, as stored: {NextW}x{NextH}",
                $"mode on trial, kept only if kept this boot: {NextW}x{NextH}",
                new(BootModeRecord.Trying, NextW, NextH, TrialW, TrialH), Ask.Only);
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 2: " + why, Log(2));

            why = Boot(copy, 3, Log(3), timeout, settings.Cpu,
                $"this boot's mode, as stored: {TrialW}x{TrialH}",
                $"mode never kept, back from {NextW}x{NextH}",
                new(BootModeRecord.Kept, TrialW, TrialH, TrialW, TrialH), Ask.No);
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 3: " + why, Log(3));

            Store(new(BootModeRecord.Trial, NoW, NoH, TrialW, TrialH));
            why = Boot(copy, 4, Log(4), timeout, settings.Cpu,
                "this boot's mode, the loader's own choice:",
                $"mode not set by the loader, back from {NoW}x{NoH}",
                new(BootModeRecord.Kept, TrialW, TrialH, TrialW, TrialH), Ask.No);
            if (why is not null) return Verdict(BootOutcome.Fail, "boot 4: " + why, Log(4));

            File.Delete(copy);
            return Verdict(BootOutcome.Pass, $"{TrialW}x{TrialH} was set on its trial, asked about and kept by Enter in Settings; {NextW}x{NextH}, asked about and never kept, gone back to it the boot after; {NoW}x{NoH}, not offered, was not set and its trial undone", null);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] could not start {QemuTool.Executable}: {Markup.Escape(ex.Message)}");
            return 1;
        }
    }

    /// <summary>What a boot's session must do about the trial: nothing, ask, or ask and be answered by Enter.</summary>
    private enum Ask { No, Only, AndKeep }

    /// <summary>
    /// One boot of the copy: it must pass, say both lines, ask (or not) as
    /// <paramref name="ask"/> says, and leave <paramref name="after"/>. Null, or why not.
    /// </summary>
    private static string? Boot(string copy, int n, string log, TimeSpan timeout, string? cpu, string said, string moved,
                                BootModeRecord.Record after, Ask ask)
    {
        AnsiConsole.MarkupLine($"[grey]boot {n}: expecting \"{Markup.Escape(moved)}\"{(ask == Ask.AndKeep ? ", Settings asking and Enter keeping it" : ask == Ask.Only ? ", Settings asking" : "")} (serial -> {Markup.Escape(log)})[/]");
        // The console wraps at its width, so a line can arrive in pieces.
        static string Joined(string l) => l.Replace("\r", "").Replace("\n", "");
        // The self-tests store and keep modes of their own before the
        // session starts: a keep counts only after the session has asked.
        static bool KeptAfterAsk(string j) { int a = j.IndexOf(Asked, StringComparison.Ordinal); return a >= 0 && j.IndexOf(KeptLine, a, StringComparison.Ordinal) >= 0; }
        BootVerdict Classify(string l)
        {
            var v = BootVerdict.Classify(l, full: ask != Ask.No);
            if (v.Outcome != BootOutcome.Pass || ask == Ask.No) return v;
            string j = Joined(l);
            if (!j.Contains(Asked)) return new(BootOutcome.Inconclusive, "the session has not asked to keep the mode", null);
            if (ask == Ask.AndKeep && !KeptAfterAsk(j)) return new(BootOutcome.Inconclusive, "Enter has not kept the mode", null);
            return v;
        }
        // Enter every 3 s once the session has asked, until the mode is kept:
        // Settings' window may not have the focus the moment it is asked for.
        var lastPress = DateTime.MinValue;
        string? Keys(string l)
        {
            if (ask != Ask.AndKeep) return null;
            string j = Joined(l);
            if (!j.Contains(Asked) || KeptAfterAsk(j) || DateTime.UtcNow - lastPress < TimeSpan.FromSeconds(3)) return null;
            lastPress = DateTime.UtcNow;
            return "ret";
        }
        var v = BootVerifier.Run(copy, log, timeout, Classify, null, cpu, snapshot: false, keys: ask == Ask.AndKeep ? Keys : null);
        if (v.Outcome != BootOutcome.Pass) return v.Reason;
        string text = Joined(File.ReadAllText(log));
        if (!text.Contains(said)) return $"the log does not say \"{said}\"";
        if (!text.Contains(moved)) return $"the log does not say \"{moved}\"";
        if (ask == Ask.No && text.Contains(Asked)) return "the session asked to keep a mode that is not on trial";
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
