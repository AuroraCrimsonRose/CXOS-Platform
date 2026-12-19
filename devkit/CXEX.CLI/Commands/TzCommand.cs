// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CXEX.Build.Time;
using Spectre.Console;
using Spectre.Console.Cli;

namespace CXEX.CLI.Commands;

/// <summary>
/// `cxk tz build` - the tz database's sources (vendor/tzdata) to a file per
/// zone, &lt;out&gt;/&lt;Area&gt;/&lt;City&gt;.xtz, and every link in &lt;out&gt;/links.xtzl
/// (roadmap 2.8c5e2); with --hours, &lt;out&gt;/hours.tab from CLDR (2.8c5e3b2).
/// </summary>
public class TzBuildCommand : Command<TzBuildCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<SOURCE_DIR>")]
        [Description("The tz database's directory (vendor/tzdata)")]
        public string Source { get; set; } = string.Empty;

        [CommandOption("-o|--out")]
        [Description("The directory to write the zones and links.xtzl into")]
        public string? Out { get; set; }

        [CommandOption("--list")]
        [Description("Also write the zones' names, one a line, to this file")]
        public string? List { get; set; }

        [CommandOption("--hours")]
        [Description("CLDR's timeData.json: also write <out>/hours.tab, each zone1970.tab zone's region's hours (2.8c5e3b2)")]
        public string? Hours { get; set; }
    }

    protected override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (settings.Out is null) { AnsiConsole.MarkupLine("[red]error:[/] give -o <dir>"); return 1; }
        try
        {
            var src = TzSource.LoadDirectory(settings.Source);
            var links = TzCompiler.ResolveLinks(src);
            Directory.CreateDirectory(settings.Out);
            int bytes = 0, maxTrans = 0, maxFile = 0;
            foreach (var zone in src.Zones)
            {
                var z = TzCompiler.Compile(zone, src);
                byte[] b = Xtz.Write(z);
                string path = Path.Combine(settings.Out, zone.Name.Replace('/', Path.DirectorySeparatorChar) + ".xtz");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, b);
                bytes += b.Length;
                maxTrans = Math.Max(maxTrans, z.Transitions.Count);
                maxFile = Math.Max(maxFile, b.Length);
            }
            File.WriteAllBytes(Path.Combine(settings.Out, "links.xtzl"), Xtzl.Write(links));
            string hoursSaid = "";
            if (settings.Hours is not null)
            {
                var d = TzHours.ReadTimeData(File.ReadAllText(settings.Hours));
                var joined = TzHours.Join(d, TzHours.ReadZoneTab(File.ReadAllText(Path.Combine(settings.Source, "zone1970.tab"))));
                byte[] hb = TzHours.Write(d, joined);
                File.WriteAllBytes(Path.Combine(settings.Out, "hours.tab"), hb);
                hoursSaid = $", hours.tab ({joined.Count(z => z.Hours == 12)} of {joined.Count} zones 12-hour, {hb.Length} bytes)";
            }
            if (settings.List is not null)
                File.WriteAllText(settings.List, string.Join("\n", src.Zones.Select(z => z.Name).OrderBy(n => n, StringComparer.Ordinal)) + "\n");
            AnsiConsole.MarkupLine($"[green]{src.Zones.Count}[/] zones ({bytes} bytes, largest {maxFile}, most transitions {maxTrans}), {links.Count} links{hoursSaid} -> [cyan]{Markup.Escape(settings.Out)}[/]");
            return 0;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
    }
}

/// <summary>
/// `cxk tz check` - each zone file read whole and listed as os/xc/tzcheck.xfxn
/// lists it (Xtz.CheckListing), or the reason it is refused; the Differential
/// test holds std/tzone.xfxn to this.
/// </summary>
public class TzCheckCommand : Command<TzCheckCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<ROOT>")]
        [Description("The directory the zones were built into")]
        public string Root { get; set; } = string.Empty;

        [CommandArgument(1, "<NAMES>")]
        [Description("Zone names (Europe/Dublin); each is read from <ROOT>/<name>.xtz")]
        public string[] Names { get; set; } = Array.Empty<string>();

        [CommandOption("--links")]
        [Description("The names are links: each is looked up in <ROOT>/links.xtzl, then its zone listed")]
        public bool Links { get; set; }
    }

    protected override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        int bad = 0;
        System.Collections.Generic.List<(string Name, string Zone)>? links = null;
        if (settings.Links)
        {
            try { links = Xtzl.Read(File.ReadAllBytes(Path.Combine(settings.Root, "links.xtzl"))); }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                sb.Append("zone links.xtzl refused: ").Append(ex is IOException ? "no such file" : ex.Message).Append('\n');
                Write(sb);
                return 1;
            }
        }
        foreach (string asked in settings.Names)
        {
            string name = asked;
            if (links is not null)
            {
                int k = links.FindIndex(l => l.Name == asked);
                if (k < 0) { sb.Append("zone ").Append(asked).Append(" refused: no such link\n"); bad++; continue; }
                name = links[k].Zone;
                sb.Append("link ").Append(asked).Append(" -> ").Append(name).Append('\n');
            }
            string path = Path.Combine(settings.Root, name + ".xtz");
            try
            {
                var z = Xtz.Read(File.ReadAllBytes(path), name);
                sb.Append(Xtz.CheckListing(z));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                sb.Append("zone ").Append(name).Append(" refused: ").Append(ex is IOException ? "no such file" : ex.Message).Append('\n');
                bad++;
            }
        }
        Write(sb);
        return bad == 0 ? 0 : 1;
    }

    // raw bytes, not the console's text: the listing is compared byte for byte
    private static void Write(StringBuilder sb)
    {
        using var stdout = Console.OpenStandardOutput();
        byte[] o = Encoding.ASCII.GetBytes(sb.ToString());
        stdout.Write(o, 0, o.Length);
    }
}
