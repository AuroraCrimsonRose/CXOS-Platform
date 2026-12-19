// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace CXEX.Build.Time;

/// <summary>
/// The hours each zone's region shows the time of day in (roadmap 2.8c5e3b2):
/// CLDR's preferred hour cycle per region (vendor/cldr/timeData.json, UTS #35
/// "Time Data": h and K are 12-hour, H and k 24-hour) for the first country
/// zone1970.tab lists for the zone (the one of its most populous city), else
/// the world's (001), as ICU falls back for a region CLDR does not list.
/// Written as /System/Zones/hours.tab, which std/zones.xfxn's tz_hours reads:
/// comment lines starting '#', then "*", TAB, the world's hours, then one
/// line per zone, "name", TAB, 12 or 24, sorted by name, each ending LF.
/// </summary>
public static class TzHours
{
    /// <summary>The largest hours.tab the X reader takes (ZN_HOURS_MAX).</summary>
    public const int FileMax = 8192;

    /// <summary>timeData.json read: each region's hours, the world's, and CLDR's version.</summary>
    public sealed record Data(Dictionary<string, int> Regions, int World, string Version);

    /// <summary>12 or 24 for a preferred hour-cycle letter, else why not.</summary>
    public static int Cycle(string preferred, string region) => preferred switch
    {
        "h" or "K" => 12,
        "H" or "k" => 24,
        _ => throw new InvalidDataException($"timeData.json: {region} prefers \"{preferred}\", not one of h H K k"),
    };

    /// <summary>timeData.json's regions (two capital letters) and the world (001);
    /// locale-qualified keys (en-001, fr-CA) are not a region's and are passed over.</summary>
    public static Data ReadTimeData(string json)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException ex) { throw new InvalidDataException($"timeData.json: not JSON ({ex.Message})"); }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("supplemental", out var sup) || sup.ValueKind != JsonValueKind.Object
            || !sup.TryGetProperty("timeData", out var td) || td.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("timeData.json: no supplemental.timeData");
        string version = "?";
        if (sup.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.Object
            && ver.TryGetProperty("_cldrVersion", out var cv) && cv.ValueKind == JsonValueKind.String)
            version = cv.GetString()!;
        var regions = new Dictionary<string, int>(StringComparer.Ordinal);
        int world = 0;
        foreach (var p in td.EnumerateObject())
        {
            bool region = p.Name.Length == 2 && p.Name.All(c => c >= 'A' && c <= 'Z');
            if (!region && p.Name != "001") continue;
            if (p.Value.ValueKind != JsonValueKind.Object || !p.Value.TryGetProperty("_preferred", out var pref)
                || pref.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"timeData.json: {p.Name} has no _preferred");
            int h = Cycle(pref.GetString()!, p.Name);
            if (p.Name == "001") world = h;
            else regions[p.Name] = h;
        }
        if (world == 0) throw new InvalidDataException("timeData.json: no hours for the world (001)");
        return new Data(regions, world, version);
    }

    /// <summary>zone1970.tab's zones and the first country each names, in its order.</summary>
    public static List<(string Zone, string Country)> ReadZoneTab(string text)
    {
        var zones = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int n = 0;
        foreach (string raw in text.Split('\n'))
        {
            n++;
            string line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            string[] f = line.Split('\t');
            if (f.Length < 3 || f.Length > 4)
                throw new InvalidDataException($"zone1970.tab:{n}: {f.Length} columns, not 3 or 4");
            string country = f[0].Split(',')[0];
            if (country.Length != 2 || !country.All(c => c >= 'A' && c <= 'Z'))
                throw new InvalidDataException($"zone1970.tab:{n}: \"{f[0]}\" does not start with a country's code");
            if (!Xtz.ValidName(f[2]))
                throw new InvalidDataException($"zone1970.tab:{n}: \"{f[2]}\" is not a zone's name");
            if (!seen.Add(f[2]))
                throw new InvalidDataException($"zone1970.tab:{n}: {f[2]} listed twice");
            zones.Add((f[2], country));
        }
        if (zones.Count == 0) throw new InvalidDataException("zone1970.tab: no zones");
        return zones;
    }

    /// <summary>Each zone's hours, sorted by name.</summary>
    public static List<(string Zone, int Hours)> Join(Data d, List<(string Zone, string Country)> zones) =>
        zones.Select(z => (z.Zone, d.Regions.TryGetValue(z.Country, out int h) ? h : d.World))
             .OrderBy(z => z.Zone, StringComparer.Ordinal).ToList();

    /// <summary>hours.tab's bytes, refused past FileMax.</summary>
    public static byte[] Write(Data d, List<(string Zone, int Hours)> joined)
    {
        var sb = new StringBuilder();
        sb.Append("# The hours each zone's region shows the time of day in, 12 or 24:\n");
        sb.Append($"# CLDR {d.Version}'s preferred hours (timeData.json, Unicode License v3,\n");
        sb.Append("# /System/Licenses/CLDR.txt) for the first country zone1970.tab names\n");
        sb.Append("# for the zone. \"*\" is every other zone's, CLDR's world (001).\n");
        sb.Append("# Written by cxk tz build.\n");
        sb.Append($"*\t{d.World}\n");
        foreach (var (zone, hours) in joined) sb.Append($"{zone}\t{hours}\n");
        byte[] b = Encoding.ASCII.GetBytes(sb.ToString());
        if (b.Length > FileMax) throw new InvalidDataException($"hours.tab: {b.Length} bytes, past {FileMax}");
        return b;
    }

    /// <summary>A written hours.tab read back as the X reader reads it: each
    /// zone's hours and the world's, or why it is refused: what the X reader
    /// (tz_hours_parse) refuses, it refuses.</summary>
    public static (Dictionary<string, int> Zones, int World) Read(byte[] b)
    {
        if (b.Length > FileMax) throw new InvalidDataException("too long");
        var zones = new Dictionary<string, int>(StringComparer.Ordinal);
        int world = 0, at = 0;
        while (at < b.Length)
        {
            int end = Array.IndexOf(b, (byte)'\n', at);
            if (end < 0) throw new InvalidDataException("a line with no end");
            string line = Encoding.ASCII.GetString(b, at, end - at);
            at = end + 1;
            if (line.Length > 0 && line[0] == '#') continue;
            int tab = line.IndexOf('\t');
            if (tab <= 0) throw new InvalidDataException("a line with no tab");
            string name = line[..tab], v = line[(tab + 1)..];
            if (v != "12" && v != "24") throw new InvalidDataException("hours not 12 or 24");
            if (world == 0)
            {
                if (name != "*") throw new InvalidDataException("no world's hours first");
                world = int.Parse(v);
                continue;
            }
            if (!Xtz.ValidName(name)) throw new InvalidDataException("not a zone's name");
            zones[name] = int.Parse(v);
        }
        if (world == 0) throw new InvalidDataException("no world's hours first");
        return (zones, world);
    }
}
