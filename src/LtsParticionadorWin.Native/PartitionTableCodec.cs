using System.Buffers.Binary;
using System.Text;
using LtsParticionadorWin.Core;

namespace LtsParticionadorWin.Native;

internal sealed class RawPartition
{
    public int Slot { get; init; }
    public int Number { get; init; }
    public long StartLba { get; init; }
    public long LengthSectors { get; init; }
    public byte MbrType { get; init; }
    public bool IsActive { get; init; }
    public bool IsExtended { get; init; }
    public Guid GptType { get; init; }
    public Guid GptUnique { get; init; }
    public ulong GptAttributes { get; init; }
    public string GptName { get; init; } = "";
    public long EndLba => StartLba + LengthSectors;
}

internal sealed class RawTable
{
    public PartitionStyle Style { get; set; }
    public int SectorSize { get; set; }
    public long TotalSectors { get; set; }
    public uint DiskSignature { get; set; }
    public byte[] Sector0 { get; set; } = Array.Empty<byte>();
    public GptHeaderInfo? GptHeader { get; set; }
    public byte[]? GptHeaderSector { get; set; }
    public byte[]? GptEntries { get; set; }
    public byte[]? GptBackupHeaderSector { get; set; }
    public string? Error { get; set; }
    public List<RawPartition> Partitions { get; } = new();

    public RawPartition? FindByNumber(int number) => Partitions.FirstOrDefault(p => p.Number == number);
    public RawPartition? FindByStartLba(long startLba) => Partitions.FirstOrDefault(p => p.StartLba == startLba);
}

internal sealed class DriveLayoutPartition
{
    public int Style { get; init; }
    public long StartOffset { get; init; }
    public long Length { get; init; }
    public int Number { get; init; }
    public byte MbrType { get; init; }
    public bool MbrBoot { get; init; }
    public Guid GptType { get; init; }
    public Guid GptId { get; init; }
    public string GptName { get; init; } = "";
}

internal sealed class DriveLayoutInfo
{
    public int Style { get; init; }
    public int Count { get; init; }
    public uint MbrSignature { get; init; }
    public Guid GptDiskId { get; init; }
    public long GptUsableStart { get; init; }
    public long GptUsableLength { get; init; }
    public int GptMaxPartitions { get; init; }
    public List<DriveLayoutPartition> Partitions { get; } = new();
}

internal static class PartitionTableCodec
{
    public const int LayoutHeaderSize = 48;
    public const int LayoutEntrySize = 144;

    private static readonly Guid ZeroGuid = Guid.Empty;

    public static RawTable Read(DeviceHandle disk, long totalSectors, int sectorSize)
    {
        var table = new RawTable { SectorSize = sectorSize, TotalSectors = totalSectors };
        var sector0 = disk.ReadBytes(0, sectorSize);
        table.Sector0 = sector0;

        if (!MbrLayout.HasSignature(sector0))
        {
            table.Style = PartitionStyle.Raw;
            return table;
        }

        table.DiskSignature = MbrLayout.GetDiskSignature(sector0);
        var entries = MbrLayout.Parse(sector0);
        bool hasProtective = entries.Any(e => !e.IsEmpty && e.Type == 0xEE);
        if (hasProtective)
        {
            try
            {
                ReadGpt(disk, table, sectorSize);
                return table;
            }
            catch (Exception ex) when (ex is PartitionException or IOException or ArgumentException)
            {
                table.Style = PartitionStyle.Raw;
                table.Error = ex.Message;
                table.Partitions.Clear();
                return table;
            }
        }

        table.Style = PartitionStyle.Mbr;
        foreach (var entry in entries)
        {
            if (entry.IsEmpty) continue;
            table.Partitions.Add(new RawPartition
            {
                Slot = entry.Slot,
                Number = entry.Slot + 1,
                StartLba = entry.StartLba,
                LengthSectors = entry.LengthSectors,
                MbrType = entry.Type,
                IsActive = entry.IsActive,
                IsExtended = entry.IsExtended,
            });
        }
        return table;
    }

