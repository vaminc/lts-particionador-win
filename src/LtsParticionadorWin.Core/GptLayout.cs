using System.Buffers.Binary;
using System.Text;

namespace LtsParticionadorWin.Core;

public static class GptGuids
{
    public static readonly Guid BasicData = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    public static readonly Guid EfiSystem = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid Msr = new("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    public static readonly Guid Recovery = new("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
    public static readonly Guid LdmMetadata = new("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3");
    public static readonly Guid LdmData = new("af9b60a0-1431-4f62-bc68-3311714a69ad");

    public static string DescribeType(Guid type)
    {
        if (type == BasicData) return "Dados básicos";
        if (type == EfiSystem) return "Sistema EFI";
        if (type == Msr) return "Reservado (MSR)";
        if (type == Recovery) return "Recuperação";
        if (type == LdmMetadata) return "Metadados LDM";
        if (type == LdmData) return "Dados LDM";
        return "Tipo GPT desconhecido";
    }

    /// <summary>Somente partições de dados básicos podem ser alteradas/excluídas pela ferramenta.</summary>
    public static bool IsBasicData(Guid type) => type == BasicData;
}

public sealed class GptHeaderInfo
{
    public uint Revision { get; init; }
    public uint HeaderSize { get; init; }
    public ulong CurrentLba { get; init; }
    public ulong BackupLba { get; init; }
    public ulong FirstUsableLba { get; init; }
    public ulong LastUsableLba { get; init; }
    public Guid DiskGuid { get; init; }
    public ulong PartitionEntryLba { get; init; }
    public uint NumberOfPartitionEntries { get; init; }
    public uint SizeOfPartitionEntry { get; init; }
    public uint PartitionEntryArrayCrc32 { get; init; }
}

public sealed class GptPartitionEntry
{
    public int Slot { get; set; }
    public Guid TypeGuid { get; set; }
    public Guid UniqueGuid { get; set; }
    public ulong StartLba { get; set; }
    public ulong EndLba { get; set; }
    public ulong Attributes { get; set; }
    public string Name { get; set; } = "";

    public bool IsEmpty => TypeGuid == Guid.Empty;
    public long LengthSectors => IsEmpty ? 0 : (long)(EndLba - StartLba + 1);
    public long EndLbaExclusive => (long)EndLba + 1;
}

public sealed class GptNewDiskLayout
{
    public required byte[] ProtectiveMbr { get; init; }
    public required byte[] PrimaryHeaderSector { get; init; }
    public required byte[] Entries { get; init; }
    public required ulong PrimaryEntriesLba { get; init; }
    public required byte[] BackupHeaderSector { get; init; }
    public required ulong BackupEntriesLba { get; init; }
    public required ulong BackupLba { get; init; }
    public required ulong FirstUsableLba { get; init; }
    public required ulong LastUsableLba { get; init; }
}

public static class GptLayout
{
    public const int HeaderSize = 92;
    public const int EntrySize = 128;
    public const int DefaultEntryCount = 128;
    public const uint ExpectedRevision = 0x00010000;

    private static readonly byte[] Signature = "EFI PART"u8.ToArray();
    private const int EntryArrayOffset = 56;

    public static bool IsGptHeader(byte[] sector)
    {
        if (sector.Length < HeaderSize) return false;
        return sector.AsSpan(0, 8).SequenceEqual(Signature);
    }

