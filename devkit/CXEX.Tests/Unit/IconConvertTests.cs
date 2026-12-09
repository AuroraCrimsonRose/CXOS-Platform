// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CXEX.Build.Fonts;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// Symbolic icons (roadmap 2.8a′5, `docs/system/CX_ICONS.md`): the named
/// glyphs of XFNT v2, the SVG converter and the system's icon table.
///
/// The names section is checked as the rest of the format is: one valid
/// face and a mutation per rule, each refused with its rule's words, and
/// os/apps/outline_tests.xfxn carrying the same face and mutations for the
/// OS's checker. The converter's shapes are measured by the coverage the
/// oracle rasteriser draws; its refusals by name; and every icon Carbon
/// ships is either converted or refused as bad data, never crashed on.
/// </summary>
public class IconConvertTests
{
    // ---- a small icon face --------------------------------------------------
    //
    // glyph 0 empty; glyph 1 a square; glyph 2 a triangle. "a-b" draws 1,
    // with 2 at 16 px; "go-up" draws 2. No map.
    internal static OutlineFace SmallIcons()
    {
        var f = new OutlineFace
        {
            Face = "Icons", Weight = 400, Ascender = 4096, CapHeight = 4096, XHeight = 4096,
        };
        f.Glyphs.Add(new OGlyph { Advance = 4096 });
        var sq = new OGlyph { Advance = 4096 };
        sq.Contours.Add(new() { P(0, 0), P(0, 4096), P(4096, 4096), P(4096, 0) });
        var tri = new OGlyph { Advance = 4096 };
        tri.Contours.Add(new() { P(0, 0), P(2048, 4096), P(4096, 0) });
        f.Glyphs.Add(sq);
        f.Glyphs.Add(tri);
        f.Names.Add(("a-b", 1, 2));
        f.Names.Add(("go-up", 2, 0));
        return f;
    }

    private static OPoint P(int x, int y) => new((short)x, (short)y, true);

    // Section starts of SmallIcons(): 2 names at 64, 3 glyphs at 144, 2
    // contours at 192, 7 points at 208, flags at 236, 244 bytes.
    private const int NameAt = 64, IconsLength = 244;

    private static void W16(byte[] f, int o, int v) { f[o] = (byte)v; f[o + 1] = (byte)(v >> 8); }
    private static void W32(byte[] f, int o, long v) { for (int i = 0; i < 4; i++) f[o + i] = (byte)(v >> (8 * i)); }

    [Fact]
    public void The_small_icon_face_is_valid_and_finds_its_names()
    {
        var bytes = XfntOutline.Write(SmallIcons());
        Assert.Equal(IconsLength, bytes.Length);
        var f = XfntOutline.Read(bytes);
        Assert.Equal(2, f.Names.Count);
        Assert.Equal(0, f.FindName("a-b"));
        Assert.Equal(("go-up", 2, 0), f.Names[f.FindName("go-up")]);
        Assert.Equal(2, f.Names[0].Small);
        Assert.Equal(-1, f.FindName("go"));
        Assert.Equal(-1, f.FindName("go-upx"));
        Assert.Equal(-1, f.FindName(""));
    }

    [Fact]
    public void A_face_with_no_names_is_written_as_before()
    {
        // offset 44 was a reserved zero: every font without names keeps its bytes
        var f = SmallIcons();
        f.Names.Clear();
        var bytes = XfntOutline.Write(f);
        Assert.Equal(0u, BitConverter.ToUInt32(bytes, 44));
        Assert.Equal(IconsLength - 2 * XfntOutline.NameRecord, bytes.Length);
    }