    private static void ReadGpt(DeviceHandle disk, RawTable table, int sectorSize)
    {
        long headerOffset = sectorSize;
        if ((long)table.TotalSectors <= 2)
            throw new PartitionException("Disco pequeno demais para GPT.");

        var headerSector = disk.ReadBytes(headerOffset, sectorSize);
        var header = GptLayout.ParseHeader(headerSector);

        long entryBytesLong = (long)header.NumberOfPartitionEntries * header.SizeOfPartitionEntry;
        if (header.NumberOfPartitionEntries == 0 || header.NumberOfPartitionEntries > 4096 || entryBytesLong <= 0 || entryBytesLong > 4 * 1024 * 1024)
            throw new PartitionException($"Tabela GPT com dimensões não suportadas ({header.NumberOfPartitionEntries} entradas de {header.SizeOfPartitionEntry} bytes).");

        var entries = disk.ReadBytes((long)header.PartitionEntryLba * sectorSize, (int)entryBytesLong);
        uint crc = Crc32.Compute(entries);
        if (crc != header.PartitionEntryArrayCrc32)
            throw new PartitionException("Tabela GPT inválida: CRC das entradas não confere.");

        int entrySectors = GptLayout.GetEntryArraySectorCount(header, sectorSize);
        if ((ulong)header.PartitionEntryLba + (ulong)entrySectors > header.BackupLba)
            throw new PartitionException("Tabela GPT inválida: área de entradas primária sobrepõe o cabeçalho de backup.");
        if ((long)header.BackupLba >= table.TotalSectors)
            throw new PartitionException("Tabela GPT inválida: LBA de backup fora do disco.");

        byte[] backupHeaderSector;
        var rawBackup = disk.ReadBytes((long)header.BackupLba * sectorSize, sectorSize);
        try
        {
            var backupInfo = GptLayout.ParseHeader(rawBackup);
            if (backupInfo.CurrentLba == header.BackupLba)
            {
                backupHeaderSector = rawBackup;
            }
            else
            {
                backupHeaderSector = SynthesizeBackupHeader(header, entrySectors, sectorSize);
            }
        }
        catch (PartitionException)
        {
            backupHeaderSector = SynthesizeBackupHeader(header, entrySectors, sectorSize);
        }

        var parsed = GptLayout.ParseEntries(entries, (int)header.NumberOfPartitionEntries, (int)header.SizeOfPartitionEntry);
        table.Style = PartitionStyle.Gpt;
        table.GptHeader = header;
        table.GptHeaderSector = headerSector;
        table.GptEntries = entries;
        table.GptBackupHeaderSector = backupHeaderSector;
        foreach (var p in parsed)
        {
            if (p.IsEmpty) continue;
            table.Partitions.Add(new RawPartition
            {
                Slot = p.Slot,
                Number = p.Slot + 1,
                StartLba = (long)p.StartLba,
                LengthSectors = p.LengthSectors,
                GptType = p.TypeGuid,
                GptUnique = p.UniqueGuid,
                GptAttributes = p.Attributes,
                GptName = p.Name,
            });
        }
    }

    private static byte[] SynthesizeBackupHeader(GptHeaderInfo primary, int entrySectors, int sectorSize)
    {
        ulong backupEntriesLba = primary.BackupLba - (ulong)entrySectors;
        var info = new GptHeaderInfo
        {
            Revision = primary.Revision,
            HeaderSize = primary.HeaderSize,
            CurrentLba = primary.BackupLba,
            BackupLba = primary.CurrentLba,
            FirstUsableLba = primary.FirstUsableLba,
            LastUsableLba = primary.LastUsableLba,
            DiskGuid = primary.DiskGuid,
            PartitionEntryLba = backupEntriesLba,
            NumberOfPartitionEntries = primary.NumberOfPartitionEntries,
            SizeOfPartitionEntry = primary.SizeOfPartitionEntry,
            PartitionEntryArrayCrc32 = primary.PartitionEntryArrayCrc32,
        };
        return GptLayout.SerializeHeaderSector(info, sectorSize);
    }

    public static long GetGptBackupEntriesLba(RawTable table)
    {
        var header = table.GptHeader ?? throw new PartitionException("Cabeçalho GPT ausente.");
        int entrySectors = GptLayout.GetEntryArraySectorCount(header, table.SectorSize);
        return (long)(header.BackupLba - (ulong)entrySectors);
    }

