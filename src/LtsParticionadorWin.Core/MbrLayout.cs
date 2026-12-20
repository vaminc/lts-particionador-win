using System.Buffers.Binary;

namespace LtsParticionadorWin.Core;

public sealed record MbrEntry(
    int Slot,
    byte Status,
    byte Type,
    uint StartLba,
    uint LengthSectors,
    byte[] ChsStart,
    byte[] ChsEnd)
{
    public bool IsEmpty => Type == 0 || LengthSectors == 0;
    public bool IsActive => Status == 0x80;
    public bool IsExtended => Type is 0x05 or 0x0F or 0x85;
    public long EndLbaExclusive => (long)StartLba + LengthSectors;

    public static string DescribeType(byte type) => type switch
    {
        0x07 => "NTFS / IFS",
        0x0B or 0x0C => "FAT32",
        0x06 or 0x0E => "FAT16",
        0x05 or 0x0F or 0x85 => "Estendida",
        0x82 => "Swap Linux",
        0x83 => "Linux",
        0xEE => "GPT (proteção)",
        0x27 => "Recuperação",
        0x42 => "Dados dinâmicos",
        _ => $"Tipo 0x{type:X2}",
    };
}

/// <summary>Leitura e edição da tabela de partições MBR (primeiro setor do disco).</summary>
public static class MbrLayout
{
    public const int TableOffset = 446;
    public const int EntrySize = 16;
    public const byte TypeNtfs = 0x07;

    private const int Heads = 255;
    private const int SectorsPerTrack = 63;

    public static bool HasSignature(byte[] sector) =>
        sector.Length >= 512 && sector[510] == 0x55 && sector[511] == 0xAA;

    public static void EnsureSignature(byte[] sector)
    {
        if (sector.Length < 512) throw new PartitionException("Buffer pequeno demais para um setor MBR.");
        sector[510] = 0x55;
        sector[511] = 0xAA;
    }

    public static IReadOnlyList<MbrEntry> Parse(byte[] sector)
    {
        if (sector.Length < 512) throw new PartitionException("Buffer pequeno demais para um setor MBR.");
        var list = new List<MbrEntry>(4);
        for (int slot = 0; slot < 4; slot++)
        {
            int o = TableOffset + EntrySize * slot;
            byte status = sector[o];
            byte type = sector[o + 4];
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(o + 8, 4));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(o + 12, 4));
            var chsStart = new[] { sector[o + 1], sector[o + 2], sector[o + 3] };
            var chsEnd = new[] { sector[o + 5], sector[o + 6], sector[o + 7] };
            list.Add(new MbrEntry(slot, status, type, start, length, chsStart, chsEnd));
        }
        return list;
    }

    public static int FindFreeSlot(byte[] sector)
    {
        var entries = Parse(sector);
        foreach (var entry in entries)
            if (entry.IsEmpty) return entry.Slot;
        return -1;
    }

    public static uint GetDiskSignature(byte[] sector) =>
        sector.Length >= 444 ? BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(440, 4)) : 0;

    public static void SetEntry(byte[] sector, int slot, byte status, byte type, uint startLba, uint lengthSectors, bool useChs = true)
    {
        if (slot < 0 || slot > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        if (lengthSectors == 0) throw new PartitionException("Comprimento de partição inválido.");
        if (sector.Length < 512) throw new PartitionException("Buffer pequeno demais para um setor MBR.");

        int o = TableOffset + EntrySize * slot;
        sector[o] = status;
        if (useChs)
        {
            WriteChs(sector, o + 1, startLba);
            WriteChs(sector, o + 5, startLba + lengthSectors - 1);
        }
        else
        {
            sector[o + 1] = 0xFE; sector[o + 2] = 0xFF; sector[o + 3] = 0xFF;
            sector[o + 5] = 0xFE; sector[o + 6] = 0xFF; sector[o + 7] = 0xFF;
        }
        sector[o + 4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(o + 8, 4), startLba);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(o + 12, 4), lengthSectors);
        EnsureSignature(sector);
    }

    public static void ClearEntry(byte[] sector, int slot)
    {
        if (slot < 0 || slot > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        int o = TableOffset + EntrySize * slot;
        Array.Clear(sector, o, EntrySize);
    }

    public static void ResizeEntry(byte[] sector, int slot, uint newLengthSectors, bool useChs = true)
    {
        if (slot < 0 || slot > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        if (newLengthSectors == 0) throw new PartitionException("Comprimento de partição inválido.");
        var entry = Parse(sector)[slot];
        if (entry.IsEmpty) throw new PartitionException($"O slot {slot + 1} do MBR está vazio.");
        int o = TableOffset + EntrySize * slot;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(o + 12, 4), newLengthSectors);
        if (useChs)
            WriteChs(sector, o + 5, entry.StartLba + newLengthSectors - 1);
        else
        {
            sector[o + 5] = 0xFE; sector[o + 6] = 0xFF; sector[o + 7] = 0xFF;
        }
    }

    public static byte[] CreateEmptySector(int sectorSize, uint diskSignature)
    {
        if (sectorSize < 512) sectorSize = 512;
        var sector = new byte[sectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(440, 4), diskSignature);
        EnsureSignature(sector);
        return sector;
    }

    public static void WriteChs(byte[] sector, int offset, uint lba)
    {
        const uint maxLba = 1024u * Heads * SectorsPerTrack;
        if (lba >= maxLba)
        {
            sector[offset] = 0xFE;
            sector[offset + 1] = 0xFF;
            sector[offset + 2] = 0xFF;
            return;
        }
        uint cylinder = lba / (Heads * SectorsPerTrack);
        uint temp = lba % (Heads * SectorsPerTrack);
        uint head = temp / SectorsPerTrack;
        uint sectorNumber = temp % SectorsPerTrack + 1;
        sector[offset] = (byte)head;
        sector[offset + 1] = (byte)((sectorNumber & 0x3F) | ((cylinder >> 2) & 0xC0));
        sector[offset + 2] = (byte)(cylinder & 0xFF);
    }
}
