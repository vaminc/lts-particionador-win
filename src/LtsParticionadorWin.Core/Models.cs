namespace LtsParticionadorWin.Core;

public enum PartitionStyle
{
    Mbr = 0,
    Gpt = 1,
    Raw = 2,
}

public enum FileSystemKind
{
    Unknown,
    Raw,
    Ntfs,
    Refs,
    ExFat,
    Fat32,
    Fat,
}

public enum LetterMode
{
    Auto,
    None,
    Specific,
}

public static class FileSystemKinds
{
    public static string CliName(this FileSystemKind kind) => kind switch
    {
        FileSystemKind.Ntfs => "ntfs",
        FileSystemKind.ExFat => "exfat",
        FileSystemKind.Fat32 => "fat32",
        FileSystemKind.Refs => "refs",
        _ => "raw",
    };

    public static string DisplayName(this FileSystemKind kind) => kind switch
    {
        FileSystemKind.Ntfs => "NTFS",
        FileSystemKind.ExFat => "exFAT",
        FileSystemKind.Fat32 => "FAT32",
        FileSystemKind.Refs => "ReFS",
        FileSystemKind.Raw => "Sem formatação",
        _ => "Desconhecido",
    };

    public static string FormatComName(this FileSystemKind kind) => kind switch
    {
        FileSystemKind.Ntfs => "NTFS",
        FileSystemKind.ExFat => "exFAT",
        FileSystemKind.Fat32 => "FAT32",
        _ => throw new PartitionException($"Sistema de arquivos não suportado para formatação: {kind}."),
    };

    public static int MaxLabelLength(this FileSystemKind kind) => kind switch
    {
        FileSystemKind.Ntfs => 32,
        FileSystemKind.ExFat => 11,
        FileSystemKind.Fat32 => 11,
        _ => 32,
    };

    public static bool TryParse(string? text, out FileSystemKind kind)
    {
        kind = FileSystemKind.Unknown;
        if (string.IsNullOrWhiteSpace(text)) return false;
        switch (text.Trim().ToLowerInvariant().Replace(" ", ""))
        {
            case "ntfs": kind = FileSystemKind.Ntfs; return true;
            case "refs": kind = FileSystemKind.Refs; return true;
            case "exfat": kind = FileSystemKind.ExFat; return true;
            case "fat32": kind = FileSystemKind.Fat32; return true;
            case "fat": kind = FileSystemKind.Fat; return true;
            case "raw":
            case "none":
            case "semformatação":
            case "semformatacao": kind = FileSystemKind.Raw; return true;
            default: return false;
        }
    }

    public static FileSystemKind FromVolumeName(string? fsName)
    {
        if (string.IsNullOrWhiteSpace(fsName)) return FileSystemKind.Unknown;
        return fsName.Trim().ToUpperInvariant() switch
        {
            "NTFS" => FileSystemKind.Ntfs,
            "REFS" => FileSystemKind.Refs,
            "EXFAT" => FileSystemKind.ExFat,
            "FAT32" => FileSystemKind.Fat32,
            "FAT" or "FAT16" => FileSystemKind.Fat,
            "RAW" => FileSystemKind.Raw,
            _ => FileSystemKind.Unknown,
        };
    }
}

public sealed class PartitionInfo
{
    public int Number { get; init; }
    public long StartLba { get; init; }
    public long LengthSectors { get; init; }
    public long StartOffset { get; init; }
    public long Length { get; init; }
    public byte MbrType { get; init; }
    public bool IsActive { get; init; }
    public Guid GptTypeGuid { get; init; }
    public Guid GptUniqueGuid { get; init; }
    public string GptName { get; init; } = "";
    public bool IsProtected { get; init; }
    public string TypeDisplay { get; init; } = "";
    public VolumeInfo? Volume { get; init; }

    public long EndLba => StartLba + LengthSectors;
    public long EndOffset => StartOffset + Length;
    public FileSystemKind FileSystem => Volume?.Kind ?? FileSystemKind.Unknown;
    public bool HasLetter => Volume?.DriveLetter is not null;
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Volume?.Label)
        ? Volume!.Label
        : !string.IsNullOrWhiteSpace(GptName) ? GptName : "";
}