    public static GptHeaderInfo ParseHeader(byte[] sector)
    {
        if (!IsGptHeader(sector))
            throw new PartitionException("Cabeçalho GPT não encontrado (assinatura EFI PART ausente).");

        uint revision = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(8, 4));
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(12, 4));
        if (headerSize < HeaderSize || headerSize > sector.Length)
            throw new PartitionException($"Cabeçalho GPT inválido (tamanho {headerSize}).");

        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(16, 4));
        var copy = new byte[headerSize];
        Array.Copy(sector, copy, (int)headerSize);
        Array.Clear(copy, 16, 4);
        uint computed = Crc32.Compute(copy);
        if (computed != storedCrc)
            throw new PartitionException("Tabela GPT inválida: CRC do cabeçalho não confere.");

        var guidBytes = new byte[16];
        Array.Copy(sector, 56, guidBytes, 0, 16);
        return new GptHeaderInfo
        {
            Revision = revision,
            HeaderSize = headerSize,
            CurrentLba = BinaryPrimitives.ReadUInt64LittleEndian(sector.AsSpan(24, 8)),
            BackupLba = BinaryPrimitives.ReadUInt64LittleEndian(sector.AsSpan(32, 8)),
            FirstUsableLba = BinaryPrimitives.ReadUInt64LittleEndian(sector.AsSpan(40, 8)),
            LastUsableLba = BinaryPrimitives.ReadUInt64LittleEndian(sector.AsSpan(48, 8)),
            DiskGuid = new Guid(guidBytes),
            PartitionEntryLba = BinaryPrimitives.ReadUInt64LittleEndian(sector.AsSpan(72, 8)),
            NumberOfPartitionEntries = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(80, 4)),
            SizeOfPartitionEntry = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(84, 4)),
            PartitionEntryArrayCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(88, 4)),
        };
    }

    public static int GetEntryArraySectorCount(GptHeaderInfo header, int sectorSize)
    {
        long bytes = (long)header.NumberOfPartitionEntries * header.SizeOfPartitionEntry;
        return (int)((bytes + sectorSize - 1) / sectorSize);
    }

    public static int GetEntryArraySectorCount(int entryCount, int entrySize, int sectorSize)
    {
        long bytes = (long)entryCount * entrySize;
        return (int)((bytes + sectorSize - 1) / sectorSize);
    }

    public static byte[] PatchHeaderSector(byte[] originalSector, uint entryArrayCrc32,
        ulong? currentLba = null, ulong? backupLba = null, ulong? entryLba = null)
    {
        var info = ParseHeader(originalSector);
        var sector = (byte[])originalSector.Clone();
        if (currentLba is ulong cur) BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(24, 8), cur);
        if (backupLba is ulong bak) BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(32, 8), bak);
        if (entryLba is ulong ent) BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(72, 8), ent);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(88, 4), entryArrayCrc32);
        Array.Clear(sector, 16, 4);
        uint crc = Crc32.Compute(sector.AsSpan(0, (int)info.HeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(16, 4), crc);
        return sector;
    }

    public static byte[] SerializeHeaderSector(GptHeaderInfo header, int sectorSize)
    {
        if (sectorSize < HeaderSize) sectorSize = HeaderSize;
        var sector = new byte[sectorSize];
        Signature.CopyTo(sector, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(8, 4), header.Revision);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(12, 4), HeaderSize);
        // CRC em 16..19 fica zero durante o cálculo.
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(24, 8), header.CurrentLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(32, 8), header.BackupLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(40, 8), header.FirstUsableLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(48, 8), header.LastUsableLba);
        header.DiskGuid.ToByteArray().CopyTo(sector, 56);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(72, 8), header.PartitionEntryLba);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(80, 4), header.NumberOfPartitionEntries);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(84, 4), header.SizeOfPartitionEntry);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(88, 4), header.PartitionEntryArrayCrc32);
        uint crc = Crc32.Compute(sector.AsSpan(0, HeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(16, 4), crc);
        return sector;
    }

    public static List<GptPartitionEntry> ParseEntries(byte[] entryBytes, int entryCount, int entrySize)
    {
        if (entrySize != EntrySize)
            throw new PartitionException($"Tamanho de entrada GPT não suportado: {entrySize} bytes.");
        if (entryBytes.Length < entryCount * entrySize)
            throw new PartitionException("Tabela de entradas GPT truncada.");

        var entries = new List<GptPartitionEntry>(entryCount);
        for (int slot = 0; slot < entryCount; slot++)
        {
            int o = slot * entrySize;
            var type = new Guid(entryBytes.AsSpan(o, 16));
            var unique = new Guid(entryBytes.AsSpan(o + 16, 16));
            ulong start = BinaryPrimitives.ReadUInt64LittleEndian(entryBytes.AsSpan(o + 32, 8));
            ulong end = BinaryPrimitives.ReadUInt64LittleEndian(entryBytes.AsSpan(o + 40, 8));
            ulong attrs = BinaryPrimitives.ReadUInt64LittleEndian(entryBytes.AsSpan(o + 48, 8));
            string name = Encoding.Unicode.GetString(entryBytes, o + EntryArrayOffset, 72).TrimEnd('\0');
            entries.Add(new GptPartitionEntry
            {
                Slot = slot,
                TypeGuid = type,
                UniqueGuid = unique,
                StartLba = start,
                EndLba = end,
                Attributes = attrs,
                Name = name,
            });
        }
        return entries;
    }

    public static void WriteEntry(byte[] entryBytes, GptPartitionEntry entry)
    {
        int o = entry.Slot * EntrySize;
        if (o < 0 || o + EntrySize > entryBytes.Length)
            throw new PartitionException("Slot de entrada GPT fora do intervalo.");
        Array.Clear(entryBytes, o, EntrySize);
        if (entry.IsEmpty) return;
        entry.TypeGuid.ToByteArray().CopyTo(entryBytes, o);
        entry.UniqueGuid.ToByteArray().CopyTo(entryBytes, o + 16);
        BinaryPrimitives.WriteUInt64LittleEndian(entryBytes.AsSpan(o + 32, 8), entry.StartLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entryBytes.AsSpan(o + 40, 8), entry.EndLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entryBytes.AsSpan(o + 48, 8), entry.Attributes);
        string name = entry.Name ?? "";
        if (name.Length > 36) name = name[..36];
        var nameBytes = Encoding.Unicode.GetBytes(name);
        Array.Copy(nameBytes, 0, entryBytes, o + EntryArrayOffset, Math.Min(72, nameBytes.Length));
    }

    public static byte[] BuildEntryArray(IEnumerable<GptPartitionEntry> entries, int entryCount = DefaultEntryCount, int entrySize = EntrySize)
    {
        var buffer = new byte[entryCount * entrySize];
        foreach (var entry in entries)
            if (!entry.IsEmpty) WriteEntry(buffer, entry);
        return buffer;
    }

    public static GptNewDiskLayout CreateNewDisk(long totalSectors, int sectorSize, Guid diskGuid, uint diskSignature)
    {
        if (sectorSize < 512) sectorSize = 512;
        const int entryCount = DefaultEntryCount;
        const int entrySize = EntrySize;
        int entrySectors = GetEntryArraySectorCount(entryCount, entrySize, sectorSize);
        long backupLba = totalSectors - 1;
        long firstUsable = 2 + entrySectors;
        long lastUsable = backupLba - 1 - entrySectors;
        long backupEntriesLba = backupLba - entrySectors;

        if (lastUsable <= firstUsable + 1)
            throw new PartitionException("O disco é pequeno demais para uma tabela GPT.");

        var entries = new byte[entryCount * entrySize];
        uint entriesCrc = Crc32.Compute(entries);

        var primaryHeader = new GptHeaderInfo
        {
            Revision = ExpectedRevision,
            CurrentLba = 1,
            BackupLba = (ulong)backupLba,
            FirstUsableLba = (ulong)firstUsable,
            LastUsableLba = (ulong)lastUsable,
            DiskGuid = diskGuid,
            PartitionEntryLba = 2,
            NumberOfPartitionEntries = entryCount,
            SizeOfPartitionEntry = entrySize,
            PartitionEntryArrayCrc32 = entriesCrc,
        };
        var backupHeader = new GptHeaderInfo
        {
            Revision = ExpectedRevision,
            CurrentLba = (ulong)backupLba,
            BackupLba = 1,
            FirstUsableLba = (ulong)firstUsable,
            LastUsableLba = (ulong)lastUsable,
            DiskGuid = diskGuid,
            PartitionEntryLba = (ulong)backupEntriesLba,
            NumberOfPartitionEntries = entryCount,
            SizeOfPartitionEntry = entrySize,
            PartitionEntryArrayCrc32 = entriesCrc,
        };

        var protective = new byte[sectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(protective.AsSpan(440, 4), diskSignature);
        int o = MbrLayout.TableOffset;
        protective[o] = 0x00;
        protective[o + 1] = 0x00; protective[o + 2] = 0x02; protective[o + 3] = 0x00;
        protective[o + 4] = 0xEE;
        protective[o + 5] = 0xFE; protective[o + 6] = 0xFF; protective[o + 7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(protective.AsSpan(o + 8, 4), 1);
        uint size = (uint)Math.Min((ulong)Math.Max(0, totalSectors - 1), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(protective.AsSpan(o + 12, 4), size);
        MbrLayout.EnsureSignature(protective);

        return new GptNewDiskLayout
        {
            ProtectiveMbr = protective,
            PrimaryHeaderSector = SerializeHeaderSector(primaryHeader, sectorSize),
            Entries = entries,
            PrimaryEntriesLba = 2,
            BackupHeaderSector = SerializeHeaderSector(backupHeader, sectorSize),
            BackupEntriesLba = (ulong)backupEntriesLba,
            BackupLba = (ulong)backupLba,
            FirstUsableLba = (ulong)firstUsable,
            LastUsableLba = (ulong)lastUsable,
        };
    }
}
