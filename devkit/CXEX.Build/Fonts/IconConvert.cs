// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;

namespace CXEX.Build.Fonts;

/// <summary>One row of the icon table: a name by meaning, the source icon, a description.</summary>
public readonly record struct IconRow(string Name, string Source, string Description, int Line);

/// <summary>
/// Symbolic icons into XFNT v2 (`docs/system/CX_ICONS.md` §2): each icon a
/// glyph named by meaning, so icons share the font rasteriser and checker.
///
/// The OS never reads SVG. This reads the small subset Carbon is published
/// in, and refuses everything else by name: `svg` with a square viewBox at
/// the origin, `g`, `path` (every command, arcs included), `circle`, `rect`
/// (rounded or not), and the `matrix`, `translate`, `rotate` and `scale`
/// transforms. Fill is non-zero, SVG's default, as the rasteriser's. An
/// element Carbon hides (`fill="none"`, `opacity="0"`, its two-tone
/// `data-icon-path="inner-path"`) draws nothing and is skipped. A stroke,
/// even-odd fill, clipping, text or an external reference is refused.
///
/// Curves become quadratics: an arc becomes cubics of at most a quarter
/// turn, and a cubic is split until one quadratic lies within
/// <see cref="Tolerance"/> em units of it (the error bound is
/// √3/36·|P3 − 3P2 + 3P1 − P0|). The work is in doubles in em units, after
/// the transform; each point is rounded once.
/// </summary>
public static class IconConvert
{
    /// <summary>How far a quadratic may stray from its cubic, in em units (1/128 of Carbon's 32 px grid).</summary>
    public const double Tolerance = 1.0;

    public const string FileName = "cxicons";

    /// <summary>Read the table: name, source, description, a tab apart; # comments.</summary>
    public static List<IconRow> ReadTable(string text)
    {
        var rows = new List<IconRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int line = 0;
        foreach (var raw in text.Split('\n'))
        {
            line++;
            var l = raw.TrimEnd('\r');
            if (l.Length == 0 || l[0] == '#') continue;
            var parts = l.Split('\t');
            if (parts.Length != 3) throw new InvalidDataException($"line {line}: three columns a tab apart, not {parts.Length}");
            string name = parts[0], src = parts[1], desc = parts[2];
            if (!XfntOutline.ValidName(name))
                throw new InvalidDataException($"line {line}: '{name}' is not a glyph name (1-{XfntOutline.NameBytes} of a-z, 0-9, '-', from a letter)");
            if (!seen.Add(name)) throw new InvalidDataException($"line {line}: '{name}' named twice");
            if (src.Length == 0 || src.IndexOfAny(new[] { '/', '\\', '.', ':' }) >= 0)
                throw new InvalidDataException($"line {line}: '{src}' is not an icon's bare name");
            if (desc.Trim().Length == 0) throw new InvalidDataException($"line {line}: no description");
            rows.Add(new IconRow(name, src, desc, line));
        }
        if (rows.Count == 0) throw new InvalidDataException("the table names no icons");
        return rows;
    }

