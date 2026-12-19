// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CXEX.Build.Time;
using CXEX.Core.Utilities;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The tz compiler and the XTZ format (roadmap 2.8c5e2) on any host: known
/// moments of the 2026f database, every refusal of the reader, the links.
/// The whole database against zic and zdump is TzZdumpDiffTests (container).
/// </summary>
public class TzTests
{
    private static readonly Lazy<TzSource> Source = new(() => TzSource.LoadDirectory(Path.Combine(Requires.Repo(), "vendor", "tzdata")));

    private static XtzZone Zone(string name)
    {
        var src = Source.Value;
        return TzCompiler.Compile(src.Zones.Single(z => z.Name == name), src);
    }

    private static long Utc(int y, int m, int d, int h = 0, int min = 0, int s = 0) =>
        Xtz.DaysFromCivil(y, m, d) * 86400 + h * 3600 + min * 60 + s;

    private static string At(XtzZone z, long t)
    {
        var ty = z.Types[Xtz.Lookup(z, t)];
        return $"{ty.UtOff} {(ty.IsDst ? 1 : 0)} {ty.Abbr}";
    }

    [Theory]
    // a wall-clock rule, the 2007 change, and the tail (second Sunday of March 2050)
    [InlineData("America/New_York", 2007, 3, 11, 6, 59, 59, "-18000 0 EST")]
    [InlineData("America/New_York", 2007, 3, 11, 7, 0, 0, "-14400 1 EDT")]
    [InlineData("America/New_York", 2006, 3, 12, 7, 0, 0, "-18000 0 EST")]
    // back at 02:00 summer time, the saving before the rule counted: 06:00 UTC
    [InlineData("America/New_York", 2026, 11, 1, 5, 59, 59, "-14400 1 EDT")]
    [InlineData("America/New_York", 2026, 11, 1, 6, 0, 0, "-18000 0 EST")]
    [InlineData("America/New_York", 2050, 3, 13, 6, 59, 59, "-18000 0 EST")]
    [InlineData("America/New_York", 2050, 3, 13, 7, 0, 0, "-14400 1 EDT")]
    // a UTC rule (the EU's, 01:00u on the last Sunday of March)
    [InlineData("Europe/Paris", 2026, 3, 29, 0, 59, 59, "3600 0 CET")]
    [InlineData("Europe/Paris", 2026, 3, 29, 1, 0, 0, "7200 1 CEST")]
    // a standard-time rule (02:00s on the first Sunday of April = 16:00 UTC the day before)
    [InlineData("Australia/Sydney", 2026, 4, 4, 15, 59, 59, "39600 1 AEDT")]
    [InlineData("Australia/Sydney", 2026, 4, 4, 16, 0, 0, "36000 0 AEST")]
    // a negative saving: Irish winter time is the summer-time flag's
    [InlineData("Europe/Dublin", 2026, 1, 15, 0, 0, 0, "0 1 GMT")]
    [InlineData("Europe/Dublin", 2026, 7, 1, 0, 0, 0, "3600 0 IST")]
    // half an hour of summer time, and %z abbreviations
    [InlineData("Australia/Lord_Howe", 2026, 1, 15, 0, 0, 0, "39600 1 +11")]
    [InlineData("Australia/Lord_Howe", 2026, 7, 1, 0, 0, 0, "37800 0 +1030")]
    // two hours of summer time
    [InlineData("Antarctica/Troll", 2026, 7, 1, 0, 0, 0, "7200 1 +02")]
    [InlineData("Antarctica/Troll", 2026, 1, 15, 0, 0, 0, "0 0 +00")]
    // a day skipped across the date line
    [InlineData("Pacific/Apia", 2011, 12, 30, 9, 59, 59, "-36000 1 -10")]
    [InlineData("Pacific/Apia", 2011, 12, 30, 10, 0, 0, "50400 1 +14")]
    // summer time ended for good, and a permanent "summer" offset as standard
    [InlineData("America/Sao_Paulo", 2018, 1, 15, 0, 0, 0, "-7200 1 -02")]
    [InlineData("America/Sao_Paulo", 2026, 1, 15, 0, 0, 0, "-10800 0 -03")]
    [InlineData("Europe/Moscow", 2012, 7, 1, 0, 0, 0, "14400 0 MSK")]
    [InlineData("Europe/London", 1970, 1, 1, 0, 0, 0, "3600 0 BST")]
    // fixed offsets
    [InlineData("Asia/Kolkata", 2026, 6, 1, 0, 0, 0, "19800 0 IST")]
    [InlineData("Etc/GMT+5", 2026, 6, 1, 0, 0, 0, "-18000 0 -05")]
    // before the first transition: local mean time
    [InlineData("Europe/Dublin", 1850, 1, 1, 0, 0, 0, "-1521 0 LMT")]
    public void A_known_moment_of_the_database_is_what_the_zone_gives(string zone, int y, int mo, int d, int h, int mi, int s, string want)
    {
        var z = Zone(zone);
        Assert.Equal(want, At(z, Utc(y, mo, d, h, mi, s)));
        // and the file says the same as the zone it was written from
        var back = Xtz.Read(Xtz.Write(z), zone);
        Assert.Equal(want, At(back, Utc(y, mo, d, h, mi, s)));
    }