public sealed class VolumeInfo
{
    public string GuidPath { get; init; } = "";
    public string DevicePath { get; init; } = "";
    public int DiskNumber { get; init; }
    public int ExtentCount { get; init; }
    public long StartOffset { get; init; }
    public long ExtentLength { get; init; }
    public string Label { get; init; } = "";
    public string FileSystemName { get; init; } = "";
    public string SerialNumber { get; init; } = "";
    public IReadOnlyList<string> DriveLetters { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MountPoints { get; init; } = Array.Empty<string>();
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long NtfsNumberSectors { get; init; }
    public long NtfsTotalClusters { get; init; }
    public long NtfsFreeClusters { get; init; }
    public int BytesPerSector { get; init; }
    public int BytesPerCluster { get; init; }
    public bool IsSystem { get; init; }

    public string? DriveLetter => DriveLetters.Count > 0 ? DriveLetters[0] : null;
    public bool IsNtfs => FileSystemName.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
    public bool IsRefs => FileSystemName.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
    public bool HasFileSystem => !string.IsNullOrEmpty(FileSystemName)
        && !FileSystemName.Equals("RAW", StringComparison.OrdinalIgnoreCase);
    public FileSystemKind Kind => FileSystemKinds.FromVolumeName(FileSystemName);
    public string DisplayName => HasFileSystem ? FileSystemName : "RAW";
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? "(sem rótulo)" : Label;
}

public sealed class FreeRegion
{
    public long StartLba { get; init; }
    public long LengthSectors { get; init; }
    public long EndLba => StartLba + LengthSectors;
}

public sealed class AllocatableRegion
{
    public long StartLba { get; init; }
    public long MaxSectors { get; init; }
    public long EndLba => StartLba + MaxSectors;
}

public sealed class DiskInfo
{
    public int Number { get; init; }
    public string Path { get; init; } = "";
    public string Model { get; init; } = "";
    public string Serial { get; init; } = "";
    public string BusType { get; init; } = "";
    public long SizeBytes { get; init; }
    public int SectorSize { get; init; }
    public long TotalSectors { get; init; }
    public PartitionStyle Style { get; init; }
    public uint DiskSignature { get; init; }
    public Guid GptDiskGuid { get; init; }
    public long UsableStartLba { get; init; }
    public long UsableEndLba { get; init; }
    public IReadOnlyList<PartitionInfo> Partitions { get; init; } = Array.Empty<PartitionInfo>();
    public IReadOnlyList<FreeRegion> FreeRegions { get; init; } = Array.Empty<FreeRegion>();
    public bool IsSystemDisk { get; init; }

    public string StyleDisplay => Style switch
    {
        PartitionStyle.Mbr => "MBR",
        PartitionStyle.Gpt => "GPT",
        _ => "RAW",
    };

    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? $"Disco {Number}" : Model;
    public long FreeBytes => FreeRegions.Sum(r => r.LengthSectors) * SectorSize;
}

public sealed class CreatePartitionOptions
{
    public long? FreeRegionStartLba { get; init; }
    public long? SizeBytes { get; init; }
    public FileSystemKind FileSystem { get; init; } = FileSystemKind.Ntfs;
    public string Label { get; init; } = "";
    public LetterMode LetterMode { get; init; } = LetterMode.Auto;
    public char? Letter { get; init; }
    public bool QuickFormat { get; init; } = true;
}

public sealed class ShrinkOptions
{
    public long? ByBytes { get; init; }
    public long? ToBytes { get; init; }
}

public sealed class ExtendOptions
{
    public long? ByBytes { get; init; }
}

public sealed class FormatOptions
{
    public FileSystemKind FileSystem { get; init; } = FileSystemKind.Ntfs;
    public string Label { get; init; } = "";
    public bool Quick { get; init; } = true;
}

public sealed class OperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<string> Log { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> BackupFiles { get; init; } = Array.Empty<string>();
}

public sealed class PartitionException : Exception
{
    public PartitionException(string message) : base(message) { }
    public PartitionException(string message, Exception inner) : base(message, inner) { }
}