    public static IEnumerable<object[]> NameMutations() => new (string Name, Action<byte[]> Break, string Says)[]
    {
        ("name count",        f => W32(f, 44, 0x10000),                         "name count"),
        ("names disagree",    f => W32(f, 44, 1),                               "the counts describe"),
        ("name empty",        f => f[NameAt] = 0,                               "empty"),
        ("name digit first",  f => f[NameAt] = (byte)'1',                       "not a-z"),
        ("name upper case",   f => f[NameAt + 1] = (byte)'B',                   "not a-z"),
        ("name underscore",   f => f[NameAt + 1] = (byte)'_',                   "not a-z"),
        ("name tail",         f => f[NameAt + 35] = (byte)'x',                  "not a-z"),
        ("name order",        f => { W32(f, NameAt + 40, 0x00622D61); f[NameAt + 44] = 0; }, "not strictly ascending"),
        ("name glyph zero",   f => W16(f, NameAt + 36, 0),                      "not a drawn glyph"),
        ("name glyph past",   f => W16(f, NameAt + 36, 3),                      "not a drawn glyph"),
        ("name small past",   f => W16(f, NameAt + 38, 3),                      "small glyph"),
    }.Select(m => new object[] { m.Name, m.Break, m.Says });

    [Theory]
    [MemberData(nameof(NameMutations))]
    public void Each_name_rule_refuses_its_own_break(string name, Action<byte[]> breakIt, string says)
    {
        _ = name;
        var bad = XfntOutline.Write(SmallIcons());
        breakIt(bad);
        var ex = Assert.Throws<InvalidDataException>(() => XfntOutline.Read(bad));
        Assert.Contains(says, ex.Message);
    }

    [Fact]
    public void Every_truncation_of_the_icon_face_is_refused()
    {
        var good = XfntOutline.Write(SmallIcons());
        for (int n = 0; n < good.Length; n++)
            Assert.Throws<InvalidDataException>(() => XfntOutline.Read(good[..n]));
    }

    // ---- the OS's checker is held to the same face and breaks ----