    [Fact]
    public void Every_zone_compiles_and_reads_back_whole_with_its_changes()
    {
        var src = Source.Value;
        Assert.Equal(344, src.Zones.Count);
        long lo = Utc(1800, 1, 1), hi = Utc(2100, 1, 1);
        foreach (var tz in src.Zones)
        {
            var z = TzCompiler.Compile(tz, src);
            var back = Xtz.Read(Xtz.Write(z), tz.Name);
            Assert.Equal(Xtz.CheckListing(z), Xtz.CheckListing(back));
            Assert.Equal(Xtz.Changes(z, lo, hi), Xtz.Changes(back, lo, hi));
        }
    }

    [Fact]
    public void The_civil_calendar_round_trips_and_knows_its_weekdays()
    {
        for (long day = -800000; day <= 800000; day += 37)
        {
            var (y, m, d) = Xtz.CivilFromDays(day);
            Assert.Equal(day, Xtz.DaysFromCivil(y, m, d));
        }
        Assert.Equal(0, Xtz.DaysFromCivil(1970, 1, 1));
        Assert.Equal(4, Xtz.Weekday(0));                                // a Thursday
        Assert.Equal(0, Xtz.Weekday(Xtz.DaysFromCivil(2026, 3, 29)));   // a Sunday
        Assert.Equal(-719468, Xtz.DaysFromCivil(0, 3, 1));          // 0000-03-01, the algorithm's own epoch
        Assert.True(Xtz.IsLeap(2000) && !Xtz.IsLeap(1900) && Xtz.IsLeap(2024));
        Assert.Equal(Xtz.DaysFromCivil(2050, 3, 13), Xtz.DayOfRule(2050, 3, 1, 0, 8));   // Sun>=8
        Assert.Equal(Xtz.DaysFromCivil(2026, 2, 22), Xtz.DayOfRule(2026, 2, 3, 0, 0));   // lastSun of February
        Assert.Equal(Xtz.DaysFromCivil(2024, 2, 25), Xtz.DayOfRule(2024, 2, 3, 0, 0));
        Assert.Equal(Xtz.DaysFromCivil(2026, 3, 27), Xtz.DayOfRule(2026, 3, 2, 5, 30));  // Fri<=30
    }

    // ---- the reader refuses a file broken in any of its rules ----

    private static byte[] Good() => Xtz.Write(Zone("America/New_York"));

