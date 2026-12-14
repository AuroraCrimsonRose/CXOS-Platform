// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text;
using CXEX.Build.Engines;
using CXEX.Core.Constants;
using CXEX.Disk;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// The DevKit's half of the boot mode record (2.8c5c1): the BOOTCFG partition
/// in every image, empty, and the record as <c>cxk verify-bootmode</c> writes
/// and reads it, byte for byte the layout the loader reads
/// (boot/vbe.asm BM_*) and the kernel's host test holds (test_bootmode.c).
/// </summary>
public class BootModeRecordTests
{
    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void Every_image_carries_a_boot_settings_area_apart_from_the_rest()
    {
        var map = DiskGeometryEngine.CalculateLayout(64, 4, 16 * 512, 0);
        var cfg = Assert.Single(map.Partitions, p => p.TypeCode == CXFlags.PART_CXBOOTCFG);
        Assert.True(cfg.SectorCount >= 1);
        Assert.Equal(0ul, cfg.StartLba % 2048);
        foreach (var p in map.Partitions.Where(p => p != cfg))
            Assert.True(p.StartLba + p.SectorCount <= cfg.StartLba || cfg.StartLba + cfg.SectorCount <= p.StartLba,
                        $"BOOTCFG overlaps {p.Label}");
    }

    /// <summary>A 4 MiB image whose XBPT table has a BOOTCFG partition at LBA 2048.</summary>
    private static MemoryStream Image()
    {
        var img = new byte[4 * 1024 * 1024];
        var t = img.AsSpan(512, 512);
        Encoding.ASCII.GetBytes("XBPT").CopyTo(t);
        BitConverter.TryWriteBytes(t[4..], (ushort)1);
        BitConverter.TryWriteBytes(t[6..], (ushort)1);
        BitConverter.TryWriteBytes(t[8..], (ushort)32);
        BitConverter.TryWriteBytes(t[12..], (ulong)(img.Length / 512));
        var e = img.AsSpan(512 + 32, 32);
        BitConverter.TryWriteBytes(e, 2048ul);
        BitConverter.TryWriteBytes(e[8..], 2048ul);
        e[16] = CXFlags.PART_CXBOOTCFG;
        Encoding.ASCII.GetBytes("BOOTCFG").CopyTo(e[20..]);
        return new MemoryStream(img, writable: true);
    }

    [Fact]
    [Trait(Categories.Key, Categories.Unit)]
    public void A_record_is_written_as_the_loader_reads_it_and_zero_is_none()
    {
        using var img = Image();
        Assert.Equal(2048L, BootModeRecord.FindArea(img));
        Assert.Null(BootModeRecord.Read(img));                       // a new image: no record

        var r = new BootModeRecord.Record(BootModeRecord.Trial, 1280, 1024, 1024, 768);
        BootModeRecord.Write(img, r);
        Assert.Equal(r, BootModeRecord.Read(img));
        var s = img.ToArray().AsSpan(2048 * 512, 512);
        Assert.Equal("CXBM", Encoding.ASCII.GetString(s[..4]));
        Assert.Equal(new byte[] { 1, 0, 2, 0, 0x00, 0x05, 0x00, 0x04, 0x00, 0x04, 0x00, 0x03 }, s[4..16].ToArray());
        Assert.All(s[16..].ToArray(), b => Assert.Equal(0, b));

        s[4] = 2;                                                    // a newer version
        img.Seek(2048 * 512, SeekOrigin.Begin);
        img.Write(s);
        Assert.Null(BootModeRecord.Read(img));
    }
}
