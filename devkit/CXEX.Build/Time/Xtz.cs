// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CXEX.Core.Utilities;

namespace CXEX.Build.Time;

public sealed record XtzType(int UtOff, bool IsDst, string Abbr);
public sealed record XtzTransition(long At, int Type);
public sealed record XtzTailRule(TzWhen When, int Save, int Type);
/// <summary>Two rules applied from FromYear on, after the explicit transitions,
/// each at its moment by the standard offset and the other's saving.</summary>
public sealed record XtzTail(int FromYear, int StdOff, XtzTailRule A, XtzTailRule B);
public sealed record XtzZone(string Name, List<XtzType> Types, List<XtzTransition> Transitions, XtzTail? Tail);

/// <summary>
/// XTZ - one time zone, compiled from the tz database by `cxk tz build`
/// (TzCompiler) and read on CXOS by std/tzone.xfxn, which checks a file
/// whole before using any of it, in the order Read does here. The ceilings
/// are the X reader's own. Little-endian.
///
/// <code>
///   0 'XTZF'  4 version16  6 flags16 (bit 0: a tail)  8 name[48], NUL-padded
///  56 ntrans32  60 ntypes16  62 nabbr16 (bytes)
///  64 tail: from_year32 stdoff32, then two rules of 16 bytes:
///     month8 kind8 (0 date, 1 on or after, 2 on or before, 3 last)
///     weekday8 (0 Sunday) day8 (0 for last)  seconds32  clock8 (0 wall,
///     1 standard, 2 UTC)  type8  reserved16  save32   (all zero: no tail)
/// 104 size32 (= the length)  108 reserved32
/// 112 at64 x ntrans, rising   then type8 x ntrans
///     types: utoff32 isdst8 abbr8 (offset into the names) reserved16;
///     type 0 is the one before the first transition
///     names: nabbr bytes of NUL-terminated abbreviations
/// </code>
/// </summary>
public static class Xtz
{
    public const uint Magic = 0x465A5458;       // 'X','T','Z','F'
    public const ushort Version = 1;
    public const int HeaderSize = 112;
    public const int NameBytes = 48;
    public const int TransMax = 512;            // TZ_TRANS_MAX
    public const int TypesMax = 64;             // TZ_TYPES_MAX
    public const int AbbrMax = 256;             // TZ_ABBR_MAX
    public const int FileMax = HeaderSize + TransMax * 9 + TypesMax * 8 + AbbrMax;
    public const int UtOffMax = 25 * 3600;
    public const long AtMax = 1L << 37;         // some 4300 years either side of 1970
    public const int AbbrLenMax = 7;
    public const ushort FlagTail = 1;