    public static IEnumerable<object[]> Breaks()
    {
        static object[] B(string why, Func<byte[], byte[]> f) => new object[] { why, f };
        int n = (int)MemoryPrimitives.ReadU32(Good(), 56);
        int nt = MemoryPrimitives.ReadU16(Good(), 60);
        int tp = Xtz.HeaderSize + n * 8, yp = tp + n, ap = yp + nt * 8;
        yield return B("shorter than its header", b => b[..100]);
        yield return B("not an XTZ file", b => { b[0] = (byte)'Y'; return b; });
        yield return B("a version this reader does not know", b => { b[4] = 2; return b; });
        yield return B("its size is not its length", b => b.Concat(new byte[1]).ToArray());
        yield return B("a reserved field is set", b => { b[6] |= 2; return b; });
        yield return B("a reserved field is set", b => { b[108] = 1; return b; });
        yield return B("no name", b => { b[8] = 0; return b; });
        yield return B("bytes after the name", b => { b[8 + 47] = (byte)'x'; return b; });
        yield return B("the name has a character a zone's may not", b => { b[8 + 7] = (byte)'.'; b[8 + 8] = (byte)'.'; b[8 + 9] = (byte)'/'; return b; });
        yield return B("it is another zone's", b => { b[8 + 8] = (byte)'n'; return b; });
        yield return B("a count past the reader's ceilings", b => { MemoryPrimitives.WriteU16(b, 60, 0); return b; });
        yield return B("a count past the reader's ceilings", b => { MemoryPrimitives.WriteU32(b, 56, Xtz.TransMax + 1); return b; });
        yield return B("its counts do not add up to its size", b => { MemoryPrimitives.WriteU16(b, 62, (ushort)(MemoryPrimitives.ReadU16(b, 62) + 1)); return b; });
        yield return B("a transition out of range", b => { BitConverter.TryWriteBytes(b.AsSpan(Xtz.HeaderSize, 8), -Xtz.AtMax - 1); return b; });
        yield return B("the transitions do not rise", b => { b.AsSpan(Xtz.HeaderSize, 8).CopyTo(b.AsSpan(Xtz.HeaderSize + 8, 8)); return b; });
        yield return B("a transition to no type", b => { b[tp + 3] = (byte)nt; return b; });
        yield return B("the names do not end in a NUL", b => { b[^1] = (byte)'X'; return b; });
        yield return B("an offset out of range", b => { MemoryPrimitives.WriteU32(b, yp, unchecked((uint)(-Xtz.UtOffMax - 1))); return b; });
        yield return B("a type neither summer nor standard", b => { b[yp + 4] = 2; return b; });
        yield return B("a reserved field is set", b => { b[yp + 7] = 1; return b; });
        yield return B("an abbreviation that does not start a name", b => { b[yp + 5] = 1; return b; });
        yield return B("an abbreviation that does not start a name", b => { b[yp + 5] = 255; return b; });
        yield return B("an abbreviation of a bad length", b => { b[ap + b[yp + 5]] = 0; return b; });
        yield return B("an abbreviation with a bad character", b => { b[ap + b[yp + 5]] = (byte)' '; return b; });
        yield return B("the tail's first year out of range", b => { MemoryPrimitives.WriteU32(b, 64, 1969); return b; });
        yield return B("the tail starts before the last transition", b => { MemoryPrimitives.WriteU32(b, 64, 2000); return b; });
        yield return B("the tail's offset out of range", b => { MemoryPrimitives.WriteU32(b, 68, Xtz.UtOffMax + 1); return b; });
        yield return B("a tail rule's field out of range", b => { b[72] = 13; return b; });
        yield return B("a tail rule's field out of range", b => { b[73] = 4; return b; });
        yield return B("a tail rule's day out of range", b => { b[75] = 32; return b; });
        yield return B("a tail rule's time out of range", b => { MemoryPrimitives.WriteU32(b, 76, 168 * 3600); return b; });
        yield return B("a reserved field is set", b => { b[82] = 1; return b; });
        yield return B("a tail rule's saving out of range", b => { MemoryPrimitives.WriteU32(b, 84, 25 * 3600); return b; });
        yield return B("a tail rule to no type", b => { b[81] = (byte)nt; return b; });
        yield return B("a tail rule's type is not its offset", b => { b[81] = 0; b[97] = 0; MemoryPrimitives.WriteU32(b, 84, 1); return b; });
        yield return B("a tail without its flag", b => { b[6] = 0; return b; });
    }

