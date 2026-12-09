// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using CXEX.Build.Fonts;
using Spectre.Console;
using Spectre.Console.Cli;

namespace CXEX.CLI.Commands;

/// <summary>
/// `cxk icons build` - the icon table and the vendored Carbon SVGs into
/// cxicons.xfnt, an XFNT v2 face of glyphs named by meaning (roadmap 2.8a′5,
/// `docs/system/CX_ICONS.md`). The OS never reads SVG; the converter's
/// subset and its refusals are <see cref="IconConvert"/>'s.
/// </summary>
public class IconsBuildCommand : Command<IconsBuildCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<TABLE>")]
        [Description("The icon table: name, source icon and description a tab apart (os/icons/icons.tsv)")]
        public string Table { get; set; } = string.Empty;

        [CommandOption("--svg")]
        [Description("The icon set's svg folder, holding 32/ and, where an icon has one, 16/ (vendor/carbon/svg)")]
        public string Svg { get; set; } = string.Empty;

        [CommandOption("-o|--out")]
        [Description("Output .xfnt. Default: cxicons.xfnt beside the table")]
        public string? Out { get; set; }

        [CommandOption("--check")]
        [Description("Report only; write nothing")]
        public bool Check { get; set; }

        [CommandOption("--sheet")]
        [Description("Also draw every icon through the oracle rasteriser into this PNG: a row each, at 16, 24, 32 and 64 px (16 px uses the hand-tuned glyph where there is one)")]
        public string? Sheet { get; set; }
    }

    protected override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (!File.Exists(settings.Table))
        {
            AnsiConsole.MarkupLine($"[red]error:[/] no such file: {Markup.Escape(settings.Table)}");
            return 1;
        }
        if (settings.Svg.Length == 0 || !Directory.Exists(Path.Combine(settings.Svg, "32")))
        {
            AnsiConsole.MarkupLine("[red]error:[/] --svg must name a folder holding 32/ (vendor/carbon/svg)");
            return 1;
        }
        byte[] bytes;
        OutlineFace face;
        try
        {
            var rows = IconConvert.ReadTable(File.ReadAllText(settings.Table));
            face = IconConvert.Build(rows, settings.Svg);
            bytes = XfntOutline.Write(face);
        }
        catch (InvalidDataException ex)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] {Markup.Escape(settings.Table)}: {Markup.Escape(ex.Message)}");
            return 1;
        }
        int small = 0, points = 0;
        foreach (var n in face.Names) if (n.Small != 0) small++;
        foreach (var g in face.Glyphs) points += g.PointCount;
        AnsiConsole.MarkupLine($"[green]{Markup.Escape(face.Face)}[/]  {face.Names.Count} names, {small} with a 16 px version, " +
                               $"{face.Glyphs.Count} glyphs, {points} points, {bytes.Length} bytes");
        if (settings.Sheet != null)
        {
            File.WriteAllBytes(settings.Sheet, Sheet(face));
            AnsiConsole.MarkupLine($"sheet: [cyan]{Markup.Escape(settings.Sheet)}[/]");
        }
        if (settings.Check)
        {
            AnsiConsole.MarkupLine("[grey]--check: nothing written.[/]");
            return 0;
        }
        string outPath = settings.Out ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.Table))!, IconConvert.FileName + ".xfnt");
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        AnsiConsole.MarkupLine($"[green]SUCCESS:[/] wrote [cyan]{Markup.Escape(outPath)}[/]");
        return 0;
    }

    private static readonly int[] SheetSizes = { 16, 24, 32, 64 };

    /// <summary>Every icon at each sheet size, eight to a row, black on white, as a greyscale PNG.</summary>
    private static byte[] Sheet(OutlineFace f)
    {
        const int perRow = 8, pad = 8;
        int cellW = 0;
        foreach (int s in SheetSizes) cellW += s + pad;
        int cellH = SheetSizes[^1] + pad;
        int rows = (f.Names.Count + perRow - 1) / perRow;
        int w = perRow * (cellW + pad) + pad, h = rows * cellH + pad;
        var px = new byte[w * h];
        Array.Fill(px, (byte)255);
        for (int i = 0; i < f.Names.Count; i++)
        {
            var (_, glyph, small) = f.Names[i];
            int x0 = pad + i % perRow * (cellW + pad), y0 = pad + i / perRow * cellH;
            foreach (int s in SheetSizes)
            {
                var g = f.Glyphs[s == 16 && small != 0 ? small : glyph];
                var bm = OutlineRaster.Draw(g, s);
                // the em's top-left is the pen's origin, the ascender (the em) above the baseline
                for (int y = 0; y < bm.Height; y++)
                    for (int x = 0; x < bm.Width; x++)
                    {
                        int dx = x0 + bm.Left + x, dy = y0 + s + bm.Top + y;
                        if (dx < 0 || dy < 0 || dx >= w || dy >= h) continue;
                        int v = px[dy * w + dx] - bm.At(x, y);
                        px[dy * w + dx] = (byte)Math.Max(0, v);
                    }
                x0 += s + pad;
            }
        }
        return Png(px, w, h);
    }

    private static byte[] Png(byte[] grey, int w, int h)
    {
        using var raw = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(raw, System.IO.Compression.CompressionLevel.Optimal, true))
            for (int y = 0; y < h; y++) { z.WriteByte(0); z.Write(grey, y * w, w); }
        using var o = new MemoryStream();
        o.Write(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 });
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = 0;   // 8-bit greyscale
        Chunk(o, "IHDR", ihdr);
        Chunk(o, "IDAT", raw.ToArray());
        Chunk(o, "IEND", Array.Empty<byte>());
        return o.ToArray();
    }

    private static void Chunk(Stream o, string type, byte[] data)
    {
        var len = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        o.Write(len);
        var td = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type, 0, 4, td, 0);
        data.CopyTo(td, 4);
        o.Write(td);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in td)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, ~crc);
        o.Write(len);
    }
}
