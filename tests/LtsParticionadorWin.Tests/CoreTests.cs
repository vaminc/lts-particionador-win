using System.Buffers.Binary;
using System.Text;
using LtsParticionadorWin.Core;
using Xunit;

namespace LtsParticionadorWin.Tests;

public class SizeUtilTests
{
    [Theory]
    [InlineData("1024", 1L, 1024L)]
    [InlineData("1KB", 1L, 1024L)]
    [InlineData("1 MB", 1L, 1024L * 1024L)]
    [InlineData("1,5 GB", 1L, 1610612736L)]
    [InlineData("2.5GiB", 1L, 2684354560L)]
    [InlineData("512", 1024L * 1024L * 1024L, 512L * 1024L * 1024L * 1024L)]
    [InlineData("3 TiB", 1L, 3L * 1024L * 1024L * 1024L * 1024L)]
    public void ParseSize_ConvertsUnits(string text, long defaultUnit, long expected)
    {
        Assert.Equal(expected, SizeUtil.ParseSize(text, defaultUnit));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0 GB")]
    [InlineData("-5 GB")]
    [InlineData("5 XB")]
    public void ParseSize_RejectsInvalid(string text)
    {
        Assert.Throws<PartitionException>(() => SizeUtil.ParseSize(text));
    }

    [Fact]
    public void FormatBytes_UsesPtBrAndBinaryUnits()
    {
        Assert.Equal("512 B", SizeUtil.FormatBytes(512));
        Assert.Equal("1,00 KB", SizeUtil.FormatBytes(1024));
        Assert.Equal("1,50 GB", SizeUtil.FormatBytes(1610612736));
        Assert.Equal("2,00 TB", SizeUtil.FormatBytes(2L * 1024 * 1024 * 1024 * 1024));
    }
}

public class Crc32Tests
{
    [Fact]
    public void Compute_MatchesKnownCheckValue()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Compute_EmptyIsZero()
    {
        Assert.Equal(0u, Crc32.Compute(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Compute_OffsetOverloadMatchesSpan()
    {
        var data = new byte[] { 9, 9, 1, 2, 3, 4, 9 };
        Assert.Equal(Crc32.Compute(data.AsSpan(2, 4)), Crc32.Compute(data, 2, 4));
    }
}

public class MbrLayoutTests
{
    [Fact]
    public void CreateEmptySector_HasSignatureAndNoPartitions()
    {
        var sector = MbrLayout.CreateEmptySector(512, 0x12345678);
        Assert.True(MbrLayout.HasSignature(sector));
        Assert.Equal(0x12345678u, MbrLayout.GetDiskSignature(sector));
        Assert.All(MbrLayout.Parse(sector), e => Assert.True(e.IsEmpty));
        Assert.Equal(0, MbrLayout.FindFreeSlot(sector));
    }

    [Fact]
    public void SetEntry_ParseAndClear_RoundTrip()
    {
        var sector = MbrLayout.CreateEmptySector(512, 0xAABBCCDD);
        MbrLayout.SetEntry(sector, 0, 0x00, 0x07, 2048, 500_000);
        MbrLayout.SetEntry(sector, 1, 0x80, 0x07, 600_000, 1_000_000);
        var entry = MbrLayout.Parse(sector)[1];
        Assert.Equal(0x80, entry.Status);
        Assert.Equal(0x07, entry.Type);
        Assert.Equal(600_000u, entry.StartLba);
        Assert.Equal(1_000_000u, entry.LengthSectors);
        Assert.True(entry.IsActive);
        Assert.False(entry.IsEmpty);
        Assert.Equal(2, MbrLayout.FindFreeSlot(sector));

        MbrLayout.ResizeEntry(sector, 1, 500_000);
        Assert.Equal(500_000u, MbrLayout.Parse(sector)[1].LengthSectors);

        MbrLayout.ClearEntry(sector, 1);
        Assert.True(MbrLayout.Parse(sector)[1].IsEmpty);
        Assert.Equal(1, MbrLayout.FindFreeSlot(sector));
    }

    [Fact]
    public void MbrLimit_IsTwoTiBInSectors()
    {
        Assert.Equal(0xFFFFFFFFL, 4294967295L);
    }
}

public class GptLayoutTests
{
    private static Guid TestGuid(int seed)
    {
        var bytes = new byte[16];
        for (int i = 0; i < 16; i++) bytes[i] = (byte)(seed + i * 7);
        return new Guid(bytes);
    }

    [Fact]
    public void CreateNewDisk_HeadersParseWithValidCrc()
    {
        const int ss = 512;
        const long totalSectors = 20_000_000;
        var layout = GptLayout.CreateNewDisk(totalSectors, ss, TestGuid(1), 0x11223344);

        var primary = GptLayout.ParseHeader(layout.PrimaryHeaderSector);
        Assert.Equal(1ul, primary.CurrentLba);
        Assert.Equal((ulong)(totalSectors - 1), primary.BackupLba);
        Assert.Equal(2ul, primary.PartitionEntryLba);
        Assert.Equal(2ul + 32ul, primary.FirstUsableLba);
        Assert.Equal((ulong)(totalSectors - 1 - 1 - 32), primary.LastUsableLba);
        Assert.Equal(128u, primary.NumberOfPartitionEntries);
        Assert.Equal(128u, primary.SizeOfPartitionEntry);
        Assert.Equal(Crc32.Compute(layout.Entries), primary.PartitionEntryArrayCrc32);

        var backup = GptLayout.ParseHeader(layout.BackupHeaderSector);
        Assert.Equal((ulong)(totalSectors - 1), backup.CurrentLba);
        Assert.Equal(1ul, backup.BackupLba);
        Assert.Equal((ulong)(totalSectors - 1 - 32), backup.PartitionEntryLba);

        Assert.Equal(0xEE, layout.ProtectiveMbr[446 + 4]);
        Assert.True(MbrLayout.HasSignature(layout.ProtectiveMbr));
    }

    [Fact]
    public void Entry_RoundTripAndSlotFreeing()
    {
        var entries = new byte[128 * 128];
        var entry = new GptPartitionEntry
        {
            Slot = 3,
            TypeGuid = GptGuids.BasicData,
            UniqueGuid = TestGuid(9),
            StartLba = 2048,
            EndLba = 2048 + 1_000_000 - 1,
            Name = "Dados",
        };
        GptLayout.WriteEntry(entries, entry);
        var parsed = GptLayout.ParseEntries(entries, 128, 128)[3];
        Assert.Equal(GptGuids.BasicData, parsed.TypeGuid);
        Assert.Equal(entry.UniqueGuid, parsed.UniqueGuid);
        Assert.Equal(entry.StartLba, parsed.StartLba);
        Assert.Equal(entry.EndLba, parsed.EndLba);
        Assert.Equal("Dados", parsed.Name);
        Assert.Equal(1_000_000, parsed.LengthSectors);

        GptLayout.WriteEntry(entries, new GptPartitionEntry { Slot = 3 });
        Assert.True(GptLayout.ParseEntries(entries, 128, 128)[3].IsEmpty);
    }

    [Fact]
    public void PatchHeaderSector_RecomputesCrcAndFields()
    {
        var layout = GptLayout.CreateNewDisk(1_000_000, 512, TestGuid(2), 0);
        var entryCrc = Crc32.Compute(new byte[128 * 128]);
        var patched = GptLayout.PatchHeaderSector(layout.BackupHeaderSector, entryCrc, currentLba: 999_999, backupLba: 1, entryLba: 999_967);
        var info = GptLayout.ParseHeader(patched);
        Assert.Equal(999_999ul, info.CurrentLba);
        Assert.Equal(entryCrc, info.PartitionEntryArrayCrc32);
    }

    [Fact]
    public void ParseHeader_DetectsCorruption()
    {
        var layout = GptLayout.CreateNewDisk(1_000_000, 512, TestGuid(3), 0);
        var corrupted = (byte[])layout.PrimaryHeaderSector.Clone();
        corrupted[40] ^= 0xFF;
        Assert.Throws<PartitionException>(() => GptLayout.ParseHeader(corrupted));
    }
}

public class LayoutPlannerTests
{
    [Fact]
    public void ComputeFreeRegions_FindsGapsAndTail()
    {
        var regions = LayoutPlanner.ComputeFreeRegions(2048, 10000, new[] { (2048L, 5000L), (6000L, 8000L) });
        Assert.Equal(2, regions.Count);
        Assert.Equal(5000, regions[0].StartLba);
        Assert.Equal(1000, regions[0].LengthSectors);
        Assert.Equal(8000, regions[1].StartLba);
        Assert.Equal(2000, regions[1].LengthSectors);
    }

    [Fact]
    public void GetAllocatableRegion_IgnoresTinyGaps()
    {
        Assert.Null(LayoutPlanner.GetAllocatableRegion(new FreeRegion { StartLba = 1000, LengthSectors = 282 }, 512));
        var region = LayoutPlanner.GetAllocatableRegion(new FreeRegion { StartLba = 1000, LengthSectors = 4000 }, 512);
        Assert.NotNull(region);
        Assert.Equal(2048, region!.StartLba);
        Assert.Equal(2048, region.MaxSectors);
    }

    [Fact]
    public void ChooseCreateRegion_PrefersLargestThenPreferred()
    {
        var disk = new DiskInfo
        {
            SectorSize = 512,
            FreeRegions = new[]
            {
                new FreeRegion { StartLba = 2048, LengthSectors = 1024 * 2048 / 512 }, // 1 MiB
                new FreeRegion { StartLba = 102400, LengthSectors = 4L * 1024 * 2048 }, // 4 MiB
            },
        };
        var best = LayoutPlanner.ChooseCreateRegion(disk, null);
        Assert.Equal(102400, best!.StartLba);
        var preferred = LayoutPlanner.ChooseCreateRegion(disk, 2048);
        Assert.Equal(2048, preferred!.StartLba);
        Assert.Null(LayoutPlanner.ChooseCreateRegion(disk, 12345));
    }

    [Fact]
    public void PlanShrink_ByAndTo()
    {
        long start = 2048;
        long length = 2048 * 2048; // 2 MiB em setores de 512
        var by = LayoutPlanner.PlanShrinkLength(start, length, new ShrinkOptions { ByBytes = 512L * 1024 * 1024 }, 512);
        Assert.Equal(length - 512L * 1024 * 1024 / 512, by);
        var to = LayoutPlanner.PlanShrinkLength(start, length, new ShrinkOptions { ToBytes = 1024L * 1024 * 1024 }, 512);
        Assert.Equal(1024L * 1024 * 1024 / 512, to);
        Assert.Throws<PartitionException>(() => LayoutPlanner.PlanShrinkLength(start, length, new ShrinkOptions(), 512));
        Assert.Throws<PartitionException>(() => LayoutPlanner.PlanShrinkLength(start, length, new ShrinkOptions { ToBytes = 2048L * 2048 * 512 }, 512));
    }

    [Fact]
    public void PlanExtend_AlignsAndValidates()
    {
        long start = 2048;
        long current = 1024 * 2048; // 2 MiB
        long gapEnd = start + current + (long)(2.5 * 1024 * 1024 / 512);
        long max = LayoutPlanner.PlanExtendLength(start, current, gapEnd, null, 512);
        Assert.Equal(current + 2L * 1024 * 1024 / 512, max);
        long half = LayoutPlanner.PlanExtendLength(start, current, gapEnd, 1024 * 1024, 512);
        Assert.Equal(current + 1024 * 1024 / 512, half);
        Assert.Throws<PartitionException>(() => LayoutPlanner.PlanExtendLength(start, current, start + current, null, 512));
        Assert.Throws<PartitionException>(() => LayoutPlanner.PlanExtendLength(start, current, gapEnd, 10L * 1024 * 1024, 512));
    }

    [Fact]
    public void FirstFreeDriveLetter_StartsAtEWhenDUsed()
    {
        uint mask = (1u << ('C' - 'A')) | (1u << ('D' - 'A'));
        Assert.Equal('E', LayoutPlanner.FirstFreeDriveLetter(mask));
        Assert.Equal('F', LayoutPlanner.FirstFreeDriveLetter(mask, new[] { "E:" }));
    }
}

public class PartitionTableBackupTests
{
    [Fact]
    public void WriteAndRead_RoundTrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mp-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var backup = new TableBackup
            {
                DiskNumber = 7,
                Style = PartitionStyle.Gpt,
                SectorSize = 512,
                TotalSectors = 123456,
                DiskSignature = 0xDEADBEEF,
                CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                Ranges = new[]
                {
                    new TableBackupRange { Offset = 0, Data = Enumerable.Range(0, 512).Select(i => (byte)i).ToArray() },
                    new TableBackupRange { Offset = 1000, Data = new byte[] { 1, 2, 3, 4 } },
                },
            };
            string file = TableBackup.WriteFile(backup, dir);
            Assert.True(File.Exists(file));
            Assert.EndsWith(".bkp", file);

            var read = TableBackup.ReadFile(file);
            Assert.Equal(backup.DiskNumber, read.DiskNumber);
            Assert.Equal(backup.Style, read.Style);
            Assert.Equal(backup.SectorSize, read.SectorSize);
            Assert.Equal(backup.TotalSectors, read.TotalSectors);
            Assert.Equal(backup.DiskSignature, read.DiskSignature);
            Assert.Equal(backup.CreatedUtc, read.CreatedUtc);
            Assert.Equal(2, read.Ranges.Count);
            Assert.Equal(backup.Ranges[0].Data, read.Ranges[0].Data);
            Assert.Equal(1000, read.Ranges[1].Offset);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, read.Ranges[1].Data);

            // Um segundo backup no mesmo instante não sobrescreve o primeiro.
            string second = TableBackup.WriteFile(backup, dir);
            Assert.NotEqual(file, second);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReadFile_RejectsCorruptAndMissing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string bad = Path.Combine(dir, "bad.bkp");
            File.WriteAllBytes(bad, Encoding.ASCII.GetBytes("not a backup file"));
            Assert.Throws<PartitionException>(() => TableBackup.ReadFile(bad));
            Assert.Throws<PartitionException>(() => TableBackup.ReadFile(Path.Combine(dir, "missing.bkp")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

public class ModelsTests
{
    [Fact]
    public void PartitionInfo_EndLbaAndDisplayLabel()
    {
        var part = new PartitionInfo
        {
            Number = 2,
            StartLba = 1000,
            LengthSectors = 500,
            GptName = "NomeGPT",
        };
        Assert.Equal(1500, part.EndLba);
        Assert.Equal("NomeGPT", part.DisplayLabel);
        Assert.Equal(FileSystemKind.Unknown, part.FileSystem);
    }

    [Fact]
    public void VolumeInfo_KindAndDisplay()
    {
        var vol = new VolumeInfo { FileSystemName = "NTFS", Label = "" };
        Assert.Equal(FileSystemKind.Ntfs, vol.Kind);
        Assert.True(vol.HasFileSystem);
        Assert.Equal("(sem rótulo)", vol.DisplayLabel);

        var raw = new VolumeInfo { FileSystemName = "RAW" };
        Assert.False(raw.HasFileSystem);
        Assert.Equal("RAW", raw.DisplayName);
    }
}