    [Theory]
    [MemberData(nameof(Breaks))]
    public void A_zone_file_broken_in_one_rule_is_refused_for_that_rule(string why, Func<byte[], byte[]> breakIt)
    {
        var good = Good();
        Xtz.Read(good, "America/New_York");
        var bad = breakIt((byte[])good.Clone());
        var ex = Assert.Throws<InvalidDataException>(() => Xtz.Read(bad, "America/New_York"));
        Assert.Equal(why, ex.Message);
    }

    // ---- links ----

    [Fact]
    public void Links_resolve_to_zones_and_their_table_reads_back_whole()
    {
        var links = TzCompiler.ResolveLinks(Source.Value);
        Assert.Equal(253, links.Count);
        Assert.Contains(("US/Eastern", "America/New_York"), links);
        Assert.Contains(("Asia/Calcutta", "Asia/Kolkata"), links);
        Assert.Contains(("Europe/Belfast", "Europe/London"), links);
        var zones = Source.Value.Zones.Select(z => z.Name).ToHashSet();
        Assert.All(links, l => Assert.Contains(l.Zone, zones));
        Assert.Equal(links, Xtzl.Read(Xtzl.Write(links)));
    }

    [Fact]
    public void A_links_table_out_of_order_or_running_past_its_end_is_refused()
    {
        var b = Xtzl.Write(new List<(string, string)> { ("A/b", "C/d"), ("A/c", "C/d") });
        var swapped = (byte[])b.Clone();
        swapped[Xtzl.HeaderSize + 2 + 2] = (byte)'z';      // "A/z" before "A/c"
        Assert.Equal("the names do not rise", Assert.Throws<InvalidDataException>(() => Xtzl.Read(swapped)).Message);
        var longer = (byte[])b.Clone();
        longer[Xtzl.HeaderSize] = 40;
        Assert.Equal("a record past its end", Assert.Throws<InvalidDataException>(() => Xtzl.Read(longer)).Message);
        var more = (byte[])b.Clone();
        MemoryPrimitives.WriteU16(more, 6, 1);
        Assert.Equal("bytes after the last record", Assert.Throws<InvalidDataException>(() => Xtzl.Read(more)).Message);
    }

    // ---- the source: what zic refuses, refused ----

    [Theory]
    [InlineData("Zone A/b 1:00 - X 2000\n", "ends with an UNTIL")]
    [InlineData("Zone A/b 1:00 Nope X%sT\n", "no rule named Nope")]
    [InlineData("Rule R 2001 only - Feb 29 0 1:00 S\nZone A/b 1:00 R X%sT\n", "not a leap year")]
    [InlineData("Rule R 2000 max - Mar lastSun 1:00 1:00 S\nZone A/b 1:00 R X%sT\n", "keeps 1 rules")]
    [InlineData("Zone A/b 1:00 - X%q\n", "not %s or %z")]
    [InlineData("Rule R 2000 only - Foo 1 0 1:00 S\n", "not a month")]
    [InlineData("Rule R 2000 only - Ma 1 0 1:00 S\n", "ambiguous month")]
    [InlineData("Rule R 2000 only - Apr 31 0 1:00 S\n", "has no day 31")]
    [InlineData("Zone A/../b 1:00 - X\n", "dot part")]
    [InlineData("Frob x\n", "not Rule, Zone or Link")]
    public void A_source_zic_would_refuse_is_refused(string text, string why)
    {
        var ex = Assert.ThrowsAny<FormatException>(() =>
        {
            var s = new TzSource();
            s.Parse(text, "test");
            foreach (var z in s.Zones) TzCompiler.Compile(z, s);
        });
        Assert.Contains(why, ex.Message);
    }

    // ---- the region's hours (2.8c5e3b2) ----

    private static readonly Lazy<(TzHours.Data Data, List<(string Zone, string Country)> Tab)> Hours = new(() => (
        TzHours.ReadTimeData(File.ReadAllText(Path.Combine(Requires.Repo(), "vendor", "cldr", "timeData.json"))),
        TzHours.ReadZoneTab(File.ReadAllText(Path.Combine(Requires.Repo(), "vendor", "tzdata", "zone1970.tab")))));

