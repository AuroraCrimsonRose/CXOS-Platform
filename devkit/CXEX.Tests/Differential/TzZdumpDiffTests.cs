// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CXEX.Build.Time;
using Xunit;

namespace CXEX.Tests.Differential;

/// <summary>
/// `cxk tz build`'s compiler (TzCompiler) against the reference one: the
/// host's zic compiles vendor/tzdata, its zdump lists every change of offset,
/// summer time or abbreviation from 1800 to 2100 in every zone, and each must
/// be the change our files give at the same second, no more and no fewer
/// (roadmap 2.8c5e2). The CI container has both (Ubuntu's libc-bin).
/// </summary>
[Trait(Categories.Key, Categories.Differential)]
public class TzZdumpDiffTests
{
    private static readonly Regex Row = new(
        @"^(\S+)\s+\w{3} (\w{3})\s+(\d+) (\d\d):(\d\d):(\d\d) (-?\d+) UTC? = .* (\S+) isdst=([01]) gmtoff=(-?\d+)$",
        RegexOptions.CultureInvariant);

    private static readonly string[] Mon = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

    private static string? Which(string tool)
    {
        foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (d.Length > 0 && File.Exists(Path.Combine(d, tool))) return Path.Combine(d, tool);
        foreach (string d in new[] { "/usr/sbin", "/usr/bin", "/sbin" })
            if (File.Exists(Path.Combine(d, tool))) return Path.Combine(d, tool);
        return null;
    }

    [Fact]
    public void Every_zones_changes_from_1800_to_2100_are_zdumps_of_zics_files()
    {
        string repo = Requires.Repo();
        Requires.Linux();
        string? zic = Which("zic"), zdump = Which("zdump");
        Assert.SkipWhen(zic is null || zdump is null, "needs the reference zic and zdump (the CI container has them).");

        string src = Path.Combine(repo, "vendor", "tzdata");
        var source = TzSource.LoadDirectory(src);
        using var work = new HostBuild.Workspace("tzzdump");
        var zr = HostBuild.Run(zic!, new[] { "-d", work.Path }.Concat(TzSource.DataFiles), src);
        Assert.True(zr.ExitCode == 0, $"zic failed:\n{zr.All}");

        var names = source.Zones.Select(z => z.Name).ToList();
        var dr = HostBuild.Run(zdump!, new[] { "-v", "-c", "1800,2100" }.Concat(names.Select(n => Path.Combine(work.Path, n))), work.Path);
        Assert.True(dr.ExitCode == 0, $"zdump failed:\n{dr.All[..Math.Min(dr.All.Length, 4000)]}");

        // zdump's changes, zone by zone: a row whose state differs from the row before
        var theirs = names.ToDictionary(n => n, _ => new List<string>());
        string? zone = null;
        string prevState = "";
        int rows = 0;
        foreach (string line in dr.StdOut.Split('\n'))
        {
            if (line.Length == 0 || line.EndsWith("= NULL", StringComparison.Ordinal)) continue;
            var m = Row.Match(line);
            Assert.True(m.Success, $"a zdump row this test cannot read: {line}");
            string n = Path.GetRelativePath(work.Path, m.Groups[1].Value).Replace('\\', '/');
            Assert.True(theirs.ContainsKey(n), $"zdump named a zone we did not ask for: {n}");
            int mon = Array.IndexOf(Mon, m.Groups[2].Value) + 1;
            Assert.True(mon > 0, line);
            long t = Xtz.DaysFromCivil(long.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture), mon, int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)) * 86400
                     + int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) * 3600
                     + int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) * 60
                     + int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture);
            string state = $"{m.Groups[10].Value} {m.Groups[9].Value} {m.Groups[8].Value}";
            if (n != zone) { zone = n; prevState = state; rows++; continue; }
            if (state != prevState) theirs[n].Add($"{t} {state}");
            prevState = state;
            rows++;
        }

        long lo = Xtz.DaysFromCivil(1800, 1, 1) * 86400, hi = Xtz.DaysFromCivil(2100, 1, 1) * 86400;
        var diffs = new StringBuilder();
        int bad = 0, changes = 0;
        bool planted = false;
        foreach (var z in source.Zones)
        {
            var x = TzCompiler.Compile(z, source);
            var ours = Xtz.Changes(x, lo, hi).Select(c => $"{c.At} {c.Type.UtOff} {(c.Type.IsDst ? 1 : 0)} {c.Type.Abbr}").ToList();
            if (TestEnv.Sabotage && !planted && ours.Count > 0) { ours[0] = "0 " + ours[0]; planted = true; }
            changes += ours.Count;
            var want = theirs[z.Name];
            if (ours.SequenceEqual(want)) continue;
            bad++;
            if (bad > 8) continue;
            int i = 0;
            while (i < ours.Count && i < want.Count && ours[i] == want[i]) i++;
            diffs.Append($"{z.Name}: change {i}: ours {(i < ours.Count ? ours[i] : "(none)")}, zdump {(i < want.Count ? want[i] : "(none)")} ({ours.Count} vs {want.Count})\n");
        }
        Assert.True(bad == 0, $"{bad} of {source.Zones.Count} zones differ from zdump:\n{diffs}");
        // and the comparison compared something: every zone, and the changes of the 2026f data whole
        Assert.Equal(344, source.Zones.Count);
        Assert.True(rows > 40000 && changes > 20000, $"{rows} zdump rows, {changes} changes: too few to be the whole database");
    }
}
