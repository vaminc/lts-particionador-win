using System.Globalization;
using System.Text;

namespace LtsParticionadorWin.Core;

public sealed class TableBackupRange
{
    public long Offset { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Cópia de segurança dos setores da tabela de partições (MBR/GPT) gravada antes de qualquer
/// alteração destrutiva. Formato binário simples e autocontido, com magic no início e no fim.
/// </summary>
public sealed class TableBackup
{
    private static readonly byte[] MagicStart = "MPTAB1\0\0"u8.ToArray();
    private static readonly byte[] MagicEnd = "MPEND1\0\0"u8.ToArray();
    private const int FormatVersion = 1;

    public int DiskNumber { get; init; }
    public PartitionStyle Style { get; init; }
    public int SectorSize { get; init; }
    public long TotalSectors { get; init; }
    public uint DiskSignature { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<TableBackupRange> Ranges { get; init; } = Array.Empty<TableBackupRange>();

    public string SuggestedFileName
    {
        get
        {
            string style = Style == PartitionStyle.Gpt ? "gpt" : "mbr";
            string stamp = CreatedUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            return $"disco{DiskNumber}-{style}-{stamp}.bkp";
        }
    }

    public static string WriteFile(TableBackup backup, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new PartitionException("Diretório de backup inválido.");
        Directory.CreateDirectory(directory);
        string baseName = Path.GetFileNameWithoutExtension(backup.SuggestedFileName);
        string path = Path.Combine(directory, baseName + ".bkp");
        int counter = 1;
        while (File.Exists(path))
            path = Path.Combine(directory, $"{baseName}-{counter++}.bkp");

        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(MagicStart);
            writer.Write(FormatVersion);
            writer.Write(backup.DiskNumber);
            writer.Write((int)backup.Style);
            writer.Write(backup.SectorSize);
            writer.Write(backup.TotalSectors);
            writer.Write(backup.DiskSignature);
            writer.Write(backup.CreatedUtc.Ticks);
            writer.Write(backup.Ranges.Count);
            foreach (var range in backup.Ranges)
            {
                writer.Write(range.Offset);
                writer.Write(range.Data.Length);
                writer.Write(range.Data);
            }
            writer.Write(MagicEnd);
            writer.Flush();
        }
        stream.Flush(flushToDisk: true);
        return path;
    }

    public static TableBackup ReadFile(string path)
    {
        if (!File.Exists(path)) throw new PartitionException($"Arquivo de backup não encontrado: {path}");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        byte[] start = reader.ReadBytes(MagicStart.Length);
        if (!start.AsSpan().SequenceEqual(MagicStart))
            throw new PartitionException("Arquivo de backup inválido (assinatura não reconhecida).");
        int version = reader.ReadInt32();
        if (version != FormatVersion)
            throw new PartitionException($"Versão de backup não suportada: {version}.");
        int diskNumber = reader.ReadInt32();
        int style = reader.ReadInt32();
        int sectorSize = reader.ReadInt32();
        long totalSectors = reader.ReadInt64();
        uint signature = reader.ReadUInt32();
        long ticks = reader.ReadInt64();
        int count = reader.ReadInt32();
        if (count < 0 || count > 64 || sectorSize < 512 || sectorSize > 65536)
            throw new PartitionException("Arquivo de backup corrompido.");

        var ranges = new List<TableBackupRange>(count);
        for (int i = 0; i < count; i++)
        {
            long offset = reader.ReadInt64();
            int length = reader.ReadInt32();
            if (length <= 0 || length > 64 * 1024 * 1024)
                throw new PartitionException("Arquivo de backup corrompido (tamanho de intervalo inválido).");
            if (stream.Length - stream.Position < length)
                throw new PartitionException("Arquivo de backup incompleto ou corrompido.");
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length) throw new PartitionException("Arquivo de backup incompleto ou corrompido.");
            ranges.Add(new TableBackupRange { Offset = offset, Data = data });
        }
        byte[] end = reader.ReadBytes(MagicEnd.Length);
        if (!end.AsSpan().SequenceEqual(MagicEnd))
            throw new PartitionException("Arquivo de backup incompleto ou corrompido.");

        return new TableBackup
        {
            DiskNumber = diskNumber,
            Style = (PartitionStyle)style,
            SectorSize = sectorSize,
            TotalSectors = totalSectors,
            DiskSignature = signature,
            CreatedUtc = new DateTime(ticks, DateTimeKind.Utc),
            Ranges = ranges,
        };
    }
}
