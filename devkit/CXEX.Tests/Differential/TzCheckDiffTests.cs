// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Build.Time;
using CXEX.Tests.Unit;
using Xunit;

namespace CXEX.Tests.Differential;

/// <summary>
/// os/std/tzone.xfxn, the X library's time zones, against the DevKit's reader
/// (devkit/CXEX.Build/Time/Xtz.cs), roadmap 2.8c5e2: os/xc/tzcheck.xfxn and
/// `cxk tz check` list every zone `cxk tz build` wrote - the type and local
/// time either side of each transition and tail moment, and twice a year from
/// 1800 to 2200 - and every link, byte for byte; and the X reader refuses
/// each broken file of TzTests for the reason the DevKit's gives.
/// </summary>
[Trait(Categories.Key, Categories.Differential)]
public class TzCheckDiffTests
{
    [Fact]
    public void The_X_library_reads_every_zone_and_link_as_the_DevKit_does_and_refuses_what_it_refuses()
    {
        string repo = Requires.Repo();
        string cxk = Requires.Cxk();
        Requires.Toolchain();
        Requires.Linux();

        string? osDir = HostBuild.FindOsDir(repo, "tzcheck");
        Assert.SkipWhen(osDir is null, "no CXOS checkout with os/xc/tzcheck.xfxn was found. Set CXK_ROOT to the repository root.");

        using var work = new HostBuild.Workspace("tzcheck");
        string exe = HostBuild.BuildDumpProgram(cxk, repo, osDir!, "tzcheck", work.Path);
        string root = Path.Combine(work.Path, "zones");
        string list = Path.Combine(work.Path, "zones.list");
        var b = HostBuild.Run(cxk, new[] { "tz", "build", Path.Combine(repo, "vendor", "tzdata"), "-o", root, "--list", list }, repo);
        Assert.True(b.ExitCode == 0, $"cxk tz build failed:\n{b.All}");
        var names = File.ReadAllLines(list).Where(l => l.Length > 0).ToArray();
        Assert.Equal(344, names.Length);

        // every zone
        var x = HostBuild.Run(exe, new[] { root }.Concat(names), repo);
        var c = HostBuild.Run(cxk, new[] { "tz", "check", root }.Concat(names), repo);
        Assert.True(c.ExitCode == 0, $"cxk tz check failed:\n{c.StdErr}");
        string xs = x.StdOut;
        if (TestEnv.Sabotage) xs = "sabotage\n" + xs;
        AssertSame("zones", c.StdOut, xs, x);
        Assert.True(c.StdOut.Split('\n').Length > 340_000, "the listing is too short to be every zone's");   // 349430 lines for 2026f

        // every link, and a name that is none
        var links = Xtzl.Read(File.ReadAllBytes(Path.Combine(root, "links.xtzl"))).Select(l => l.Name).Append("No/Such").ToArray();
        var xl = HostBuild.Run(exe, new[] { root, "--links" }.Concat(links), repo);
        var cl = HostBuild.Run(cxk, new[] { "tz", "check", root, "--links" }.Concat(links), repo);
        AssertSame("links", cl.StdOut, xl.StdOut, xl);
        Assert.Contains("link US/Eastern -> America/New_York\n", xl.StdOut);
        Assert.Contains("zone No/Such refused: no such link\n", xl.StdOut);

        // each broken file refused for the DevKit's reason
        string good = Path.Combine(root, "America", "New_York.xtz");
        int k = 0;
        foreach (var row in TzTests.Breaks())
        {
            string why = (string)row[0];
            var breakIt = (Func<byte[], byte[]>)row[1];
            string r = Path.Combine(work.Path, "broken", (k++).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(Path.Combine(r, "America"));
            File.WriteAllBytes(Path.Combine(r, "America", "New_York.xtz"), breakIt(File.ReadAllBytes(good)));
            var xb = HostBuild.Run(exe, new[] { r, "America/New_York" }, repo);
            Assert.True(xb.StdOut == $"zone America/New_York refused: {why}\n",
                $"broken file {k - 1}: the DevKit refuses it with \"{why}\", the X library said:\n{xb.All[..Math.Min(xb.All.Length, 400)]}");
        }
        Assert.True(k > 30, "too few broken files");
    }

    private static void AssertSame(string what, string want, string got, ProcResult x)
    {
        if (want == got) return;
        var a = want.Split('\n');
        var g = got.Split('\n');
        int i = 0;
        while (i < a.Length && i < g.Length && a[i] == g[i]) i++;
        Assert.Fail($"{what}: line {i + 1} differs:\n  cxk:     {(i < a.Length ? a[i] : "(end)")}\n  tzcheck: {(i < g.Length ? g[i] : "(end)")}\n" +
                    $"tzcheck exit {x.ExitCode}, stderr: {x.StdErr[..Math.Min(x.StdErr.Length, 400)]}");
    }
}