    public static byte[] Write(XtzZone z)
    {
        var abbr = new List<byte>();
        var abbrAt = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in z.Types)
        {
            if (abbrAt.ContainsKey(t.Abbr)) continue;
            abbrAt[t.Abbr] = abbr.Count;
            abbr.AddRange(Encoding.ASCII.GetBytes(t.Abbr));
            abbr.Add(0);
        }
        int n = z.Transitions.Count;
        int size = HeaderSize + n * 9 + z.Types.Count * 8 + abbr.Count;
        if (n > TransMax || z.Types.Count > TypesMax || abbr.Count > AbbrMax)
            throw new InvalidDataException($"{z.Name}: {n} transitions, {z.Types.Count} types, {abbr.Count} bytes of names: past the reader's ceilings ({TransMax}, {TypesMax}, {AbbrMax})");
        var b = new byte[size];
        MemoryPrimitives.WriteU32(b, 0, Magic);
        MemoryPrimitives.WriteU16(b, 4, Version);
        MemoryPrimitives.WriteU16(b, 6, z.Tail is null ? (ushort)0 : FlagTail);
        byte[] name = Encoding.ASCII.GetBytes(z.Name);
        if (name.Length >= NameBytes) throw new InvalidDataException($"{z.Name}: the name is past {NameBytes - 1} bytes");
        name.CopyTo(b, 8);
        MemoryPrimitives.WriteU32(b, 56, (uint)n);
        MemoryPrimitives.WriteU16(b, 60, (ushort)z.Types.Count);
        MemoryPrimitives.WriteU16(b, 62, (ushort)abbr.Count);
        if (z.Tail is { } tl)
        {
            MemoryPrimitives.WriteU32(b, 64, (uint)tl.FromYear);
            MemoryPrimitives.WriteU32(b, 68, (uint)tl.StdOff);
            WriteRule(b, 72, tl.A);
            WriteRule(b, 88, tl.B);
        }
        MemoryPrimitives.WriteU32(b, 104, (uint)size);
        int p = HeaderSize;
        foreach (var t in z.Transitions) { BitConverter.TryWriteBytes(b.AsSpan(p, 8), t.At); p += 8; }
        foreach (var t in z.Transitions) b[p++] = (byte)t.Type;
        foreach (var t in z.Types)
        {
            MemoryPrimitives.WriteU32(b, p, (uint)t.UtOff);
            b[p + 4] = t.IsDst ? (byte)1 : (byte)0;
            b[p + 5] = (byte)abbrAt[t.Abbr];
            p += 8;
        }
        abbr.CopyTo(b, p);
        // what is written is what a reader takes
        Read(b, z.Name);
        return b;
    }

    private static void WriteRule(byte[] b, int at, XtzTailRule r)
    {
        b[at] = (byte)r.When.Month;
        b[at + 1] = (byte)r.When.Kind;
        b[at + 2] = (byte)r.When.Weekday;
        b[at + 3] = (byte)r.When.Day;
        MemoryPrimitives.WriteU32(b, at + 4, (uint)r.When.Seconds);
        b[at + 8] = (byte)r.When.Clock;
        b[at + 9] = (byte)r.Type;
        MemoryPrimitives.WriteU32(b, at + 12, (uint)r.Save);
    }

    private static int I32(byte[] b, int at) => (int)MemoryPrimitives.ReadU32(b, at);

    private static Exception Bad(string why) => new InvalidDataException(why);

    /// <summary>A zone file checked whole, in std/tzone.xfxn's order (tz_parse).
    /// Each refusal names the first rule the file breaks.</summary>
    public static XtzZone Read(byte[] b, string expectName)
    {
        if (b.Length < HeaderSize) throw Bad("shorter than its header");
        if (b.Length > FileMax) throw Bad("longer than the reader's ceiling");
        if (MemoryPrimitives.ReadU32(b, 0) != Magic) throw Bad("not an XTZ file");
        if (MemoryPrimitives.ReadU16(b, 4) != Version) throw Bad("a version this reader does not know");
        if (MemoryPrimitives.ReadU32(b, 104) != (uint)b.Length) throw Bad("its size is not its length");
        ushort flags = MemoryPrimitives.ReadU16(b, 6);
        if ((flags & ~FlagTail) != 0 || MemoryPrimitives.ReadU32(b, 108) != 0) throw Bad("a reserved field is set");
        int nl = 0;
        while (nl < NameBytes && b[8 + nl] != 0) nl++;
        if (nl == 0 || nl == NameBytes) throw Bad("no name");
        for (int i = nl; i < NameBytes; i++) if (b[8 + i] != 0) throw Bad("bytes after the name");
        string name = Encoding.ASCII.GetString(b, 8, nl);
        if (!ValidName(name)) throw Bad("the name has a character a zone's may not");
        if (name != expectName) throw Bad("it is another zone's");
        uint n = MemoryPrimitives.ReadU32(b, 56);
        int nt = MemoryPrimitives.ReadU16(b, 60);
        int na = MemoryPrimitives.ReadU16(b, 62);
        if (n > TransMax || nt < 1 || nt > TypesMax || na < 2 || na > AbbrMax) throw Bad("a count past the reader's ceilings");
        if (HeaderSize + n * 9 + nt * 8 + na != b.Length) throw Bad("its counts do not add up to its size");

        int p = HeaderSize;
        int tp = p + (int)n * 8;
        int yp = tp + (int)n;
        int ap = yp + nt * 8;
        var trans = new List<XtzTransition>();
        long prev = 0;
        for (int i = 0; i < n; i++)
        {
            long at = BitConverter.ToInt64(b, p + i * 8);
            if (at < -AtMax || at > AtMax) throw Bad("a transition out of range");
            if (i > 0 && at <= prev) throw Bad("the transitions do not rise");
            prev = at;
            if (b[tp + i] >= nt) throw Bad("a transition to no type");
            trans.Add(new XtzTransition(at, b[tp + i]));
        }
        if (b[ap + na - 1] != 0) throw Bad("the names do not end in a NUL");
        var types = new List<XtzType>();
        for (int i = 0; i < nt; i++)
        {
            int o = yp + i * 8;
            int utoff = I32(b, o);
            if (utoff < -UtOffMax || utoff > UtOffMax) throw Bad("an offset out of range");
            if (b[o + 4] > 1) throw Bad("a type neither summer nor standard");
            if (b[o + 6] != 0 || b[o + 7] != 0) throw Bad("a reserved field is set");
            int ao = b[o + 5];
            if (ao >= na || (ao > 0 && b[ap + ao - 1] != 0)) throw Bad("an abbreviation that does not start a name");
            int len = 0;
            while (b[ap + ao + len] != 0) len++;
            if (len < 1 || len > AbbrLenMax) throw Bad("an abbreviation of a bad length");
            string ab = Encoding.ASCII.GetString(b, ap + ao, len);
            if (!ab.All(c => char.IsAsciiLetterOrDigit(c) || c == '+' || c == '-')) throw Bad("an abbreviation with a bad character");
            types.Add(new XtzType(utoff, b[o + 4] == 1, ab));
        }

        XtzTail? tail = null;
        if ((flags & FlagTail) != 0)
        {
            int from = I32(b, 64), std = I32(b, 68);
            if (from < 1970 || from > 9999) throw Bad("the tail's first year out of range");
            if (std < -UtOffMax || std > UtOffMax) throw Bad("the tail's offset out of range");
            var a = ReadRule(b, 72, nt, types, std);
            var c = ReadRule(b, 88, nt, types, std);
            tail = new XtzTail(from, std, a, c);
            if (n > 0 && CivilYear(trans[^1].At) > from) throw Bad("the tail starts before the last transition");
        }
        else
        {
            for (int i = 64; i < 104; i++) if (b[i] != 0) throw Bad("a tail without its flag");
        }
        return new XtzZone(name, types, trans, tail);
    }

    private static XtzTailRule ReadRule(byte[] b, int at, int nt, List<XtzType> types, int std)
    {
        int month = b[at], kind = b[at + 1], wd = b[at + 2], day = b[at + 3];
        int secs = I32(b, at + 4);
        int clock = b[at + 8], type = b[at + 9];
        int save = I32(b, at + 12);
        if (month < 1 || month > 12 || kind > 3 || wd > 6 || clock > 2) throw Bad("a tail rule's field out of range");
        if (kind == 3 ? day != 0 : (day < 1 || day > DaysIn(2000, month))) throw Bad("a tail rule's day out of range");
        if (secs < -167 * 3600 || secs > 167 * 3600) throw Bad("a tail rule's time out of range");
        if (b[at + 10] != 0 || b[at + 11] != 0) throw Bad("a reserved field is set");
        if (save < -24 * 3600 || save > 24 * 3600) throw Bad("a tail rule's saving out of range");
        if (type >= nt) throw Bad("a tail rule to no type");
        if (types[type].UtOff != std + save) throw Bad("a tail rule's type is not its offset");
        return new XtzTailRule(new TzWhen(month, (TzDayKind)kind, wd, day, secs, (TzClock)clock), save, type);
    }

    public static bool ValidName(string name)
    {
        if (name.Length == 0 || name.Length >= NameBytes) return false;
        foreach (string part in name.Split('/'))
        {
            if (part.Length == 0 || part == "." || part == "..") return false;
            if (!part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '+')) return false;
        }
        return true;
    }

    // ---- the civil calendar (proleptic Gregorian), days from 1970-01-01 ----

    public static bool IsLeap(long y) => (y % 4 == 0 && y % 100 != 0) || y % 400 == 0;

    public static int DaysIn(long y, int m) => m == 2 ? (IsLeap(y) ? 29 : 28) : (m is 4 or 6 or 9 or 11 ? 30 : 31);

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>Howard Hinnant's days_from_civil.</summary>
    public static long DaysFromCivil(long y, int m, int d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = FloorDiv(y, 400);
        long yoe = y - era * 400;
        long mp = (m + 9) % 12;
        long doy = (153 * mp + 2) / 5 + d - 1;
        long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    public static (long Y, int M, int D) CivilFromDays(long z)
    {
        z += 719468;
        long era = FloorDiv(z, 146097);
        long doe = z - era * 146097;
        long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        long y = yoe + era * 400;
        long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        long mp = (5 * doy + 2) / 153;
        int d = (int)(doy - (153 * mp + 2) / 5 + 1);
        int m = (int)(mp < 10 ? mp + 3 : mp - 9);
        return (m <= 2 ? y + 1 : y, m, d);
    }

    /// <summary>0 Sunday .. 6 Saturday; 1970-01-01 was a Thursday.</summary>
    public static int Weekday(long days) => (int)(((days % 7) + 7 + 4) % 7);

    public static long CivilYear(long t) => CivilFromDays(FloorDiv(t, 86400)).Y;

    /// <summary>The day (from 1970) a rule of kind 1-3 names in a year; the
    /// first weekday on or after a day may run into the next month, as zic
    /// lets it.</summary>
    public static long DayOfRule(long year, int month, byte kind, int weekday, int day)
    {
        long dn;
        if (kind == 0) return DaysFromCivil(year, month, day);
        if (kind == 3) { dn = DaysFromCivil(year, month, DaysIn(year, month)); kind = 2; }
        else dn = DaysFromCivil(year, month, day);
        int wd = Weekday(dn);
        if (kind == 1) dn += (weekday - wd + 7) % 7;
        else dn -= (wd - weekday + 7) % 7;
        return dn;
    }

    /// <summary>A tail rule's moment in UTC in a year, the saving before it
    /// being the other rule's.</summary>
    public static long TailUtc(XtzTail tail, XtzTailRule r, XtzTailRule other, long year)
    {
        long local = DayOfRule(year, r.When.Month, (byte)r.When.Kind, r.When.Weekday, r.When.Day) * 86400 + r.When.Seconds;
        if (r.When.Clock != TzClock.Universal) local -= tail.StdOff;
        if (r.When.Clock == TzClock.Wall) local -= other.Save;
        return local;
    }

    /// <summary>The type in force at t (seconds since 1970 UTC).</summary>
    public static int Lookup(XtzZone z, long t)
    {
        t = Math.Clamp(t, -2 * AtMax, 2 * AtMax);           // as tz_lookup bounds it
        if (z.Tail is { } tl)
        {
            long y = CivilYear(t + tl.StdOff);
            bool found = false;
            long best = 0;
            int bestType = 0;
            for (long yy = y - 1; yy <= y + 1; yy++)
            {
                if (yy < tl.FromYear) continue;
                for (int k = 0; k < 2; k++)
                {
                    var r = k == 0 ? tl.A : tl.B;
                    var o = k == 0 ? tl.B : tl.A;
                    long ut = TailUtc(tl, r, o, yy);
                    if (ut <= t && (!found || ut > best)) { found = true; best = ut; bestType = r.Type; }
                }
            }
            if (found) return bestType;
        }
        int lo = 0, hi = z.Transitions.Count - 1, at = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (z.Transitions[mid].At <= t) { at = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return at < 0 ? 0 : z.Transitions[at].Type;
    }

    /// <summary>Every moment in [lo, hi) the type in force changes, with the
    /// type it becomes: the explicit transitions, then the tail's.</summary>
    public static List<(long At, XtzType Type)> Changes(XtzZone z, long lo, long hi)
    {
        var raw = new List<long>();
        foreach (var t in z.Transitions) raw.Add(t.At);
        if (z.Tail is { } tl)
        {
            long last = CivilYear(hi) + 1;
            for (long y = tl.FromYear; y <= last; y++)
            {
                raw.Add(TailUtc(tl, tl.A, tl.B, y));
                raw.Add(TailUtc(tl, tl.B, tl.A, y));
            }
        }
        raw.Sort();
        var r = new List<(long, XtzType)>();
        XtzType cur = z.Types[Lookup(z, lo - 1)];
        foreach (long at in raw.Distinct())
        {
            if (at < lo || at >= hi) continue;
            var t = z.Types[Lookup(z, at)];
            if (t == cur) continue;
            r.Add((at, t));
            cur = t;
        }
        return r;
    }

    // ---- the check listing std/tzone.xfxn is held to (os/xc/tzcheck.xfxn) ----

    /// <summary>
    /// What tzcheck prints for a zone file: its counts, then the type in force
    /// and the local time at each moment of a fixed set: either side of each
    /// transition, either side of each tail moment to 2100, and 1 January and
    /// 1 July of each year 1800-2200 at 00:00 UTC.
    /// </summary>
    public static string CheckListing(XtzZone z)
    {
        var sb = new StringBuilder();
        sb.Append("zone ").Append(z.Name).Append(" trans ").Append(z.Transitions.Count)
          .Append(" types ").Append(z.Types.Count).Append(" tail ")
          .Append(z.Tail is null ? "-" : z.Tail.FromYear.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        foreach (var t in z.Transitions) { Line(sb, z, t.At - 1); Line(sb, z, t.At); }
        if (z.Tail is { } tl)
            for (long y = tl.FromYear; y <= 2100; y++)
            {
                long a = TailUtc(tl, tl.A, tl.B, y), b = TailUtc(tl, tl.B, tl.A, y);
                Line(sb, z, a - 1); Line(sb, z, a); Line(sb, z, b - 1); Line(sb, z, b);
            }
        for (long y = 1800; y <= 2200; y++)
        {
            Line(sb, z, DaysFromCivil(y, 1, 1) * 86400);
            Line(sb, z, DaysFromCivil(y, 7, 1) * 86400);
        }
        return sb.ToString();
    }

    public static void Line(StringBuilder sb, XtzZone z, long t)
    {
        var ty = z.Types[Lookup(z, t)];
        long local = t + ty.UtOff;
        long days = FloorDiv(local, 86400);
        long secs = local - days * 86400;
        var (y, m, d) = CivilFromDays(days);
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        sb.Append(t.ToString(ci)).Append(' ').Append(ty.UtOff.ToString(ci)).Append(' ').Append(ty.IsDst ? '1' : '0')
          .Append(' ').Append(ty.Abbr).Append(' ')
          .Append(y.ToString(ci)).Append('-').Append(m.ToString("00", ci)).Append('-').Append(d.ToString("00", ci)).Append(' ')
          .Append((secs / 3600).ToString("00", ci)).Append(':').Append((secs / 60 % 60).ToString("00", ci)).Append(':')
          .Append((secs % 60).ToString("00", ci)).Append(' ').Append(Weekday(days)).Append('\n');
    }
}

/// <summary>
/// XTZL - every link name of the tz database and the zone it ends at, one
/// file beside the zones (/System/Zones/links.xtzl), checked whole by
/// std/tzone.xfxn as a zone is. Little-endian.
/// <code>
///  0 'XTZL'  4 version16  6 count16  8 size32 (= the length)  12 reserved32
/// 16 records, names rising: name_len8 zone_len8 name zone
/// </code>
/// </summary>
public static class Xtzl
{
    public const uint Magic = 0x4C5A5458;       // 'X','T','Z','L'
    public const ushort Version = 1;
    public const int HeaderSize = 16;
    public const int CountMax = 512;            // TZ_LINKS_MAX
    public const int FileMax = 16384;           // TZ_LINKS_FILE_MAX

    public static byte[] Write(List<(string Name, string Zone)> links)
    {
        var body = new List<byte>();
        foreach (var (name, zone) in links)
        {
            body.Add((byte)name.Length);
            body.Add((byte)zone.Length);
            body.AddRange(Encoding.ASCII.GetBytes(name));
            body.AddRange(Encoding.ASCII.GetBytes(zone));
        }
        var b = new byte[HeaderSize + body.Count];
        MemoryPrimitives.WriteU32(b, 0, Magic);
        MemoryPrimitives.WriteU16(b, 4, Version);
        MemoryPrimitives.WriteU16(b, 6, (ushort)links.Count);
        MemoryPrimitives.WriteU32(b, 8, (uint)b.Length);
        body.CopyTo(b, HeaderSize);
        if (links.Count > CountMax || b.Length > FileMax)
            throw new InvalidDataException($"{links.Count} links in {b.Length} bytes: past the reader's ceilings ({CountMax}, {FileMax})");
        Read(b);
        return b;
    }

    public static List<(string Name, string Zone)> Read(byte[] b)
    {
        if (b.Length < HeaderSize) throw new InvalidDataException("shorter than its header");
        if (b.Length > FileMax) throw new InvalidDataException("its size is not its length");
        if (MemoryPrimitives.ReadU32(b, 0) != Magic) throw new InvalidDataException("not an XTZL file");
        if (MemoryPrimitives.ReadU16(b, 4) != Version) throw new InvalidDataException("a version this reader does not know");
        if (MemoryPrimitives.ReadU32(b, 8) != (uint)b.Length || b.Length > FileMax) throw new InvalidDataException("its size is not its length");
        if (MemoryPrimitives.ReadU32(b, 12) != 0) throw new InvalidDataException("a reserved field is set");
        int count = MemoryPrimitives.ReadU16(b, 6);
        if (count > CountMax) throw new InvalidDataException("a count past the reader's ceilings");
        var r = new List<(string, string)>();
        int p = HeaderSize;
        string prev = "";
        for (int i = 0; i < count; i++)
        {
            if (p + 2 > b.Length) throw new InvalidDataException("a record past its end");
            int nl = b[p], zl = b[p + 1];
            if (nl < 1 || zl < 1 || nl >= Xtz.NameBytes || zl >= Xtz.NameBytes || p + 2 + nl + zl > b.Length)
                throw new InvalidDataException("a record past its end");
            string name = Encoding.ASCII.GetString(b, p + 2, nl);
            string zone = Encoding.ASCII.GetString(b, p + 2 + nl, zl);
            if (!Xtz.ValidName(name) || !Xtz.ValidName(zone)) throw new InvalidDataException("a name with a character a zone's may not");
            if (i > 0 && string.CompareOrdinal(name, prev) <= 0) throw new InvalidDataException("the names do not rise");
            prev = name;
            r.Add((name, zone));
            p += 2 + nl + zl;
        }
        if (p != b.Length) throw new InvalidDataException("bytes after the last record");
        return r;
    }
}
