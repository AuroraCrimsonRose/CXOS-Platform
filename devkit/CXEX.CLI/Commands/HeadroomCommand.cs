// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Tools;
using Spectre.Console;
using Spectre.Console.Cli;
using System.ComponentModel;
using System.Threading;

namespace CXEX.CLI.Commands;

/// <summary>
/// <c>cxk headroom</c> (limits2): each fixed limit's use against its size,
/// from the tree and, given <c>--log</c>, a boot's serial log
/// (<see cref="Headroom"/>). Exit 0 when nothing is past its size (a limit
/// near the top warns), 1 when one is or a whole boot left a figure out,
/// 2 when it could not read the tree or the log.
/// </summary>
public class HeadroomCommand : Command<HeadroomCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandOption("--log <FILE>")]
        [Description("A boot's serial log (verify-boot --log, or <img>.serial.log): its @ktest limit lines. Without it, the tree's limits alone")]
        public string? Log { get; set; }

        [CommandOption("--root <DIR>")]
        [Description("The repository root. Default: found from the working directory")]
        public string? Root { get; set; }
    }

    protected override int Execute(CommandContext context, Settings s, CancellationToken cancellationToken)
    {
        string? root = OsBuildCommand.ResolveRoot(s.Root);
        if (root is null) { AnsiConsole.MarkupLine("[red]error:[/] could not find the repository root (--root)"); return 2; }
        string? log = null;
        if (s.Log is not null)
        {
            if (!File.Exists(s.Log)) { AnsiConsole.MarkupLine($"[red]error:[/] no serial log at {Markup.Escape(s.Log)}"); return 2; }
            log = File.ReadAllText(s.Log);
        }
        IReadOnlyList<HeadroomRow> rows;
        try { rows = Read(root, log); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] {Markup.Escape(e.Message)}");
            return 2;
        }

        var table = new Table().AddColumns("limit", "used", "size", "%", "", "from");
        foreach (var r in rows)
        {
            string tag = r.Level switch
            {
                HeadroomLevel.Ok => "[green]ok[/]",
                HeadroomLevel.Near => "[yellow]near[/]",
                HeadroomLevel.Over => "[red]PAST[/]",
                HeadroomLevel.Missing => "[red]MISSING[/]",
                _ => "[grey]not measured[/]",
            };
            table.AddRow(Markup.Escape(r.Name),
                r.Use?.Used.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-",
                r.Use?.Size.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-",
                r.Use is null ? "-" : r.Use.Percent + "%",
                tag, Markup.Escape(r.Where));
        }
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine(Markup.Escape(Headroom.Summary(rows)));
        return Headroom.Fails(rows) ? 1 : 0;
    }

    /// <summary>
    /// The report for this tree and, when <paramref name="serialLog"/> is
    /// given, that boot: a boot that skipped tests (its @ktest end line says
    /// so) is narrowed, and its missing figures are not measured.
    /// </summary>
    public static IReadOnlyList<HeadroomRow> Read(string root, string? serialLog)
    {
        var tree = Headroom.FromTree(root);
        if (serialLog is null) return Headroom.Report(tree, null, narrowed: false);
        var tests = SelfTestReport.Parse(serialLog);
        bool narrowed = tests.Skipped > 0 || (tests.EndSkipped ?? 0) > 0;
        return Headroom.Report(tree, Headroom.FromSerial(serialLog), narrowed);
    }
}