    /// <summary>
    /// Build the icon face: each row's icon from <c>svgDir/32</c>, and its
    /// <c>svgDir/16</c> version where one exists. Glyph 0 is empty: an
    /// unknown name draws nothing.
    /// </summary>
    public static OutlineFace Build(IReadOnlyList<IconRow> rows, string svgDir, string face = "CX Icons")
    {
        var f = new OutlineFace
        {
            Face = face, Weight = 400,
            Ascender = XfntOutline.Em, Descender = 0, LineGap = 0,
            CapHeight = XfntOutline.Em, XHeight = XfntOutline.Em,
            UnderlinePosition = 0, UnderlineThickness = 0,
        };
        f.Glyphs.Add(new OGlyph { Advance = XfntOutline.Em });
        var bySource = new Dictionary<string, int>(StringComparer.Ordinal);   // one glyph per file

        int GlyphOf(string path, string what)
        {
            if (bySource.TryGetValue(path, out int g)) return g;
            OGlyph glyph;
            try { glyph = Convert(File.ReadAllText(path)); }
            catch (InvalidDataException ex) { throw new InvalidDataException($"{what}: {ex.Message}", ex); }
            g = f.Glyphs.Count;
            if (g > XfntOutline.MaxGlyphs) throw new InvalidDataException("more glyphs than a face holds");
            f.Glyphs.Add(glyph);
            bySource[path] = g;
            return g;
        }

        var named = new List<(string Name, int Glyph, int Small)>();
        foreach (var r in rows)
        {
            string big = Path.Combine(svgDir, "32", r.Source + ".svg");
            if (!File.Exists(big)) throw new InvalidDataException($"line {r.Line}: no icon '{r.Source}' ({big})");
            int g = GlyphOf(big, $"line {r.Line} ({r.Source})");
            string small = Path.Combine(svgDir, "16", r.Source + ".svg");
            int s = File.Exists(small) ? GlyphOf(small, $"line {r.Line} ({r.Source}, 16 px)") : 0;
            named.Add((r.Name, g, s));
        }
        named.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        f.Names = named;
        return f;
    }

    // ---------------- one SVG to one glyph ----------------

    private readonly record struct Pt(double X, double Y);

