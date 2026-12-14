// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using CXEX.Core.Constants;
using CXEX.Disk.Parsers;

namespace CXEX.Disk;

/// <summary>
/// The boot mode record (abi/cxk_boot.h struct cxk_boot_mode, 2.8c5c1): the
/// first sector of the BOOTCFG partition, which the BIOS loader reads before
/// it sets a display mode, and the kernel moves through a trial. Read and
/// written here for <c>cxk verify-bootmode</c>, which arranges a trial on a
/// copy of an image and boots it.
/// </summary>
public static class BootModeRecord
{
    public const uint Magic = 0x4D425843;   // "CXBM"
    public const ushort Version = 1;
    public const ushort None = 0, Kept = 1, Trial = 2, Trying = 3;
    private const int Sector = 512;

    public readonly record struct Record(ushort State, ushort Width, ushort Height, ushort KeptWidth, ushort KeptHeight);

    /// <summary>The BOOTCFG partition's first sector, or null.</summary>
    public static long? FindArea(Stream disk)
    {
        var lba1 = new byte[Sector];
        disk.Seek(Sector, SeekOrigin.Begin);
        if (disk.ReadAtLeast(lba1, Sector, throwOnEndOfStream: false) < Sector) return null;
        if (!lba1.AsSpan(0, 4).SequenceEqual(XbptParser.Magic)) return null;
        var layout = XbptParser.Parse(lba1, disk.Length);
        var p = layout.Partitions.FirstOrDefault(e => e.TypeId == $"0x{CXFlags.PART_CXBOOTCFG:X2}");
        return p?.StartLba;
    }

    /// <summary>The record, or null when the sector holds none (zero, another magic or version).</summary>
    public static Record? Read(Stream disk)
    {
        long? lba = FindArea(disk);
        if (lba is null) return null;
        var s = new byte[Sector];
        disk.Seek(lba.Value * Sector, SeekOrigin.Begin);
        disk.ReadExactly(s);
        if (BitConverter.ToUInt32(s, 0) != Magic || BitConverter.ToUInt16(s, 4) != Version) return null;
        return new Record(BitConverter.ToUInt16(s, 6), BitConverter.ToUInt16(s, 8), BitConverter.ToUInt16(s, 10),
                          BitConverter.ToUInt16(s, 12), BitConverter.ToUInt16(s, 14));
    }

    /// <summary>Writes <paramref name="r"/> as the record, the rest of the sector zero.</summary>
    public static void Write(Stream disk, Record r)
    {
        long lba = FindArea(disk) ?? throw new InvalidOperationException("the image has no BOOTCFG partition");
        var s = new byte[Sector];
        BitConverter.TryWriteBytes(s.AsSpan(0), Magic);
        BitConverter.TryWriteBytes(s.AsSpan(4), Version);
        BitConverter.TryWriteBytes(s.AsSpan(6), r.State);
        BitConverter.TryWriteBytes(s.AsSpan(8), r.Width);
        BitConverter.TryWriteBytes(s.AsSpan(10), r.Height);
        BitConverter.TryWriteBytes(s.AsSpan(12), r.KeptWidth);
        BitConverter.TryWriteBytes(s.AsSpan(14), r.KeptHeight);
        disk.Seek(lba * Sector, SeekOrigin.Begin);
        disk.Write(s);
        disk.Flush();
    }
}
