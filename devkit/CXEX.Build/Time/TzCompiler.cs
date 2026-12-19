// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.Linq;

namespace CXEX.Build.Time;

/// <summary>
/// A zone's source lines to its transitions, as the reference zic does it
/// (tzcode zic.c, outzone and writezone): era by era, each rule's moment in
/// UTC taken from the standard offset and the saving in force just before
/// it, the rules before an era's start only setting what is in force at it,
/// then the transitions sorted and those that change nothing or that the
/// wall clock would meet before the one ahead of them folded away. Explicit
/// transitions run through the horizon year (2037, or the last year a rule
/// of the zone's last line names); a zone whose last line keeps two rules
/// "max" carries them as the tail, which readers apply after it. The CI
/// container holds the result to zic and zdump (TzZdumpDiffTests).
/// </summary>
public static class TzCompiler
{
    public const int Horizon = 2037;

    private sealed class Types
    {
        public readonly List<XtzType> List = new();
        public int Add(int utoff, bool isDst, string abbr)
        {
            for (int i = 0; i < List.Count; i++)
                if (List[i].UtOff == utoff && List[i].IsDst == isDst && List[i].Abbr == abbr) return i;
            List.Add(new XtzType(utoff, isDst, abbr));
            return List.Count - 1;
        }
    }

    // zic's doabbr; null letters is zic's NULL ("%s" as written), Disable its disable_percent_s
    private const string Disable = "\0disable";

    private static string Abbr(TzEra era, string? letters, bool isDst, int save, string where)
    {
        string format = era.Format;
        int slash = format.IndexOf('/');
        if (slash >= 0) return isDst ? format[(slash + 1)..] : format[..slash];
        if (format.Contains("%z"))
            return format.Replace("%z", OffsetAbbr(era.StdOff + save, where));
        if (letters is null) letters = "%s";
        else if (ReferenceEquals(letters, Disable)) return "";
        return format.Replace("%s", letters);
    }

    /// <summary>%z: the offset as [+-]hh[mm[ss]], as zic writes it.</summary>
    public static string OffsetAbbr(int offset, string where)
    {
        char sign = '+';
        if (offset < 0) { offset = -offset; sign = '-'; }
        int s = offset % 60, m = offset / 60, h = m / 60;
        m %= 60;
        if (h >= 100) throw new FormatException($"{where}: %z offset magnitude exceeds 99:59:59");
        string r = $"{sign}{h:00}";
        if (m != 0 || s != 0)
        {
            r += $"{m:00}";
            if (s != 0) r += $"{s:00}";
        }
        return r;
    }

    /// <summary>zic's rpytime: the moment a rule names in a year, in seconds
    /// as if its clock were UTC.</summary>
    public static long RuleTime(TzWhen w, int year, string where)
    {
        long dn;
        switch (w.Kind)
        {
            case TzDayKind.Date:
                if (w.Month == 2 && w.Day == 29 && !Xtz.IsLeap(year))
                    throw new FormatException($"{where}: February 29 in {year}, not a leap year");
                dn = Xtz.DaysFromCivil(year, w.Month, w.Day);
                break;
            default:
                dn = Xtz.DayOfRule(year, w.Month, (byte)w.Kind, w.Weekday, w.Day);
                break;
        }
        return dn * 86400 + w.Seconds;
    }

    private struct At { public long Time; public int Type; }