    /// <summary>
    /// Monta a lista de gravações (offset, bytes) para atualizar as entradas GPT: entradas de backup,
    /// cabeçalho de backup, entradas primárias e cabeçalho primário — nessa ordem.
    /// </summary>
    public static IReadOnlyList<(long Offset, byte[] Data)> BuildGptWrites(RawTable table, byte[] newEntries)
    {
        var header = table.GptHeader ?? throw new PartitionException("Cabeçalho GPT ausente.");
        if (table.GptHeaderSector is null || table.GptBackupHeaderSector is null)
            throw new PartitionException("Estruturas GPT não carregadas.");

        int sectorSize = table.SectorSize;
        int entrySectors = GptLayout.GetEntryArraySectorCount(header, sectorSize);
        int expectedBytes = (int)(header.NumberOfPartitionEntries * header.SizeOfPartitionEntry);
        if (newEntries.Length != expectedBytes)
            throw new PartitionException("Tamanho da tabela de entradas GPT mudou inesperadamente.");

        uint entriesCrc = Crc32.Compute(newEntries);
        long backupEntriesLba = (long)(header.BackupLba - (ulong)entrySectors);
        ulong backupEntriesLbaFromBackup = backupEntriesLba > 0 ? (ulong)backupEntriesLba : 0;
        try
        {
            var backupInfo = GptLayout.ParseHeader(table.GptBackupHeaderSector);
            backupEntriesLbaFromBackup = backupInfo.PartitionEntryLba;
        }
        catch (PartitionException)
        {
            // usa o valor calculado a partir do primário
        }
        if (backupEntriesLbaFromBackup != (ulong)backupEntriesLba)
            backupEntriesLbaFromBackup = (ulong)backupEntriesLba;

        byte[] primaryHeader = GptLayout.PatchHeaderSector(table.GptHeaderSector, entriesCrc);

        byte[] backupHeader;
        try
        {
            var backupInfo = GptLayout.ParseHeader(table.GptBackupHeaderSector);
            if (backupInfo.CurrentLba == header.BackupLba && backupInfo.BackupLba == header.CurrentLba && backupInfo.PartitionEntryLba == backupEntriesLbaFromBackup)
            {
                backupHeader = GptLayout.PatchHeaderSector(table.GptBackupHeaderSector, entriesCrc);
            }
            else
            {
                backupHeader = SynthesizeBackupHeader(header, entrySectors, sectorSize);
            }
        }
        catch (PartitionException)
        {
            backupHeader = SynthesizeBackupHeader(header, entrySectors, sectorSize);
        }

        return new (long, byte[])[]
        {
            (backupEntriesLba * sectorSize, newEntries),
            ((long)header.BackupLba * sectorSize, backupHeader),
            ((long)header.PartitionEntryLba * sectorSize, newEntries),
            (sectorSize, primaryHeader),
        };
    }

    /// <summary>Atualiza uma entrada GPT (cópia nova do array de entradas) a partir de uma entrada editada.</summary>
    public static byte[] WithGptEntry(RawTable table, GptPartitionEntry entry)
    {
        var entries = (byte[])(table.GptEntries ?? throw new PartitionException("Entradas GPT não carregadas.")).Clone();
        GptLayout.WriteEntry(entries, entry);
        return entries;
    }

    public static GptPartitionEntry ToGptEntry(RawPartition partition, long? newLengthSectors = null, string? overrideName = null) => new()
    {
        Slot = partition.Slot,
        TypeGuid = partition.GptType,
        UniqueGuid = partition.GptUnique,
        StartLba = (ulong)partition.StartLba,
        EndLba = (ulong)(partition.StartLba + (newLengthSectors ?? partition.LengthSectors) - 1),
        Attributes = partition.GptAttributes,
        Name = overrideName ?? partition.GptName,
    };

    public static int FindFreeGptSlot(byte[] entries, int entryCount, int entrySize)
    {
        for (int slot = 0; slot < entryCount; slot++)
        {
            int offset = slot * entrySize;
            if (entries.AsSpan(offset, 16).SequenceEqual(ZeroGuid.ToByteArray()))
                return slot;
        }
        return -1;
    }

    public static DriveLayoutInfo? TryGetDriveLayout(DeviceHandle disk)
    {
        var buffer = disk.TryIoctlVariable(NativeMethods.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 4096, 32 * 1024 * 1024);
        if (buffer is null || buffer.Length < LayoutHeaderSize) return null;

        int style = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4, 4));
        if (count < 0 || count > 1024) return null;
        if (LayoutHeaderSize + count * LayoutEntrySize > buffer.Length) return null;

        var info = new DriveLayoutInfo
        {
            Style = style,
            Count = count,
            MbrSignature = style == 0 ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8, 4)) : 0,
            GptDiskId = style == 1 ? new Guid(buffer.AsSpan(8, 16)) : Guid.Empty,
            GptUsableStart = style == 1 ? BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(24, 8)) : 0,
            GptUsableLength = style == 1 ? BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(32, 8)) : 0,
            GptMaxPartitions = style == 1 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(40, 4)) : 0,
        };

        for (int i = 0; i < count; i++)
        {
            int o = LayoutHeaderSize + i * LayoutEntrySize;
            int pstyle = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(o, 4));
            long start = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(o + 8, 8));
            long length = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(o + 16, 8));
            int number = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(o + 24, 4));
            if (pstyle == 0)
            {
                info.Partitions.Add(new DriveLayoutPartition
                {
                    Style = pstyle,
                    StartOffset = start,
                    Length = length,
                    Number = number,
                    MbrType = buffer[o + 32],
                    MbrBoot = buffer[o + 33] != 0,
                });
            }
            else
            {
                string name = Encoding.Unicode.GetString(buffer, o + 72, 72).TrimEnd('\0');
                info.Partitions.Add(new DriveLayoutPartition
                {
                    Style = pstyle,
                    StartOffset = start,
                    Length = length,
                    Number = number,
                    GptType = new Guid(buffer.AsSpan(o + 32, 16)),
                    GptId = new Guid(buffer.AsSpan(o + 48, 16)),
                    GptName = name,
                });
            }
        }
        return info;
    }
}