    private static uint[] XArray(string src, string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(src,
            $@"global {name}: \[(\d+)\]u(?:8|32) = \[([^\]]*)\];");
        Assert.True(m.Success, $"{name} is in outline_tests.xfxn");
        var items = m.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.StartsWith("0x") ? Convert.ToUInt32(s[2..], 16) : uint.Parse(s)).ToArray();
        Assert.Equal(int.Parse(m.Groups[1].Value), items.Length);
        return items;
    }

    [Fact]
    public void The_OS_tests_hold_the_icon_face_and_every_name_mutation()
    {
        string? root = TestEnv.RepoRoot;
        Assert.SkipWhen(root is null, "no CXOS checkout found. Set CXK_ROOT to the repository root.");
        string src = File.ReadAllText(Path.Combine(root!, "os", "apps", "outline_tests.xfxn"));

        var good = XfntOutline.Write(SmallIcons());
        var have = XArray(src, "ot_icons").Select(v => (byte)v).ToArray();
        Assert.True(good.SequenceEqual(have),
            "ot_icons must be the writer's bytes:\n" + string.Join(",", good.Select(b => b.ToString())));

        uint[] at = XArray(src, "ot_n_at"), size = XArray(src, "ot_n_size"), val = XArray(src, "ot_n_val");
        uint[] at2 = XArray(src, "ot_n_at2"), size2 = XArray(src, "ot_n_size2"), val2 = XArray(src, "ot_n_val2");
        Assert.Equal(NameMutations().Count(), at.Length);
        var mutations = NameMutations().ToList();
        for (int i = 0; i < at.Length; i++)
        {
            var bad = (byte[])good.Clone();
            for (int k = 0; k < size[i]; k++) bad[at[i] + k] = (byte)(val[i] >> (8 * k));
            for (int k = 0; k < size2[i]; k++) bad[at2[i] + k] = (byte)(val2[i] >> (8 * k));
            // the same break as the host's mutation of the same index
            var mine = (byte[])good.Clone();
            ((Action<byte[]>)mutations[i][1])(mine);
            Assert.True(mine.SequenceEqual(bad), $"name mutation {i} ({mutations[i][0]}) is the same break on both sides");
        }
    }

    // ---- the converter ------------------------------------------------------

    private static string Svg(string body, int size = 32)
        => $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {size} {size}\">{body}</svg>";

    /// <summary>Coverage drawn at ppem 64, in pixels (a full pixel is 255).</summary>
    private static double Area(OGlyph g, int ppem = 64)
        => OutlineRaster.Draw(g, ppem).Coverage.Sum(b => (double)b) / 255;

    [Fact]
    public void A_rect_fills_its_area_and_lands_upright_on_the_em()
    {
        // 16 x 8 units of a 32 grid at 64 ppem: 32 x 16 pixels, y flipped
        var g = IconConvert.Convert(Svg("<rect x=\"8\" y=\"4\" width=\"16\" height=\"8\"/>"));
        Assert.Equal((short)1024, g.XMin);
        Assert.Equal((short)3072, g.XMax);
        Assert.Equal((short)(4096 - 12 * 128), g.YMin);
        Assert.Equal((short)(4096 - 4 * 128), g.YMax);
        Assert.Equal(32 * 16, Area(g), 0.5);
    }

    [Fact]
    public void A_circle_and_an_arc_path_cover_the_circles_area()
    {
        double want = Math.PI * 20 * 20;   // r 10 of 32 at 64 ppem: r 20 pixels
        var c = IconConvert.Convert(Svg("<circle cx=\"16\" cy=\"16\" r=\"10\"/>"));
        // the rasteriser flattens a curve to chords at most 1/8 px inside it
        Assert.Equal(want, Area(c), want * 0.01);
        var a = IconConvert.Convert(Svg("<path d=\"M6,16a10,10,0,1,0,20,0A10,10,0,1,0,6,16Z\"/>"));
        Assert.Equal(Area(c), Area(a), want * 0.002);
    }

    [Theory]
    // from the top of a circle of r 10 to its right: the large arc either
    // way round is three quarters of it, the small arc one quarter; with
    // the centre's two radii each pie is that much of the circle's area
    [InlineData("M16,16V6A10,10,0,1,0,26,16Z", 0.75)]
    [InlineData("M16,16H26A10,10,0,1,1,16,6Z", 0.75)]
    [InlineData("M16,16V6A10,10,0,0,1,26,16Z", 0.25)]
    [InlineData("M16,16H26A10,10,0,0,0,16,6Z", 0.25)]
    public void An_arc_goes_the_way_round_its_flags_say(string d, double part)
    {
        double want = Math.PI * 20 * 20 * part;
        var g = IconConvert.Convert(Svg($"<path d=\"{d}\"/>"));
        Assert.Equal(want, Area(g), want * 0.01);
    }

    [Fact]
    public void A_hole_drawn_the_other_way_round_is_cut_out()
    {
        // Carbon's holes are reversed subpaths under non-zero fill
        var g = IconConvert.Convert(Svg("<path d=\"M4,4H28V28H4ZM10,10V22H22V10Z\"/>"));
        Assert.Equal(48 * 48 - 24 * 24, Area(g), 1);
    }

    [Fact]
    public void Relative_commands_and_smooth_curves_draw_what_their_absolute_forms_draw()
    {
        var abs = IconConvert.Convert(Svg("<path d=\"M4,16C4,8,12,4,16,4S28,8,28,16Q28,28,16,28T4,16Z\"/>"));
        var rel = IconConvert.Convert(Svg("<path d=\"m4 16c0-8 8-12 12-12s12 4 12 12q0 12-12 12t-12-12z\"/>"));
        Assert.Equal(OutlineRaster.Draw(abs, 48).Coverage, OutlineRaster.Draw(rel, 48).Coverage);
    }

    [Fact]
    public void A_rotation_about_a_point_turns_a_bar()
    {
        var bar = IconConvert.Convert(Svg("<rect x=\"14\" y=\"4\" width=\"4\" height=\"24\"/>"));
        var turned = IconConvert.Convert(Svg("<rect x=\"14\" y=\"4\" width=\"4\" height=\"24\" transform=\"rotate(90 16 16)\"/>"));
        Assert.Equal((bar.XMin, bar.XMax), (turned.YMin, turned.YMax));
        Assert.Equal(Area(bar), Area(turned), 0.5);
        var g = IconConvert.Convert(Svg("<g transform=\"translate(2)\"><rect x=\"0\" y=\"0\" width=\"4\" height=\"4\" transform=\"scale(2)\"/></g>"));
        Assert.Equal((short)256, g.XMin);
        Assert.Equal((short)(256 + 1024), g.XMax);
    }

    [Fact]
    public void What_Carbon_hides_draws_nothing()
    {
        var g = IconConvert.Convert(Svg(
            "<path d=\"M4,4H8V8H4Z\" data-icon-path=\"inner-path\" opacity=\"0\"/>" +
            "<rect width=\"32\" height=\"32\" fill=\"none\"/>" +
            "<path d=\"M4,4H8V8H4Z\" stroke-width=\"0\"/>"));
        Assert.Single(g.Contours);
        Assert.Equal(8 * 8, Area(g), 0.5);
    }

    [Fact]
    public void A_16px_icon_is_scaled_onto_the_same_em()
    {
        var g = IconConvert.Convert(Svg("<rect x=\"0\" y=\"0\" width=\"16\" height=\"16\"/>", 16));
        Assert.Equal((0, 0, 4096, 4096), (g.XMin, g.YMin, g.XMax, g.YMax));
    }

    [Fact]
    public void Every_quadratic_stays_within_the_tolerance_of_its_cubic()
    {
        // a cubic far from any quadratic is split until each piece fits
        var g = IconConvert.Convert(Svg("<path d=\"M2,30C2,-20,30,52,30,2L30,30Z\"/>"));
        int quads = g.Contours[0].Count(p => !p.OnCurve);
        Assert.True(quads > 4, $"{quads} quadratics");
        Assert.All(g.Contours[0], p => Assert.InRange(p.Y, (short)-16384, (short)16384));
    }

    public static IEnumerable<object[]> Refusals() => new (string Body, string Says)[]
    {
        ("<path d=\"M4,4H8V8Z\" stroke-width=\"2\"/>",         "a stroke"),
        ("<path d=\"M4,4H8V8Z\" stroke=\"#000\"/>",            "'stroke'"),
        ("<path d=\"M4,4H8V8Z\" fill-rule=\"evenodd\"/>",      "fill-rule evenodd"),
        ("<path d=\"M4,4H8V8Z\" clip-rule=\"evenodd\"/>",      "'clip-rule'"),
        ("<path d=\"M4,4H8V8Z\" fill=\"#f00\"/>",              "one colour"),
        ("<path d=\"M4,4H8V8Z\" opacity=\"0.5\"/>",            "opacity"),
        ("<path d=\"M4,4H8V8Z\" style=\"fill:red\"/>",         "'style'"),
        ("<text>A</text>",                                     "<text>"),
        ("<use href=\"#a\"/>",                                 "'href'"),
        ("<image width=\"4\" height=\"4\"/>",                  "<image>"),
        ("<switch><g/></switch>",                              "<switch>"),
        ("<ellipse cx=\"4\" cy=\"4\" rx=\"2\" ry=\"1\"/>",     "<ellipse>"),
        ("<path d=\"4,4H8V8Z\"/>",                             "start with a command"),
        ("<path d=\"L4,4\"/>",                                 "before its first moveto"),
        ("<path d=\"M4,4X8\"/>",                               "a number expected"),
        ("<path d=\"M4,4A2,2,0,2,0,8,8\"/>",                   "arc flag"),
        ("<path d=\"M4,4H8V8Z\" transform=\"skewX(10)\"/>",    "skewX"),
        ("<circle cx=\"4\" cy=\"4\" r=\"0\"/>",                "radius"),
        ("<rect width=\"0\" height=\"4\"/>",                   "no area"),
        ("<path d=\"M0,0H40000V4Z\"/>",                        "beyond"),
    }.Select(r => new object[] { r.Body, r.Says });

    [Theory]
    [MemberData(nameof(Refusals))]
    public void What_the_subset_leaves_out_is_refused_by_name(string body, string says)
    {
        var ex = Assert.Throws<InvalidDataException>(() => IconConvert.Convert(Svg(body)));
        Assert.Contains(says, ex.Message);
    }

    [Fact]
    public void A_document_type_or_an_entity_is_refused_unread()
    {
        string xxe = "<?xml version=\"1.0\"?><!DOCTYPE svg [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]>"
                   + "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><path d=\"&e;\"/></svg>";
        Assert.Throws<InvalidDataException>(() => IconConvert.Convert(xxe));
        Assert.Throws<InvalidDataException>(() => IconConvert.Convert("<svg viewBox=\"0 0 32 16\"/>"));
        Assert.Throws<InvalidDataException>(() => IconConvert.Convert("<svg viewBox=\"2 0 32 32\"/>"));
        Assert.Throws<InvalidDataException>(() => IconConvert.Convert("<html/>"));
    }

    // ---- the table ----------------------------------------------------------

    [Theory]
    [InlineData("a\tb", "three columns")]
    [InlineData("Go-up\tarrow--up\tUp", "not a glyph name")]
    [InlineData("go-up\t../x\tUp", "bare name")]
    [InlineData("go-up\tarrow--up\t ", "no description")]
    [InlineData("go-up\tarrow--up\tUp\ngo-up\tarrow--up\tUp", "named twice")]
    [InlineData("# only a comment\n", "names no icons")]
    public void A_bad_table_is_refused_by_line(string table, string says)
    {
        var ex = Assert.Throws<InvalidDataException>(() => IconConvert.ReadTable(table));
        Assert.Contains(says, ex.Message);
    }

    // ---- Carbon ---------------------------------------------------------------

    private static string? CarbonSvg()
    {
        string? root = TestEnv.RepoRoot;
        return root is null ? null : Path.Combine(root, "vendor", "carbon", "svg");
    }

    [Fact]
    public void The_system_table_builds_a_face_the_checker_accepts()
    {
        string? svg = CarbonSvg();
        Assert.SkipWhen(svg is null, "no CXOS checkout found. Set CXK_ROOT to the repository root.");
        var rows = IconConvert.ReadTable(File.ReadAllText(Path.Combine(TestEnv.RepoRoot!, "os", "icons", "icons.tsv")));
        var face = IconConvert.Build(rows, svg!);
        var back = XfntOutline.Read(XfntOutline.Write(face));
        Assert.Equal(rows.Count, back.Names.Count);
        foreach (var r in rows)
        {
            int i = back.FindName(r.Name);
            Assert.True(i >= 0, r.Name);
            Assert.NotEmpty(back.Glyphs[back.Names[i].Glyph].Contours);
        }
        // Carbon's hand-tuned 16 px icon rides beside the scalable one
        var close = back.Names[back.FindName("system-search")];
        Assert.NotEqual(0, close.Small);
        Assert.NotEqual(close.Glyph, close.Small);
        // two names for one icon share its glyph
        Assert.Equal(back.Names[back.FindName("edit-delete")].Glyph, back.Names[back.FindName("user-trash")].Glyph);
    }

    [Fact]
    public void Every_icon_Carbon_ships_converts_or_is_refused_as_bad_data()
    {
        string? svg = CarbonSvg();
        Assert.SkipWhen(svg is null, "no CXOS checkout found. Set CXK_ROOT to the repository root.");
        int ok = 0;
        var refused = new Dictionary<string, int>();
        var example = new Dictionary<string, string>();
        // the size folders: the loose files beside them (carets on an 8x4 box) are not icons
        var files = new[] { "16", "20", "24", "32" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(svg!, d), "*.svg"));
        foreach (var file in files)
        {
            try
            {
                var g = IconConvert.Convert(File.ReadAllText(file));
                var f = new OutlineFace { Face = "T", Ascender = 4096 };
                f.Glyphs.Add(g);
                XfntOutline.Read(XfntOutline.Write(f));
                ok++;
            }
            catch (InvalidDataException ex)
            {
                string why = ex.Message.Split(' ').Take(4).Aggregate((a, b) => a + " " + b);
                refused[why] = refused.GetValueOrDefault(why) + 1;
                example.TryAdd(why, Path.GetRelativePath(svg!, file));
            }
        }
        var tally = string.Join("; ", refused.Select(kv => $"{kv.Value}× {kv.Key} (e.g. {example[kv.Key]})"));
        // 2731 files: all but those drawn with even-odd fill, an embedded <switch>,
        // or a viewBox a thousandth off square (content-navigator-sync--loading)
        Assert.True(ok >= 2700, $"{ok} converted; refused: {tally}");
        Assert.All(refused.Keys, k => Assert.True(k.StartsWith("fill-rule evenodd") || k.StartsWith("<switch>") || k.StartsWith("the viewBox"), tally));
        Assert.True(refused.Values.Sum() <= 30, tally);
    }
}