    public static XtzZone Compile(TzZone zone, TzSource src)
    {
        var types = new Types();
        var ats = new List<At>();
        int defaultType = -1;
        long starttime = 0;
        bool startIsStd = false, startIsUt = false;
        int save = 0;
        XtzTail? tail = null;

        for (int i = 0; i < zone.Eras.Count; i++)
        {
            TzEra zp = zone.Eras[i];
            string where = zp.Where;
            save = 0;                                    // zic: a guess that may well be corrected later
            bool usestart = i > 0;
            bool useuntil = i < zone.Eras.Count - 1;
            int stdoff = zp.StdOff;
            string startbuf = "";
            int startoff = zp.StdOff;
            long untilLocal = useuntil ? RuleTime(zp.Until!, zp.UntilYear, where) : 0;

            if (zp.Rules is null)
            {
                save = zp.Save;
                startbuf = Abbr(zp, null, zp.IsDst, save, where);
                int type = types.Add(zp.StdOff + save, zp.IsDst, startbuf);
                if (usestart)
                {
                    ats.Add(new At { Time = starttime, Type = type });
                    usestart = false;
                }
                else defaultType = type;
            }
            else
            {
                if (!src.Rules.TryGetValue(zp.Rules, out var rules))
                    throw new FormatException($"{where}: no rule named {zp.Rules}");
                int minYear = rules.Min(r => r.From);
                if (minYear < -9999) minYear = -9999;
                int maxYear;
                if (useuntil) maxYear = zp.UntilYear;
                else
                {
                    maxYear = Horizon;
                    foreach (var r in rules)
                        maxYear = Math.Max(maxYear, r.To == TzSource.MaxYear ? r.From : r.To);
                    var maxRules = rules.Where(r => r.To == TzSource.MaxYear).ToList();
                    if (maxRules.Count == 2)
                    {
                        var tr = new XtzTailRule[2];
                        for (int k = 0; k < 2; k++)
                        {
                            var r = maxRules[k];
                            string ab = Abbr(zp, r.Letters, r.IsDst, r.Save, r.Where);
                            tr[k] = new XtzTailRule(r.When, r.Save, types.Add(zp.StdOff + r.Save, r.IsDst, ab));
                        }
                        tail = new XtzTail(maxYear + 1, zp.StdOff, tr[0], tr[1]);
                    }
                    else if (maxRules.Count != 0)
                        throw new FormatException($"{where}: the zone's last line keeps {maxRules.Count} rules to 'max'; a tail takes two or none");
                }

                var temp = new long[rules.Count];
                var todo = new bool[rules.Count];
                for (int year = minYear; year <= maxYear; year++)
                {
                    if (useuntil && year > zp.UntilYear) break;
                    for (int j = 0; j < rules.Count; j++)
                    {
                        var r = rules[j];
                        todo[j] = year >= r.From && year <= r.To;
                        if (todo[j]) temp[j] = RuleTime(r.When, year, r.Where);
                    }
                    for (;;)
                    {
                        long untiltime = 0;
                        if (useuntil)
                        {
                            untiltime = untilLocal;
                            if (zp.Until!.Clock != TzClock.Universal) untiltime -= stdoff;
                            if (zp.Until!.Clock == TzClock.Wall) untiltime -= save;
                        }
                        int k = -1;
                        long ktime = 0;
                        for (int j = 0; j < rules.Count; j++)
                        {
                            if (!todo[j]) continue;
                            var r = rules[j];
                            long offset = r.When.Clock == TzClock.Universal ? 0 : stdoff;
                            if (r.When.Clock == TzClock.Wall) offset += save;
                            long jtime = temp[j] - offset;
                            if (k < 0 || jtime < ktime) { k = j; ktime = jtime; }
                            else if (jtime == ktime)
                                throw new FormatException($"{r.Where}: two rules for the same instant ({rules[k].Where})");
                        }
                        if (k < 0) break;
                        var rp = rules[k];
                        todo[k] = false;
                        if (useuntil && ktime >= untiltime)
                        {
                            if (startbuf.Length == 0 && zp.StdOff + rp.Save == startoff)
                                startbuf = Abbr(zp, rp.Letters, rp.IsDst, rp.Save, rp.Where);
                            break;
                        }
                        save = rp.Save;
                        if (usestart && ktime == starttime) usestart = false;
                        if (usestart)
                        {
                            if (ktime < starttime)
                            {
                                startoff = zp.StdOff + save;
                                startbuf = Abbr(zp, rp.Letters, rp.IsDst, rp.Save, rp.Where);
                                continue;
                            }
                            if (startbuf.Length == 0 && startoff == zp.StdOff + save)
                                startbuf = Abbr(zp, rp.Letters, rp.IsDst, rp.Save, rp.Where);
                        }
                        string ab = Abbr(zp, rp.Letters, rp.IsDst, rp.Save, rp.Where);
                        int type = types.Add(zp.StdOff + rp.Save, rp.IsDst, ab);
                        if (defaultType < 0 && !rp.IsDst) defaultType = type;
                        ats.Add(new At { Time = ktime, Type = type });
                    }
                }
            }
            if (usestart)
            {
                bool isdst = startoff != zp.StdOff;
                if (startbuf.Length == 0)
                    startbuf = Abbr(zp, Disable, isdst, save, where);
                if (startbuf.Length == 0)
                    throw new FormatException($"{where}: can't determine time zone abbreviation to use just after until time");
                int type = types.Add(startoff, isdst, startbuf);
                if (defaultType < 0 && !isdst) defaultType = type;
                ats.Add(new At { Time = starttime, Type = type });
            }
            if (useuntil)
            {
                startIsStd = zp.Until!.Clock != TzClock.Wall;
                startIsUt = zp.Until!.Clock == TzClock.Universal;
                starttime = untilLocal;
                if (!startIsStd) starttime -= save;
                if (!startIsUt) starttime -= stdoff;
            }
        }
        if (defaultType < 0) defaultType = 0;
        if (types.List.Count == 0) throw new FormatException($"{zone.Name}: no time type");

        // writezone: sort, then fold (zic's "Optimize")
        var sorted = ats.Select((a, n) => (a, n)).OrderBy(x => x.a.Time).ThenBy(x => x.n).Select(x => x.a).ToList();
        var folded = new List<At>();
        foreach (var a in sorted)
        {
            int toi = folded.Count;
            if (toi != 0)
            {
                int before = toi == 1 ? defaultType : folded[toi - 2].Type;
                if (a.Time + types.List[folded[toi - 1].Type].UtOff <= folded[toi - 1].Time + types.List[before].UtOff)
                {
                    folded[toi - 1] = new At { Time = folded[toi - 1].Time, Type = a.Type };
                    continue;
                }
            }
            if (toi == 0 || !Same(types.List[folded[toi - 1].Type], types.List[a.Type]))
                folded.Add(a);
        }
        // and what changes nothing at all goes: the first may repeat the type before it
        var final = new List<At>();
        int cur = defaultType;
        foreach (var a in folded)
        {
            if (Same(types.List[cur], types.List[a.Type])) continue;
            final.Add(a);
            cur = a.Type;
        }

        // renumber: the type before every transition first, then in order of use
        var order = new List<int> { defaultType };
        foreach (var a in final) if (!order.Contains(a.Type)) order.Add(a.Type);
        if (tail is not null)
        {
            if (!order.Contains(tail.A.Type)) order.Add(tail.A.Type);
            if (!order.Contains(tail.B.Type)) order.Add(tail.B.Type);
        }
        var map = order.Select((t, n) => (t, n)).ToDictionary(x => x.t, x => x.n);
        var outTypes = order.Select(t => types.List[t]).ToList();
        var outTrans = final.Select(a => new XtzTransition(a.Time, map[a.Type])).ToList();
        if (tail is not null)
            tail = tail with { A = tail.A with { Type = map[tail.A.Type] }, B = tail.B with { Type = map[tail.B.Type] } };
        return new XtzZone(zone.Name, outTypes, outTrans, tail);
    }