    [Fact]
    public void Each_zone_shows_its_first_countrys_hours_and_the_rest_the_worlds()
    {
        var (d, tab) = Hours.Value;
        Assert.Equal("49", d.Version);
        Assert.Equal(24, d.World);
        var joined = TzHours.Join(d, tab);
        Assert.Equal(312, joined.Count);
        Assert.Equal(joined.Select(z => z.Zone).OrderBy(n => n, StringComparer.Ordinal), joined.Select(z => z.Zone));
        var by = joined.ToDictionary(z => z.Zone, z => z.Hours);
        Assert.Equal(12, by["America/New_York"]);
        Assert.Equal(12, by["Asia/Kolkata"]);
        Assert.Equal(12, by["Australia/Sydney"]);
        Assert.Equal(24, by["Europe/London"]);
        Assert.Equal(24, by["Asia/Tokyo"]);           // JP prefers H
        Assert.Equal(24, by["Europe/Zurich"]);        // CH,DE,LI: Switzerland's
        Assert.Equal(24, by["Antarctica/Casey"]);     // AQ: CLDR has none, the world's
        Assert.Equal(145, joined.Count(z => z.Hours == 12));
        var (zones, world) = TzHours.Read(TzHours.Write(d, joined));
        Assert.Equal(24, world);
        Assert.Equal(by, zones);
    }

    [Theory]
    [InlineData("[]", "no supplemental.timeData")]
    [InlineData("{'supplemental':{'timeData':{'US':{'_preferred':'h'}}}}", "no hours for the world (001)")]
    [InlineData("{'supplemental':{'timeData':{'001':{'_preferred':'H'},'US':{'_preferred':'B'}}}}", "US prefers 'B'")]
    [InlineData("{'supplemental':{'timeData':{'001':{'_allowed':'H'}}}}", "001 has no _preferred")]
    [InlineData("{not json", "not JSON")]
    public void Time_data_cldr_does_not_write_is_refused(string json, string why) =>
        Assert.Contains(J(why), Assert.Throws<InvalidDataException>(() => TzHours.ReadTimeData(J(json))).Message);

    // ' a JSON string's quote
    private static string J(string s) => s.Replace('\'', '"');

    [Fact]
    public void Time_data_keys_that_are_a_locales_not_a_regions_are_passed_over()
    {
        var d = TzHours.ReadTimeData(J("{'supplemental':{'timeData':{'001':{'_preferred':'H'},'en-001':{'_preferred':'B'},'JP':{'_preferred':'K'}}}}"));
        Assert.Equal(12, d.Regions["JP"]);
        Assert.Single(d.Regions);
    }

    [Theory]
    [InlineData("US|+404251-0740023~", "2 columns")]
    [InlineData("us|+404251-0740023|America/New_York~", "does not start with a country")]
    [InlineData("US|+404251-0740023|America/../York~", "not a zone's name")]
    [InlineData("US|+1|A/b~CA|+2|A/b~", "A/b listed twice")]
    [InlineData("# nothing~", "no zones")]
    public void A_zone_table_line_out_of_form_is_refused(string text, string why) =>
        Assert.Contains(why, Assert.Throws<InvalidDataException>(() => TzHours.ReadZoneTab(Lines(text))).Message);

    [Theory]
    [InlineData("A/b|12~", "no world's hours first")]
    [InlineData("*|24~A/b|13~", "hours not 12 or 24")]
    [InlineData("*|24~A/b 12~", "a line with no tab")]
    [InlineData("*|24~A/b|12", "a line with no end")]
    [InlineData("*|24~../b|12~", "not a zone's name")]
    [InlineData("# only~", "no world's hours first")]
    public void An_hours_table_out_of_form_is_refused(string text, string why) =>
        Assert.Equal(why, Assert.Throws<InvalidDataException>(() => TzHours.Read(System.Text.Encoding.ASCII.GetBytes(Lines(text)))).Message);

    // "|" a tab, "~" a line's end
    private static string Lines(string s) => s.Replace('|', '\t').Replace('~', '\n');
}