    /// <summary>An affine transform: x' = a·x + c·y + e, y' = b·x + d·y + f.</summary>
    private readonly record struct Affine(double A, double B, double C, double D, double E, double F)
    {
        public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);
        public Pt Apply(Pt p) => new(A * p.X + C * p.Y + E, B * p.X + D * p.Y + F);
        /// <summary>This after <paramref name="inner"/>: apply inner first.</summary>
        public Affine Then(Affine inner) => new(
            A * inner.A + C * inner.B, B * inner.A + D * inner.B,
            A * inner.C + C * inner.D, B * inner.C + D * inner.D,
            A * inner.E + C * inner.F + E, B * inner.E + D * inner.F + F);
    }

    /// <summary>A contour being built, in em units: on-curve points and quadratic controls.</summary>
    private sealed class Contour
    {
        public readonly List<(Pt P, bool On)> Pts = new();
    }

    private sealed class Sink
    {
        public readonly List<Contour> Done = new();
        private Contour? cur;
        private Pt last;
        public Affine M;

        public void Move(Pt p) { Close(); cur = new Contour(); last = M.Apply(p); cur.Pts.Add((last, true)); }
        public void Line(Pt p) { Need(); last = M.Apply(p); cur!.Pts.Add((last, true)); }
        public void Quad(Pt c, Pt p) { Need(); var q = M.Apply(c); last = M.Apply(p); cur!.Pts.Add((q, false)); cur.Pts.Add((last, true)); }
        public void Cubic(Pt c1, Pt c2, Pt p)
        {
            Need();
            var p0 = last;
            CubicToQuads(p0, M.Apply(c1), M.Apply(c2), M.Apply(p), cur!, 0);
            last = M.Apply(p);
        }
        public void Close() { if (cur != null && cur.Pts.Count > 0) Done.Add(cur); cur = null; }
        private void Need() { if (cur == null) throw new InvalidDataException("a path draws before its first moveto"); }
    }

    private static void CubicToQuads(Pt p0, Pt p1, Pt p2, Pt p3, Contour c, int depth)
    {
        double ex = p3.X - 3 * p2.X + 3 * p1.X - p0.X, ey = p3.Y - 3 * p2.Y + 3 * p1.Y - p0.Y;
        double err = Math.Sqrt(3) / 36 * Math.Sqrt(ex * ex + ey * ey);
        if (err <= Tolerance || depth >= 12)
        {
            var q = new Pt((3 * (p1.X + p2.X) - p0.X - p3.X) / 4, (3 * (p1.Y + p2.Y) - p0.Y - p3.Y) / 4);
            c.Pts.Add((q, false));
            c.Pts.Add((p3, true));
            return;
        }
        // de Casteljau at t = 1/2
        Pt M(Pt a, Pt b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        Pt a1 = M(p0, p1), b1 = M(p1, p2), c1 = M(p2, p3), a2 = M(a1, b1), b2 = M(b1, c1), mid = M(a2, b2);
        CubicToQuads(p0, a1, a2, mid, c, depth + 1);
        CubicToQuads(mid, b2, c1, p3, c, depth + 1);
    }

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "xmlns", "viewBox", "id", "d", "cx", "cy", "r", "x", "y", "width", "height", "rx", "ry",
        "transform", "fill", "opacity", "data-icon-path", "stroke-width", "fill-rule",
    };

    /// <summary>One SVG document to one glyph, square on the em.</summary>
    public static OGlyph Convert(string svg)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            IgnoreComments = true, IgnoreProcessingInstructions = true, IgnoreWhitespace = true,
        };
        var doc = new XmlDocument { XmlResolver = null };
        try
        {
            using var xr = XmlReader.Create(new StringReader(svg), settings);
            doc.Load(xr);
        }
        catch (XmlException ex) { throw new InvalidDataException($"not well-formed XML: {ex.Message}"); }

        var root = doc.DocumentElement!;
        if (root.LocalName != "svg") throw new InvalidDataException($"the root is <{root.LocalName}>, not <svg>");
        CheckAttrs(root);
        var vb = Numbers(root.GetAttribute("viewBox"));
        if (vb.Count != 4 || vb[0] != 0 || vb[1] != 0 || vb[2] <= 0 || vb[2] != vb[3])
            throw new InvalidDataException("the viewBox is not a square at the origin");
        double size = vb[2], scale = XfntOutline.Em / size;
        // y down to y up, the viewBox onto the em
        var view = new Affine(scale, 0, 0, -scale, 0, XfntOutline.Em);

        var sink = new Sink();
        foreach (XmlNode n in root.ChildNodes) Walk(n, view, sink);
        sink.Close();
        return ToGlyph(sink.Done);
    }

    private static void CheckAttrs(XmlElement e)
    {
        foreach (XmlAttribute a in e.Attributes)
        {
            string n = a.Name;
            if (n.StartsWith("xmlns:", StringComparison.Ordinal) || !Allowed.Contains(n))
                throw new InvalidDataException($"<{e.LocalName}> has '{n}', which the converter does not read");
            if (n == "stroke-width" && a.Value != "0") throw new InvalidDataException("a stroke (expand it to a fill first)");
            if (n == "fill-rule" && a.Value != "nonzero") throw new InvalidDataException($"fill-rule {a.Value} (only nonzero)");
            if (n == "fill" && a.Value != "none") throw new InvalidDataException($"fill '{a.Value}' (a symbolic icon has one colour)");
            if (n == "opacity" && a.Value != "0") throw new InvalidDataException($"opacity {a.Value} (only 0, hidden)");
        }
    }

    private static bool Hidden(XmlElement e)
        => e.GetAttribute("fill") == "none" || e.GetAttribute("opacity") == "0"
        || e.GetAttribute("data-icon-path") == "inner-path";

    private static void Walk(XmlNode n, Affine m, Sink sink)
    {
        if (n is not XmlElement e)
        {
            if (n.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                throw new InvalidDataException("text inside the SVG");
            return;
        }
        if (e.LocalName is "title" or "desc") return;
        CheckAttrs(e);
        if (Hidden(e)) return;
        if (e.HasAttribute("transform")) m = m.Then(Transform(e.GetAttribute("transform")));
        sink.M = m;
        switch (e.LocalName)
        {
            case "g":
                foreach (XmlNode c in e.ChildNodes) Walk(c, m, sink);
                break;
            case "path":
                PathData(e.GetAttribute("d"), sink);
                break;
            case "circle":
            {
                double cx = Num(e, "cx"), cy = Num(e, "cy"), r = Num(e, "r", req: true);
                if (r <= 0) throw new InvalidDataException("a circle's radius is not positive");
                Ellipse(cx, cy, r, r, sink);
                break;
            }
            case "rect":
                Rect(Num(e, "x"), Num(e, "y"), Num(e, "width", req: true), Num(e, "height", req: true),
                     e.HasAttribute("rx") ? Num(e, "rx") : -1, e.HasAttribute("ry") ? Num(e, "ry") : -1, sink);
                break;
            default:
                throw new InvalidDataException($"<{e.LocalName}> is not part of the subset");
        }
        if (e.LocalName != "g") sink.Close();
    }

    private static double Num(XmlElement e, string attr, bool req = false)
    {
        if (!e.HasAttribute(attr))
        {
            if (req) throw new InvalidDataException($"<{e.LocalName}> has no {attr}");
            return 0;
        }
        var v = Numbers(e.GetAttribute(attr));
        if (v.Count != 1) throw new InvalidDataException($"<{e.LocalName}> {attr} is not a number");
        return v[0];
    }

    // ---------------- shapes ----------------

    private const double Kappa = 0.5522847498307936;   // 4/3·(√2 − 1): a quarter circle as a cubic

    private static void Ellipse(double cx, double cy, double rx, double ry, Sink s)
    {
        double kx = rx * Kappa, ky = ry * Kappa;
        s.Move(new(cx + rx, cy));
        s.Cubic(new(cx + rx, cy + ky), new(cx + kx, cy + ry), new(cx, cy + ry));
        s.Cubic(new(cx - kx, cy + ry), new(cx - rx, cy + ky), new(cx - rx, cy));
        s.Cubic(new(cx - rx, cy - ky), new(cx - kx, cy - ry), new(cx, cy - ry));
        s.Cubic(new(cx + kx, cy - ry), new(cx + rx, cy - ky), new(cx + rx, cy));
        s.Close();
    }

    private static void Rect(double x, double y, double w, double h, double rx, double ry, Sink s)
    {
        if (w <= 0 || h <= 0) throw new InvalidDataException("a rect with no area");
        if (rx < 0 && ry < 0) rx = ry = 0;
        else if (rx < 0) rx = ry;
        else if (ry < 0) ry = rx;
        rx = Math.Min(rx, w / 2); ry = Math.Min(ry, h / 2);
        if (rx == 0 || ry == 0)
        {
            s.Move(new(x, y)); s.Line(new(x + w, y)); s.Line(new(x + w, y + h)); s.Line(new(x, y + h));
            s.Close();
            return;
        }
        double kx = rx * Kappa, ky = ry * Kappa;
        s.Move(new(x + rx, y));
        s.Line(new(x + w - rx, y));
        s.Cubic(new(x + w - rx + kx, y), new(x + w, y + ry - ky), new(x + w, y + ry));
        s.Line(new(x + w, y + h - ry));
        s.Cubic(new(x + w, y + h - ry + ky), new(x + w - rx + kx, y + h), new(x + w - rx, y + h));
        s.Line(new(x + rx, y + h));
        s.Cubic(new(x + rx - kx, y + h), new(x, y + h - ry + ky), new(x, y + h - ry));
        s.Line(new(x, y + ry));
        s.Cubic(new(x, y + ry - ky), new(x + rx - kx, y), new(x + rx, y));
        s.Close();
    }

    // ---------------- transforms ----------------

    private static Affine Transform(string t)
    {
        var m = Affine.Identity;
        int i = 0;
        while (true)
        {
            while (i < t.Length && (char.IsWhiteSpace(t[i]) || t[i] == ',')) i++;
            if (i >= t.Length) return m;
            int open = t.IndexOf('(', i), close = open < 0 ? -1 : t.IndexOf(')', open);
            if (open < 0 || close < 0) throw new InvalidDataException($"transform '{t}' is malformed");
            string fn = t[i..open].Trim();
            var a = Numbers(t[(open + 1)..close]);
            Affine one = fn switch
            {
                "matrix" when a.Count == 6 => new Affine(a[0], a[1], a[2], a[3], a[4], a[5]),
                "translate" when a.Count is 1 or 2 => new Affine(1, 0, 0, 1, a[0], a.Count == 2 ? a[1] : 0),
                "scale" when a.Count is 1 or 2 => new Affine(a[0], 0, 0, a.Count == 2 ? a[1] : a[0], 0, 0),
                "rotate" when a.Count is 1 or 3 => Rotate(a[0], a.Count == 3 ? a[1] : 0, a.Count == 3 ? a[2] : 0),
                _ => throw new InvalidDataException($"transform '{fn}' with {a.Count} numbers is not part of the subset"),
            };
            m = m.Then(one);
            i = close + 1;
        }
    }

    private static Affine Rotate(double deg, double cx, double cy)
    {
        double r = deg * Math.PI / 180, cos = Math.Cos(r), sin = Math.Sin(r);
        // translate(cx, cy) rotate translate(-cx, -cy)
        return new Affine(cos, sin, -sin, cos, cx - cos * cx + sin * cy, cy - sin * cx - cos * cy);
    }

    // ---------------- path data ----------------

    private static void PathData(string d, Sink s)
    {
        var p = new PathLexer(d);
        Pt cur = default, start = default, lastCtl = default;
        char prev = ' ';
        char cmd = ' ';
        while (true)
        {
            p.SkipSpace();
            if (p.AtEnd) break;
            if (p.PeekCommand(out char c)) { cmd = c; p.Advance(); }
            else if (cmd == ' ') throw new InvalidDataException("path data does not start with a command");
            else if (cmd is 'Z' or 'z') throw new InvalidDataException("numbers after a closepath");
            bool rel = char.IsLower(cmd);
            Pt Rel(double x, double y) => rel ? new(cur.X + x, cur.Y + y) : new(x, y);
            switch (char.ToUpperInvariant(cmd))
            {
                case 'M':
                    cur = Rel(p.Num(), p.Num()); start = cur;
                    s.Move(cur);
                    cmd = rel ? 'l' : 'L';      // further pairs are linetos
                    prev = 'M';
                    continue;
                case 'L': cur = Rel(p.Num(), p.Num()); s.Line(cur); break;
                case 'H': { double x = p.Num(); cur = new(rel ? cur.X + x : x, cur.Y); s.Line(cur); break; }
                case 'V': { double y = p.Num(); cur = new(cur.X, rel ? cur.Y + y : y); s.Line(cur); break; }
                case 'C':
                {
                    Pt c1 = Rel(p.Num(), p.Num()), c2 = Rel(p.Num(), p.Num()), e = Rel(p.Num(), p.Num());
                    s.Cubic(c1, c2, e); lastCtl = c2; cur = e; break;
                }
                case 'S':
                {
                    Pt c1 = prev is 'C' or 'S' ? new(2 * cur.X - lastCtl.X, 2 * cur.Y - lastCtl.Y) : cur;
                    Pt c2 = Rel(p.Num(), p.Num()), e = Rel(p.Num(), p.Num());
                    s.Cubic(c1, c2, e); lastCtl = c2; cur = e; break;
                }
                case 'Q':
                {
                    Pt c1 = Rel(p.Num(), p.Num()), e = Rel(p.Num(), p.Num());
                    s.Quad(c1, e); lastCtl = c1; cur = e; break;
                }
                case 'T':
                {
                    Pt c1 = prev is 'Q' or 'T' ? new(2 * cur.X - lastCtl.X, 2 * cur.Y - lastCtl.Y) : cur;
                    Pt e = Rel(p.Num(), p.Num());
                    s.Quad(c1, e); lastCtl = c1; cur = e; break;
                }
                case 'A':
                {
                    double rx = p.Num(), ry = p.Num(), rot = p.Num();
                    bool large = p.Flag(), sweep = p.Flag();
                    Pt e = Rel(p.Num(), p.Num());
                    Arc(cur, rx, ry, rot, large, sweep, e, s);
                    cur = e; break;
                }
                case 'Z':
                    s.Close();
                    cur = start;
                    // a drawing command after Z starts a new subpath at the start point
                    s.Move(cur);
                    prev = 'Z';
                    cmd = ' ';
                    continue;
                default:
                    throw new InvalidDataException($"path command '{cmd}'");
            }
            prev = char.ToUpperInvariant(cmd);
        }
        s.Close();
    }

    /// <summary>SVG's endpoint arc (SVG 1.1 F.6.5 and F.6.6) as cubics of at most a quarter turn.</summary>
    private static void Arc(Pt p0, double rx, double ry, double rotDeg, bool large, bool sweep, Pt p1, Sink s)
    {
        if (p0 == p1) return;
        rx = Math.Abs(rx); ry = Math.Abs(ry);
        if (rx == 0 || ry == 0) { s.Line(p1); return; }
        double phi = rotDeg * Math.PI / 180, cos = Math.Cos(phi), sin = Math.Sin(phi);
        double dx = (p0.X - p1.X) / 2, dy = (p0.Y - p1.Y) / 2;
        double x1 = cos * dx + sin * dy, y1 = -sin * dx + cos * dy;
        double lambda = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
        if (lambda > 1) { double k = Math.Sqrt(lambda); rx *= k; ry *= k; }
        double num = rx * rx * ry * ry - rx * rx * y1 * y1 - ry * ry * x1 * x1;
        double den = rx * rx * y1 * y1 + ry * ry * x1 * x1;
        double co = Math.Sqrt(Math.Max(0, num / den)) * (large == sweep ? -1 : 1);
        double cx1 = co * rx * y1 / ry, cy1 = -co * ry * x1 / rx;
        double cx = cos * cx1 - sin * cy1 + (p0.X + p1.X) / 2, cy = sin * cx1 + cos * cy1 + (p0.Y + p1.Y) / 2;
        double Angle(double ux, double uy, double vx, double vy)
        {
            double a = Math.Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
            return a;
        }
        double t1 = Angle(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry);
        double dt = Angle((x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry);
        if (!sweep && dt > 0) dt -= 2 * Math.PI;
        else if (sweep && dt < 0) dt += 2 * Math.PI;
        int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(dt) / (Math.PI / 2) - 1e-9));
        double step = dt / n, k4 = 4.0 / 3 * Math.Tan(step / 4);
        Pt On(double t) => new(cx + rx * Math.Cos(t) * cos - ry * Math.Sin(t) * sin,
                               cy + rx * Math.Cos(t) * sin + ry * Math.Sin(t) * cos);
        Pt D(double t) => new(-rx * Math.Sin(t) * cos - ry * Math.Cos(t) * sin,
                              -rx * Math.Sin(t) * sin + ry * Math.Cos(t) * cos);
        double ta = t1;
        for (int i = 0; i < n; i++)
        {
            double tb = ta + step;
            Pt a = On(ta), b = i == n - 1 ? p1 : On(tb), da = D(ta), db = D(tb);
            s.Cubic(new(a.X + k4 * da.X, a.Y + k4 * da.Y), new(b.X - k4 * db.X, b.Y - k4 * db.Y), b);
            ta = tb;
        }
    }

    private sealed class PathLexer
    {
        private readonly string d;
        private int i;
        public PathLexer(string d) { this.d = d; }
        public bool AtEnd => i >= d.Length;
        public void SkipSpace() { while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++; }
        public bool PeekCommand(out char c)
        {
            c = i < d.Length ? d[i] : ' ';
            return "MmLlHhVvCcSsQqTtAaZz".IndexOf(c) >= 0;
        }
        public void Advance() => i++;
        public bool Flag()
        {
            SkipSpace();
            if (i >= d.Length || d[i] is not ('0' or '1')) throw new InvalidDataException("an arc flag is not 0 or 1");
            return d[i++] == '1';
        }
        public double Num()
        {
            SkipSpace();
            int s = i;
            if (i < d.Length && d[i] is '+' or '-') i++;
            bool digits = false, dot = false;
            while (i < d.Length)
            {
                char c = d[i];
                if (c is >= '0' and <= '9') { digits = true; i++; }
                else if (c == '.' && !dot) { dot = true; i++; }
                else break;
            }
            if (digits && i < d.Length && d[i] is 'e' or 'E')
            {
                int save = i++;
                if (i < d.Length && d[i] is '+' or '-') i++;
                int ds = i;
                while (i < d.Length && d[i] is >= '0' and <= '9') i++;
                if (i == ds) i = save;
            }
            if (!digits) throw new InvalidDataException($"path data: a number expected at {s}");
            return double.Parse(d.AsSpan(s, i - s), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }

    private static List<double> Numbers(string s)
    {
        var r = new List<double>();
        var lx = new PathLexer(s);
        while (true)
        {
            lx.SkipSpace();
            if (lx.AtEnd) return r;
            r.Add(lx.Num());
        }
    }

    // ---------------- rounding to the em ----------------

    private static short Round(double v)
    {
        double r = Math.Round(v, MidpointRounding.AwayFromZero);
        if (r < -XfntOutline.Limit || r > XfntOutline.Limit) throw new InvalidDataException("a point beyond ±4 em");
        return (short)r;
    }

    private static OGlyph ToGlyph(List<Contour> contours)
    {
        var g = new OGlyph { Advance = XfntOutline.Em };
        foreach (var c in contours)
        {
            var pts = new List<OPoint>();
            foreach (var (p, on) in c.Pts)
            {
                var q = new OPoint(Round(p.X), Round(p.Y), on);
                if (on && pts.Count > 0)
                {
                    var last = pts[^1];
                    // a line to where it is drawn from
                    if (last.OnCurve && last.X == q.X && last.Y == q.Y) continue;
                    // a quadratic whose control rounds onto an end is a line
                    if (!last.OnCurve && ((last.X == q.X && last.Y == q.Y) || (pts.Count >= 2 && pts[^2].X == last.X && pts[^2].Y == last.Y)))
                    {
                        pts.RemoveAt(pts.Count - 1);
                        var l2 = pts[^1];
                        if (l2.X == q.X && l2.Y == q.Y) continue;
                    }
                }
                pts.Add(q);
            }
            // the contour closes itself: drop a last point on the first
            if (pts.Count > 1 && pts[^1].OnCurve && pts[^1].X == pts[0].X && pts[^1].Y == pts[0].Y) pts.RemoveAt(pts.Count - 1);
            // a control point between the last on-curve point and the first that equals either is a line
            if (pts.Count > 1 && !pts[^1].OnCurve
                && ((pts[^1].X == pts[0].X && pts[^1].Y == pts[0].Y) || (pts[^2].X == pts[^1].X && pts[^2].Y == pts[^1].Y)))
                pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 2 || Area2(pts) == 0) continue;   // draws nothing
            g.Contours.Add(pts);
        }
        if (g.Contours.Count > XfntOutline.MaxContoursPerGlyph) throw new InvalidDataException("too many contours");
        XfntOutline.Box(g);
        return g;
    }

    /// <summary>Twice the polygon's signed area through every point, controls included: zero draws nothing.</summary>
    private static long Area2(List<OPoint> pts)
    {
        long a = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i]; var q = pts[(i + 1) % pts.Count];
            a += (long)p.X * q.Y - (long)q.X * p.Y;
        }
        return a;
    }
}