    private static bool Same(XtzType a, XtzType b) => a.UtOff == b.UtOff && a.IsDst == b.IsDst && a.Abbr == b.Abbr;

    /// <summary>Every link resolved to the zone it ends at, sorted by name. A
    /// link to nothing, a loop, or a name both a zone and a link is an error.</summary>
    public static List<(string Name, string Zone)> ResolveLinks(TzSource src)
    {
        var zones = new HashSet<string>(src.Zones.Select(z => z.Name), StringComparer.Ordinal);
        var links = new Dictionary<string, (string Target, string Where)>(StringComparer.Ordinal);
        foreach (var (target, name, where) in src.Links)
        {
            if (zones.Contains(name)) throw new FormatException($"{where}: {name} is both a zone and a link");
            if (links.ContainsKey(name)) throw new FormatException($"{where}: the link {name} is defined twice");
            links[name] = (target, where);
        }
        var result = new List<(string, string)>();
        foreach (var (name, (target, where)) in links)
        {
            string t = target;
            int hops = 0;
            while (!zones.Contains(t))
            {
                if (!links.TryGetValue(t, out var next) || ++hops > 16)
                    throw new FormatException($"{where}: the link {name} leads to no zone");
                t = next.Target;
            }
            result.Add((name, t));
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return result;
    }
}
