using LtsParticionadorWin.Core;

namespace LtsParticionadorWin.App;

/// <summary>
/// Discos fictícios usados apenas para capturar imagens de demonstração da interface
/// (--screenshot ... --demo). Nenhum dado real do computador é usado.
/// </summary>
internal static class DemoData
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;
    private const int SectorSize = 512;
    private const long SectorsPerMiB = MiB / SectorSize;

    public static IReadOnlyList<DiskInfo> CreateDisks()
    {
        long total512 = 512 * GiB / SectorSize;

        var efiStart = 1L * SectorsPerMiB;
        long efiLen = 512 * SectorsPerMiB;
        var winStart = efiStart + efiLen;
        long winLen = 200 * 1024 * SectorsPerMiB;
        var dataStart = winStart + winLen;
        long dataLen = 260 * 1024 * SectorsPerMiB;
        var freeStart = dataStart + dataLen;
        long freeLen = total512 - freeStart;

        var disk0 = new DiskInfo
        {
            Number = 0,
            Path = @"\\.\PhysicalDrive0",
            Model = "SSD Exemplo 512 GB",
            Serial = "",
            BusType = "NVMe",
            SizeBytes = 512 * GiB,
            SectorSize = SectorSize,
            TotalSectors = total512,
            Style = PartitionStyle.Gpt,
            GptDiskGuid = new Guid("11111111-2222-3333-4444-555555555555"),
            UsableStartLba = 1 * SectorsPerMiB,
            UsableEndLba = total512,
            IsSystemDisk = true,
            Partitions = new[]
            {
                MakeGptPartition(1, efiStart, efiLen, "Sistema EFI", GptGuids.EfiSystem, "EFI",
                    "Sistema", "FAT32", null, isSystem: true, isProtected: true,
                    freeBytes: 420 * MiB, isNtfs: false),
                MakeGptPartition(2, winStart, winLen, "Básico", GptGuids.BasicData, "Windows",
                    "Windows", "NTFS", "C", isSystem: true, isProtected: true,
                    freeBytes: 62 * GiB, isNtfs: true),
                MakeGptPartition(3, dataStart, dataLen, "Básico", GptGuids.BasicData, "Dados",
                    "Dados", "NTFS", "D", isSystem: false, isProtected: false,
                    freeBytes: 180 * GiB, isNtfs: true),
            },
            FreeRegions = new[]
            {
                new FreeRegion { StartLba = freeStart, LengthSectors = freeLen },
            },
        };

        long total1tb = 1L * 1024 * 1024 * 1024 * 1024 / SectorSize;
        long mbrStart = 1 * SectorsPerMiB;
        long mbrPartLen = 900 * 1024 * SectorsPerMiB;
        long mbrFreeStart = mbrStart + mbrPartLen;
        long mbrFreeLen = total1tb - mbrFreeStart;
        var disk1 = new DiskInfo
        {
            Number = 1,
            Path = @"\\.\PhysicalDrive1",
            Model = "HD Externo Exemplo 1 TB",
            Serial = "",
            BusType = "USB",
            SizeBytes = 1L * 1024 * GiB,
            SectorSize = SectorSize,
            TotalSectors = total1tb,
            Style = PartitionStyle.Mbr,
            DiskSignature = 0x1234ABCD,
            UsableStartLba = mbrStart,
            UsableEndLba = total1tb,
            IsSystemDisk = false,
            Partitions = new[]
            {
                MakeMbrPartition(1, mbrStart, mbrPartLen, "Arquivos", "NTFS", "E",
                    isActive: false, isSystem: false, isProtected: false,
                    freeBytes: 512 * GiB, isNtfs: true),
            },
            FreeRegions = new[]
            {
                new FreeRegion { StartLba = mbrFreeStart, LengthSectors = mbrFreeLen },
            },
        };

        var disk2 = new DiskInfo
        {
            Number = 2,
            Path = @"\\.\PhysicalDrive2",
            Model = "Pendrive Exemplo 32 GB",
            Serial = "",
            BusType = "USB",
            SizeBytes = 32 * GiB,
            SectorSize = SectorSize,
            TotalSectors = 32 * GiB / SectorSize,
            Style = PartitionStyle.Raw,
            UsableStartLba = 0,
            UsableEndLba = 0,
            IsSystemDisk = false,
        };

        return new[] { disk0, disk1, disk2 };
    }

    private static PartitionInfo MakeGptPartition(
        int number, long startLba, long lengthSectors, string typeDisplay,
        Guid gptType, string gptName, string? label, string? fs, string? letter,
        bool isSystem, bool isProtected, long freeBytes, bool isNtfs)
    {
        long length = lengthSectors * SectorSize;
        VolumeInfo? volume = fs is null
            ? null
            : new VolumeInfo
            {
                Label = label ?? "",
                FileSystemName = fs,
                SerialNumber = "00000000",
                DriveLetters = letter is null ? Array.Empty<string>() : new[] { letter },
                TotalBytes = length,
                FreeBytes = Math.Min(freeBytes, length),
                NtfsNumberSectors = isNtfs ? lengthSectors : 0,
                NtfsTotalClusters = isNtfs ? length / 4096 : 0,
                NtfsFreeClusters = isNtfs ? Math.Min(freeBytes, length) / 4096 : 0,
                BytesPerSector = SectorSize,
                BytesPerCluster = 4096,
                IsSystem = isSystem,
            };
        return new PartitionInfo
        {
            Number = number,
            StartLba = startLba,
            LengthSectors = lengthSectors,
            StartOffset = startLba * SectorSize,
            Length = length,
            GptTypeGuid = gptType,
            GptUniqueGuid = new Guid(number, 0x2222, 0x3333, 0x44, 0x44,
                0x55, 0x55, 0x55, 0x55, 0x55, (byte)number),
            GptName = gptName,
            IsProtected = isProtected,
            TypeDisplay = typeDisplay,
            Volume = volume,
        };
    }

    private static PartitionInfo MakeMbrPartition(
        int number, long startLba, long lengthSectors, string label, string fs, string letter,
        bool isActive, bool isSystem, bool isProtected, long freeBytes, bool isNtfs)
    {
        long length = lengthSectors * SectorSize;
        return new PartitionInfo
        {
            Number = number,
            StartLba = startLba,
            LengthSectors = lengthSectors,
            StartOffset = startLba * SectorSize,
            Length = length,
            MbrType = 0x07,
            IsActive = isActive,
            IsProtected = isProtected,
            TypeDisplay = "NTFS / IFS",
            Volume = new VolumeInfo
            {
                Label = label,
                FileSystemName = fs,
                SerialNumber = "00000000",
                DriveLetters = new[] { letter },
                TotalBytes = length,
                FreeBytes = Math.Min(freeBytes, length),
                NtfsNumberSectors = isNtfs ? lengthSectors : 0,
                NtfsTotalClusters = isNtfs ? length / 4096 : 0,
                NtfsFreeClusters = isNtfs ? Math.Min(freeBytes, length) / 4096 : 0,
                BytesPerSector = SectorSize,
                BytesPerCluster = 4096,
                IsSystem = isSystem,
            },
        };
    }
}
