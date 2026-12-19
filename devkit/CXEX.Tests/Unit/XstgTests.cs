// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
using System.Text;
using System.Text.RegularExpressions;
using CXEX.Build.Emitters;
using CXEX.Build.Engines;
using CXEX.Core.Constants;
using Xunit;

namespace CXEX.Tests.Unit;

/// <summary>
/// XSTG v3, the first-boot install manifest (kernel/drivers/storage/install.h;
/// roadmap 2.8c5e2, outgrown by a file a time zone): 80-byte entries, a path
/// of up to 64 bytes, up to 128 sectors. The writer's layout is the kernel's,
/// files land where their entries say, and what does not fit is refused.
/// </summary>
public class XstgTests
{
    private static string Kernel(string file) => File.ReadAllText(Path.Combine(Requires.Repo(), "kernel", "drivers", "storage", file));

    private static int Define(string h, string name)
    {
        var m = Regex.Match(h, $@"#define {name}\s+(\d+)u");
        Assert.True(m.Success, $"install.h has no {name}");
        return int.Parse(m.Groups[1].Value);
    }

    [Fact]
    public void The_writers_layout_is_the_kernels()
    {
        string h = Kernel("install.h");
        Assert.Equal(XBPTImageWriter.XstgVersion, Define(h, "XSTG_VERSION"));
        Assert.Equal(XBPTImageWriter.XstgNameLen, Define(h, "XSTG_NAME_LEN"));
        Assert.Equal(XBPTImageWriter.XstgEntrySize, Define(h, "XSTG_ENTRY_SIZE"));
        Assert.Equal(XBPTImageWriter.XstgMaxSectors, Define(h, "XSTG_MAX_SECTORS"));
        // the kernel takes an entry's sector and size where the writer puts them
        string c = Kernel("install.c");
        Assert.Contains("start_sector = rd32(e + XSTG_NAME_LEN);", c);
        Assert.Contains("size         = rd32(e + XSTG_NAME_LEN + 12);", c);
    }

    private static (byte[] Image, ulong StageLba) Write(List<StagedFile> files)
    {
        int bytes = files.Sum(f => (f.Data.Length + 511) / 512 * 512);
        var map = DiskGeometryEngine.CalculateLayout(64, 8, 512, bytes, XBPTImageWriter.ManifestSectors(files.Count));
        string path = Path.Combine(Path.GetTempPath(), $"cxk-xstg-{Guid.NewGuid():N}.img");
        try
        {
            XBPTImageWriter.WriteImage(path, map, new byte[512], new byte[512], new byte[512], files);
            var stage = map.Partitions.Single(p => p.TypeCode == CXFlags.PART_CXSTAGE);
            return (File.ReadAllBytes(path), stage.StartLba);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Each_staged_file_lands_where_its_entry_says()
    {
        var files = new List<StagedFile>();
        for (int i = 0; i < 400; i++)
        {
            string name = $"System/Zones/America/Argentina/Buenos_{i:000}.xtz";
            var data = new byte[100 + i * 7];
            for (int k = 0; k < data.Length; k++) data[k] = (byte)(i + k);
            files.Add(new StagedFile { Name = name, Data = data });
        }
        string longest = "System/Zones/" + new string('x', 64 - 13 - 4) + ".xtz";      // 64 bytes exactly
        Assert.Equal(64, longest.Length);
        files.Add(new StagedFile { Name = longest, Data = new byte[] { 1, 2, 3 } });

        var (img, lba) = Write(files);
        int m = (int)(lba * 512);
        Assert.Equal("XSTG"u8.ToArray(), img[m..(m + 4)]);
        Assert.Equal(3, BitConverter.ToUInt16(img, m + 4));
        Assert.Equal(files.Count, BitConverter.ToUInt16(img, m + 6));
        Assert.Equal(XBPTImageWriter.ManifestSectors(files.Count), BitConverter.ToUInt16(img, m + 8));
        for (int i = 0; i < files.Count; i++)
        {
            int e = m + 16 + i * 80;
            string name = Encoding.ASCII.GetString(img, e, 64).TrimEnd('\0');
            Assert.Equal(files[i].Name, name);
            uint start = BitConverter.ToUInt32(img, e + 64);
            uint size = BitConverter.ToUInt32(img, e + 76);
            Assert.Equal((uint)files[i].Data.Length, size);
            Assert.Equal(files[i].Data, img[(m + (int)start * 512)..(m + (int)start * 512 + (int)size)]);
        }
    }

    [Fact]
    public void A_path_past_64_bytes_or_a_manifest_past_128_sectors_is_refused()
    {
        string tooLong = "System/Zones/" + new string('x', 65 - 13 - 4) + ".xtz";
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Write(new List<StagedFile> { new() { Name = tooLong, Data = new byte[1] } }));
        Assert.Contains("longer than 64 bytes", ex.Message);

        int fits = (128 * 512 - 16) / 80;
        Assert.Equal(819, fits);
        var many = Enumerable.Range(0, fits + 1).Select(i => new StagedFile { Name = $"f{i}", Data = new byte[1] }).ToList();
        var ex2 = Assert.Throws<InvalidOperationException>(() => Write(many));
        Assert.Contains("a manifest holds at most 819", ex2.Message);
    }
}
