// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text.RegularExpressions;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The licences the image carries (roadmap 2.8c5a2b): <c>os/config/licences.tsv</c>
/// names each part written by others, its licence, and the text staged for
/// it in <c>/System/Licenses</c>; <c>THIRD-PARTY-NOTICES.md</c> is where a
/// part is declared. These hold the two to each other, so a part cannot be
/// vendored and shipped without its text, nor a text claim a licence the
/// notice does not give.
///
/// <para>A notice row ships when its "Where" cell names a path in the tree
/// (<c>vendor/</c> or <c>assets/</c>); a row naming something else, ZXing.Net
/// as a test's package reference, does not.</para>
/// </summary>
public class LicenceIndexTests
{
    sealed record Row(string Name, string Licence, string File, string Where, string Text, int Line);
    sealed record Notice(string Component, IReadOnlyList<string> Paths, IReadOnlyList<string> Licences);

    static readonly Regex Ticked = new("`([^`]+)`");

    static List<Row> Index(string repo)
    {
        var rows = new List<Row>();
        string[] lines = File.ReadAllLines(Path.Combine(repo, "os", "config", "licences.tsv"));
        for (int i = 0; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Length == 0 || l.StartsWith('#')) continue;
            string[] c = l.Split('\t');
            Assert.True(c.Length == 5, $"licences.tsv:{i + 1}: five columns, a tab between each, not {c.Length}");
            rows.Add(new Row(c[0], c[1], c[2], c[3], c[4], i + 1));
        }
        return rows;
    }

    // The inventory table: its rows, each with the paths its "Where" cell
    // names and the licences its "Licence" cell names.
    static List<Notice> Notices(string repo)
    {
        string[] lines = File.ReadAllLines(Path.Combine(repo, "THIRD-PARTY-NOTICES.md"));
        int at = Array.FindIndex(lines, l => l.Trim() == "## Current inventory");
        Assert.True(at >= 0, "THIRD-PARTY-NOTICES.md has no \"## Current inventory\" section");
        var notices = new List<Notice>();
        bool header = true;
        for (int i = at + 1; i < lines.Length && !lines[i].StartsWith("## "); i++)
        {
            string l = lines[i].Trim();
            if (!l.StartsWith('|')) { if (notices.Count > 0) break; continue; }
            if (header) { header = !l.StartsWith("|---"); continue; }
            string[] cells = l.Trim('|').Split('|');
            Assert.True(cells.Length == 4, $"THIRD-PARTY-NOTICES.md:{i + 1}: an inventory row has four cells, not {cells.Length}");
            var paths = Ticked.Matches(cells[1]).Select(m => m.Groups[1].Value)
                              .Where(p => p.StartsWith("vendor/") || p.StartsWith("assets/")).ToList();
            var licences = Ticked.Matches(cells[2]).Select(m => m.Groups[1].Value).ToList();
            notices.Add(new Notice(cells[0].Trim(), paths, licences));
        }
        Assert.NotEmpty(notices);
        return notices;
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_shipped_part_in_the_notice_has_a_row_with_its_licence()
    {
        string repo = Requires.Repo();
        var index = Index(repo);
        var shipped = Notices(repo).Where(n => n.Paths.Count > 0).ToList();
        Assert.NotEmpty(shipped);
        foreach (var n in shipped)
            foreach (string p in n.Paths)
            {
                var row = index.FirstOrDefault(r => r.Where == p);
                Assert.True(row is not null, $"THIRD-PARTY-NOTICES.md names {p} ({n.Component}), and licences.tsv has no row for it");
                Assert.True(n.Licences.Contains(row!.Licence),
                    $"licences.tsv:{row.Line}: {row.Licence} for {p}, which the notice gives as {string.Join(", ", n.Licences)}");
            }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_row_is_a_notice_s_and_its_text_is_there()
    {
        string repo = Requires.Repo();
        var notices = Notices(repo);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "index.tsv" };
        foreach (var r in Index(repo))
        {
            Assert.True(notices.Any(n => n.Paths.Contains(r.Where)),
                $"licences.tsv:{r.Line}: {r.Where} is no path THIRD-PARTY-NOTICES.md's inventory names");
            Assert.True(Regex.IsMatch(r.File, "^[A-Za-z0-9._-]{1,16}$"),
                $"licences.tsv:{r.Line}: \"{r.File}\" is not a name of 1 to 16 letters, digits, '.', '_' or '-' (System/Licenses/ and it stay within XSTG's 32 bytes)");
            Assert.True(files.Add(r.File), $"licences.tsv:{r.Line}: {r.File} is named twice");
            Assert.True(r.Name.Length > 0 && r.Licence.Length > 0, $"licences.tsv:{r.Line}: a row needs a name and a licence");
            // the text the part came with, or a notice of ours for a part that came with none
            Assert.True(r.Text.StartsWith(r.Where) || r.Text.StartsWith("os/config/licences/"),
                $"licences.tsv:{r.Line}: {r.Text} is neither under {r.Where} nor one of os/config/licences/");
            var fi = new FileInfo(Path.Combine(repo, r.Text));
            Assert.True(fi.Exists && fi.Length > 0, $"licences.tsv:{r.Line}: {r.Text} is not there, or empty");
        }
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Everything_vendored_is_under_a_row()
    {
        string repo = Requires.Repo();
        var index = Index(repo);
        string vendor = Path.Combine(repo, "vendor");
        int seen = 0;
        foreach (string f in Directory.EnumerateFiles(vendor, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(repo, f).Replace('\\', '/');
            Assert.True(index.Any(r => rel.StartsWith(r.Where)),
                $"{rel} is vendored, and no licences.tsv row covers it: give it its notice and its row");
            seen++;
        }
        Assert.True(seen > 0, "nothing under vendor/: the walk saw nothing to check");
    }
}
