using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LtsParticionadorWin.Core;

namespace LtsParticionadorWin.Native;

/// <summary>
/// Operações de disco e partição usando apenas APIs nativas (CreateFileW em \\.\PhysicalDriveN e
/// \\.\Volume{...}, DeviceIoControl, leitura/gravação crua da tabela MBR/GPT e format.com).
/// Não usa WMI Storage, VDS nem System.Management.
/// </summary>
public sealed class DiskService
{
    private readonly string _backupDir;
    private readonly Action<string>? _logSink;

    public DiskService(string? backupDirectory = null, Action<string>? log = null)
    {
        _backupDir = string.IsNullOrWhiteSpace(backupDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LtsParticionadorWin", "Backups")
            : backupDirectory;
        _logSink = log;
    }

    public string BackupDirectory => _backupDir;

    public static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ enumeração

    public IReadOnlyList<DiskInfo> GetDisks()
    {
        var volumes = VolumeEnumerator.Enumerate();
        var result = new List<DiskInfo>();
        for (int number = 0; number < 32; number++)
        {
            string path = $@"\\.\PhysicalDrive{number}";
            if (!DeviceHandle.TryOpen(path, write: false, out var handle, out int error) || handle is null)
            {
                if (error == NativeMethods.ERROR_ACCESS_DENIED)
                    throw new PartitionException("Acesso negado ao abrir os discos físicos. Execute o Lts Particionador win como administrador.");
                if (error is NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND)
                {
                    if (result.Count > 0 || number > 0) break;
                    continue;
                }
                continue;
            }

            using (handle)
            {
                try
                {
                    result.Add(ReadDiskInfo(number, path, handle, volumes));
                }
                catch (PartitionException)
                {
                    // Disco que não pôde ser lido (mídia ausente, etc.) fica fora da lista.
                }
            }
        }
        return result;
    }

    public DiskInfo? GetDisk(int number) => GetDisks().FirstOrDefault(d => d.Number == number);

    private static DiskInfo ReadDiskInfo(int number, string path, DeviceHandle handle, IReadOnlyList<VolumeInfo> volumes)
    {
        var (sectorSize, sizeBytes, totalSectors) = ReadGeometry(handle);
        var (model, serial, bus) = ReadStorageInfo(handle);
        var table = PartitionTableCodec.Read(handle, totalSectors, sectorSize);
        return BuildDiskInfo(number, path, model, serial, bus, sizeBytes, sectorSize, totalSectors, table, volumes);
    }

    private static DiskInfo BuildDiskInfo(int number, string path, string model, string serial, string bus,
        long sizeBytes, int sectorSize, long totalSectors, RawTable table, IReadOnlyList<VolumeInfo> volumes)
    {
        long usableStart = 0;
        long usableEndExclusive = 0;
        if (table.Style == PartitionStyle.Mbr)
        {
            long alignmentSectors = Math.Max(1, LayoutPlanner.DefaultAlignmentBytes / Math.Max(1, sectorSize));
            usableStart = Math.Min(alignmentSectors, Math.Max(0, totalSectors));
            usableEndExclusive = totalSectors;
        }
        else if (table.Style == PartitionStyle.Gpt && table.GptHeader is not null)
        {
            usableStart = (long)table.GptHeader.FirstUsableLba;
            usableEndExclusive = (long)table.GptHeader.LastUsableLba + 1;
            if (usableEndExclusive > totalSectors) usableEndExclusive = totalSectors;
        }

        var partitions = new List<PartitionInfo>();
        foreach (var raw in table.Partitions.OrderBy(p => p.StartLba).ThenBy(p => p.Slot))
        {
            long startOffset = raw.StartLba * sectorSize;
            var volume = FindVolume(volumes, number, startOffset);
            bool isProtected = table.Style == PartitionStyle.Mbr
                ? raw.IsActive || raw.IsExtended || raw.MbrType == 0x27
                : !GptGuids.IsBasicData(raw.GptType);
            if (volume?.IsSystem == true) isProtected = true;

            string typeDisplay = table.Style == PartitionStyle.Mbr
                ? MbrEntry.DescribeType(raw.MbrType)
                : GptGuids.DescribeType(raw.GptType);

            partitions.Add(new PartitionInfo
            {
                Number = raw.Number,
                StartLba = raw.StartLba,
                LengthSectors = raw.LengthSectors,
                StartOffset = startOffset,
                Length = raw.LengthSectors * sectorSize,
                MbrType = raw.MbrType,
                IsActive = raw.IsActive,
                GptTypeGuid = raw.GptType,
                GptUniqueGuid = raw.GptUnique,
                GptName = raw.GptName,
                IsProtected = isProtected,
                TypeDisplay = typeDisplay,
                Volume = volume,
            });
        }

        var freeRegions = table.Style == PartitionStyle.Raw
            ? Array.Empty<FreeRegion>()
            : LayoutPlanner.ComputeFreeRegions(usableStart, usableEndExclusive,
                table.Partitions.Select(p => (p.StartLba, p.EndLba)));

        return new DiskInfo
        {
            Number = number,
            Path = path,
            Model = model,
            Serial = serial,
            BusType = bus,
            SizeBytes = sizeBytes,
            SectorSize = sectorSize,
            TotalSectors = totalSectors,
            Style = table.Style,
            DiskSignature = table.DiskSignature,
            GptDiskGuid = table.GptHeader?.DiskGuid ?? Guid.Empty,
            UsableStartLba = usableStart,
            UsableEndLba = usableEndExclusive,
            Partitions = partitions,
            FreeRegions = freeRegions,
            IsSystemDisk = partitions.Any(p => p.Volume?.IsSystem == true),
        };
    }

    private static VolumeInfo? FindVolume(IReadOnlyList<VolumeInfo> volumes, int diskNumber, long startOffset)
    {
        foreach (var volume in volumes)
        {
            if (volume.ExtentCount >= 1 && volume.DiskNumber == diskNumber && volume.StartOffset == startOffset)
                return volume;
        }
        return null;
    }

    private static (int SectorSize, long SizeBytes, long TotalSectors) ReadGeometry(DeviceHandle disk)
    {
        int sectorSize = 512;
        long sizeBytes = 0;
        var geometry = disk.TryIoctlVariable(NativeMethods.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 512);
        if (geometry is { Length: >= 32 })
        {
            int bps = (int)BinaryPrimitives.ReadUInt32LittleEndian(geometry.AsSpan(20, 4));
            if (bps >= 512 && bps <= 65536) sectorSize = bps;
            long diskSize = BinaryPrimitives.ReadInt64LittleEndian(geometry.AsSpan(24, 8));
            if (diskSize > 0) sizeBytes = diskSize;
        }
        var length = disk.TryIoctlVariable(NativeMethods.IOCTL_DISK_GET_LENGTH_INFO, null, 8);
        if (length is { Length: >= 8 })
        {
            long value = BinaryPrimitives.ReadInt64LittleEndian(length.AsSpan(0, 8));
            if (value > 0) sizeBytes = value;
        }
        if (sizeBytes <= 0) throw new PartitionException("Não foi possível obter o tamanho do disco.");
        long totalSectors = sizeBytes / sectorSize;
        return (sectorSize, sizeBytes, totalSectors);
    }

    private static (string Model, string Serial, string Bus) ReadStorageInfo(DeviceHandle disk)
    {
        // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0), AdditionalParameters[1] }
        var query = new byte[12];
        var descriptor = disk.TryIoctlVariable(NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY, query, 1024, 64 * 1024);
        if (descriptor is null || descriptor.Length < 36) return ("", "", "");

        int vendorOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(12, 4));
        int productOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(16, 4));
        int revisionOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(20, 4));
        int serialOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(24, 4));
        int busType = (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(28, 4));
        string vendor = ReadAnsi(descriptor, vendorOffset);
        string product = ReadAnsi(descriptor, productOffset);
        string model = string.Join(" ", new[] { vendor, product }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        if (string.IsNullOrWhiteSpace(model)) model = ReadAnsi(descriptor, revisionOffset);
        string serial = ReadAnsi(descriptor, serialOffset);
        return (model, serial, BusTypeName(busType));
    }

    private static string ReadAnsi(byte[] buffer, int offset)
    {
        if (offset <= 0 || offset >= buffer.Length) return "";
        int end = offset;
        while (end < buffer.Length && buffer[end] != 0) end++;
        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    private static string BusTypeName(int busType) => busType switch
    {
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "1394",
        5 => "SSA",
        6 => "Fibre Channel",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "Virtual (arquivo)",
        16 => "Storage Spaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => "",
    };

    // ------------------------------------------------------------------ infraestrutura de operações

    private sealed class OpContext
    {
        private readonly DiskService _service;
        public OpContext(DiskService service) => _service = service;
        public List<string> Log { get; } = new();
        public List<string> Backups { get; } = new();

        public void Write(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            lock (Log) Log.Add(line);
            _service._logSink?.Invoke(line);
        }
    }

    private sealed class OpenedDisk : IDisposable
    {
        public required DeviceHandle Handle { get; init; }
        public required int Number { get; init; }
        public required string Path { get; init; }
        public required long SizeBytes { get; init; }
        public required long TotalSectors { get; init; }
        public required int SectorSize { get; init; }
        public required string Model { get; init; }
        public required string Serial { get; init; }
        public required string Bus { get; init; }
        public void Dispose() => Handle.Dispose();
    }

    private OperationResult Run(string title, Func<OpContext, string> action)
    {
        var ctx = new OpContext(this);
        ctx.Write(title);
        try
        {
            string message = action(ctx);
            ctx.Write("Concluído: " + message);
            return new OperationResult { Success = true, Message = message, Log = ctx.Log.ToArray(), BackupFiles = ctx.Backups.ToArray() };
        }
        catch (PartitionException ex)
        {
            ctx.Write("ERRO: " + ex.Message);
            return new OperationResult { Success = false, Message = ex.Message, Log = ctx.Log.ToArray(), BackupFiles = ctx.Backups.ToArray() };
        }
        catch (Exception ex)
        {
            ctx.Write("ERRO inesperado: " + ex.Message);
            return new OperationResult { Success = false, Message = ex.Message, Log = ctx.Log.ToArray(), BackupFiles = ctx.Backups.ToArray() };
        }
    }

    private static OpenedDisk OpenDisk(int diskNumber, bool write)
    {
        if (diskNumber < 0) throw new PartitionException("Número de disco inválido.");
        string path = $@"\\.\PhysicalDrive{diskNumber}";
        var handle = DeviceHandle.Open(path, write);
        try
        {
            var (sectorSize, sizeBytes, totalSectors) = ReadGeometry(handle);
            var (model, serial, bus) = ReadStorageInfo(handle);
            return new OpenedDisk
            {
                Handle = handle,
                Number = diskNumber,
                Path = path,
                SizeBytes = sizeBytes,
                TotalSectors = totalSectors,
                SectorSize = sectorSize,
                Model = model,
                Serial = serial,
                Bus = bus,
            };
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static RawTable ReadTable(OpenedDisk disk) => PartitionTableCodec.Read(disk.Handle, disk.TotalSectors, disk.SectorSize);

    private static DiskInfo BuildDiskInfo(OpenedDisk disk, RawTable table, IReadOnlyList<VolumeInfo> volumes) =>
        BuildDiskInfo(disk.Number, disk.Path, disk.Model, disk.Serial, disk.Bus, disk.SizeBytes, disk.SectorSize, disk.TotalSectors, table, volumes);

    private static void WriteRangesVerified(DeviceHandle handle, IReadOnlyList<(long Offset, byte[] Data)> writes, OpContext ctx, string what)
    {
        if (writes.Count == 0) return;
        foreach (var (offset, data) in writes)
        {
            handle.WriteBytes(offset, data, flush: true);
            var readback = handle.ReadBytes(offset, data.Length);
            if (!readback.AsSpan().SequenceEqual(data))
                throw new PartitionException($"Falha de verificação após gravar {what} (offset {offset}): os dados lidos diferem do que foi gravado.");
        }
        handle.UpdateProperties($"{what}: IOCTL_DISK_UPDATE_PROPERTIES");
        ctx.Write($"{what}: {writes.Count} bloco(s) gravado(s), conferido(s) por releitura e propriedades atualizadas.");
    }

    private string CreateBackupFile(DeviceHandle disk, RawTable table, int diskNumber, OpContext ctx)
    {
        var ranges = new List<TableBackupRange>();
        int ss = table.SectorSize;
        if (table.Style == PartitionStyle.Mbr)
        {
            ranges.Add(new TableBackupRange { Offset = 0, Data = disk.ReadBytes(0, ss) });
        }
        else if (table.Style == PartitionStyle.Gpt && table.GptHeader is not null)
        {
            var header = table.GptHeader;
            int entrySectors = GptLayout.GetEntryArraySectorCount(header, ss);
            int primaryLength = (2 + entrySectors) * ss;
            ranges.Add(new TableBackupRange { Offset = 0, Data = disk.ReadBytes(0, primaryLength) });
            long backupEntriesLba = PartitionTableCodec.GetGptBackupEntriesLba(table);
            long backupOffset = backupEntriesLba * ss;
            long backupLength = ((long)header.BackupLba - backupEntriesLba + 1) * ss;
            ranges.Add(new TableBackupRange { Offset = backupOffset, Data = disk.ReadBytes(backupOffset, (int)backupLength) });
        }
        else
        {
            ranges.Add(new TableBackupRange { Offset = 0, Data = disk.ReadBytes(0, ss) });
        }

        var backup = new TableBackup
        {
            DiskNumber = diskNumber,
            Style = table.Style,
            SectorSize = ss,
            TotalSectors = table.TotalSectors,
            DiskSignature = table.DiskSignature,
            CreatedUtc = DateTime.UtcNow,
            Ranges = ranges,
        };
        string file = TableBackup.WriteFile(backup, _backupDir);
        ctx.Backups.Add(file);
        ctx.Write($"Backup da tabela de partições salvo em: {file}");
        return file;
    }

    private static bool TryOpenVolume(VolumeInfo vol, bool write, out DeviceHandle? handle, out int error)
    {
        if (DeviceHandle.TryOpen(vol.DevicePath, write, out handle, out error) && handle is not null) return true;
        if (vol.DriveLetter is string letter)
        {
            if (DeviceHandle.TryOpen($@"\\.\{letter}:", write, out handle, out _) && handle is not null)
            {
                error = 0;
                return true;
            }
        }
        handle = null;
        return false;
    }

    private static VolumeInfo? WaitForVolume(int diskNumber, long startOffset, int timeoutMs = 20000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var found = FindVolume(VolumeEnumerator.Enumerate(), diskNumber, startOffset);
            if (found is not null) return found;
            if (stopwatch.ElapsedMilliseconds >= timeoutMs) return null;
            Thread.Sleep(stopwatch.ElapsedMilliseconds < 1500 ? 150 : 500);
        }
    }

    private static bool WaitForVolumeGone(int diskNumber, long startOffset, int timeoutMs = 8000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (FindVolume(VolumeEnumerator.Enumerate(), diskNumber, startOffset) is null) return true;
            if (stopwatch.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(250);
        }
    }

    private static bool IsLetterInUse(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        if (letter < 'A' || letter > 'Z') return true;
        uint mask = NativeMethods.GetLogicalDrives();
        if ((mask & (1u << (letter - 'A'))) != 0) return true;
        try { return Directory.Exists($"{letter}:\\"); }
        catch { return true; }
    }

    private static char PickFreeLetter(VolumeInfo? volume)
    {
        uint mask = NativeMethods.GetLogicalDrives();
        var reserved = volume?.DriveLetters.Select(l => l + ":");
        return LayoutPlanner.FirstFreeDriveLetter(mask, reserved)
            ?? throw new PartitionException("Não há letras de unidade livres disponíveis (D: a Z:).");
    }

    private static void MountAtLetter(VolumeInfo volume, char letter, OpContext ctx)
    {
        letter = char.ToUpperInvariant(letter);
        if (letter < 'D' || letter > 'Z')
            throw new PartitionException($"Letra inválida: {letter}:. Use uma letra entre D: e Z:.");
        string mountPoint = $"{letter}:\\";
        string volumeName = volume.GuidPath.EndsWith('\\') ? volume.GuidPath : volume.GuidPath + "\\";
        string guidKey = volume.GuidPath.TrimEnd('\\');
        int lastError = 0;

        // O Windows costuma atribuir uma letra automática ao volume recém-criado e o
        // SetVolumeMountPointW só aceita definir outra letra depois que a anterior é removida.
        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (IsLetterInUse(letter))
                throw new PartitionException($"A letra {letter}: já está em uso.");

            var current = VolumeEnumerator.Enumerate()
                .FirstOrDefault(v => string.Equals(v.GuidPath.TrimEnd('\\'), guidKey, StringComparison.OrdinalIgnoreCase))
                ?? volume;
            bool hadOtherLetter = false;
            foreach (string existing in current.DriveLetters)
            {
                if (existing.Length != 1) continue;
                char existingLetter = char.ToUpperInvariant(existing[0]);
                if (existingLetter == letter)
                {
                    ctx.Write($"Volume já montado em {letter}:.");
                    return;
                }
                if (RemoveMountPoint($"{existingLetter}:\\", ctx)) hadOtherLetter = true;
            }
            if (hadOtherLetter) Thread.Sleep(150);

            if (NativeMethods.SetVolumeMountPointW(mountPoint, volumeName))
            {
                ctx.Write($"Volume montado em {letter}:.");
                return;
            }
            lastError = Marshal.GetLastWin32Error();
            if (lastError is not (NativeMethods.ERROR_INVALID_PARAMETER or 183)) break;
            Thread.Sleep(200);
        }
        throw new PartitionException($"Não foi possível montar o volume em {letter}:: {DeviceHandle.DescribeWin32(lastError)}");
    }

    private static bool RemoveMountPoint(string mountPoint, OpContext ctx)
    {
        if (!mountPoint.EndsWith('\\')) mountPoint += "\\";
        if (NativeMethods.DeleteVolumeMountPointW(mountPoint))
        {
            ctx.Write($"Ponto de montagem {mountPoint} removido.");
            return true;
        }
        int error = Marshal.GetLastWin32Error();
        if (error is NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND) return true;
        ctx.Write($"Aviso: não foi possível remover o ponto de montagem {mountPoint}: {DeviceHandle.DescribeWin32(error)}");
        return false;
    }

    private static string SanitizeLabel(string? label, FileSystemKind fileSystem)
    {
        string text = (label ?? "").Trim();
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c < 32 || "\"*/\\<>?|:".IndexOf(c) >= 0) continue;
            builder.Append(c);
        }
        int max = fileSystem.MaxLabelLength();
        string result = builder.ToString().Trim();
        if (result.Length > max) result = result[..max];
        return result;
    }

    private static string SummarizeFormatOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return "format.com não retornou detalhes.";
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToArray();
        if (lines.Length == 0) return "format.com não retornou detalhes.";
        return string.Join(" | ", lines.TakeLast(4));
    }

    private static (bool Ok, string Output) RunFormat(string root, FileSystemKind fileSystem, bool quick)
    {
        string formatExe = Path.Combine(Environment.SystemDirectory, "format.com");
        if (!File.Exists(formatExe))
            throw new PartitionException($"format.com não encontrado em {formatExe}.");

        var psi = new ProcessStartInfo
        {
            FileName = formatExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // O rótulo NÃO é passado em /V: porque o format.com usa um analisador próprio de linha de
        // comando: NTFS aceita /V:"Nome Com Espaço", mas exFAT/FAT rejeitam as aspas literais com
        // "Caracteres inválidos no nome do volume". O rótulo é aplicado depois com SetVolumeLabelW.
        var args = new StringBuilder();
        args.Append(root).Append(" /FS:").Append(fileSystem.FormatComName());
        if (quick) args.Append(" /Q");
        args.Append(" /Y");
        psi.Arguments = args.ToString();

        using var process = Process.Start(psi) ?? throw new PartitionException("Não foi possível iniciar o format.com.");
        try { process.StandardInput.Close(); } catch { /* ignore */ }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30 * 60 * 1000))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            return (false, "Tempo esgotado ao executar o format.com.");
        }
        string output = stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult();
        return (process.ExitCode == 0, output.Trim());
    }

    private static bool ShrinkCall(DeviceHandle volumeHandle, uint requestType, long newSectors, out int error)
    {
        // SHRINK_VOLUME_INFORMATION { ShrinkRequestType u32@0; Flags u64@8; NewNumberOfSectors i64@16 } (24 bytes)
        var input = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), requestType);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16, 8), newSectors);
        return volumeHandle.TryIoctlNoOutput(NativeMethods.FSCTL_SHRINK_VOLUME, input, out error);
    }

    private static bool TryGrowPartitionIoctl(DeviceHandle handle, uint partitionNumber, long deltaBytes, out int error)
    {
        // DISK_GROW_PARTITION { PartitionNumber u32@0; BytesToGrow i64@8 } (16 bytes)
        var input = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), partitionNumber);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8, 8), deltaBytes);
        return handle.TryIoctlNoOutput(NativeMethods.IOCTL_DISK_GROW_PARTITION, input, out error);
    }

    private static uint GetWindowsPartitionNumber(DeviceHandle diskHandle, RawTable table, RawPartition raw)
    {
        if (table.Style == PartitionStyle.Mbr) return (uint)(raw.Slot + 1);
        try
        {
            var layout = PartitionTableCodec.TryGetDriveLayout(diskHandle);
            if (layout is not null && layout.Style == 1)
            {
                long startOffset = raw.StartLba * table.SectorSize;
                var match = layout.Partitions.FirstOrDefault(p => p.StartOffset == startOffset);
                if (match is not null && match.Number > 0) return (uint)match.Number;
            }
        }
        catch
        {
            // usa o slot como fallback
        }
        return (uint)(raw.Slot + 1);
    }

    private static void ApplyRawSetLength(DeviceHandle diskHandle, long totalSectors, int sectorSize, int partitionNumber, long newLengthSectors, OpContext ctx)
    {
        var current = PartitionTableCodec.Read(diskHandle, totalSectors, sectorSize);
        var cur = current.FindByNumber(partitionNumber)
            ?? throw new PartitionException($"Partição {partitionNumber} não encontrada ao ajustar a tabela.");
        if (newLengthSectors <= 0) throw new PartitionException("Novo tamanho de partição inválido.");

        if (current.Style == PartitionStyle.Mbr)
        {
            if (newLengthSectors > uint.MaxValue || cur.StartLba + newLengthSectors > uint.MaxValue)
                throw new PartitionException("O tamanho excede o limite de endereçamento da tabela MBR.");
            var sector = (byte[])current.Sector0.Clone();
            MbrLayout.ResizeEntry(sector, cur.Slot, (uint)newLengthSectors, useChs: true);
            WriteRangesVerified(diskHandle, new[] { (0L, sector) }, ctx, $"Ajuste direto da entrada {cur.Slot + 1} do MBR");
        }
        else if (current.Style == PartitionStyle.Gpt)
        {
            var entry = PartitionTableCodec.ToGptEntry(cur, newLengthSectors);
            var entries = PartitionTableCodec.WithGptEntry(current, entry);
            var writes = PartitionTableCodec.BuildGptWrites(current, entries);
            WriteRangesVerified(diskHandle, writes, ctx, $"Ajuste direto da entrada {cur.Slot + 1} da GPT");
        }
        else
        {
            throw new PartitionException("O disco não possui uma tabela MBR/GPT válida.");
        }
    }

    /// <summary>
    /// Altera o tamanho da partição na tabela para <paramref name="newLengthSectors"/>.
    /// Tenta IOCTL_DISK_GROW_PARTITION no disco, depois no volume, e por fim edição crua da tabela.
    /// </summary>
    private static void ChangePartitionLength(OpenedDisk disk, VolumeInfo? volume, RawTable table, RawPartition raw,
        long newLengthSectors, OpContext ctx, string what)
    {
        if (newLengthSectors <= 0) throw new PartitionException("Novo tamanho de partição inválido.");
        if (table.Style == PartitionStyle.Mbr && (raw.StartLba + newLengthSectors) > uint.MaxValue)
            throw new PartitionException("O tamanho excede o limite de endereçamento da tabela MBR.");
        long deltaSectors = newLengthSectors - raw.LengthSectors;
        if (deltaSectors == 0) return;
        long deltaBytes = deltaSectors * disk.SectorSize;

        uint partitionNumber = GetWindowsPartitionNumber(disk.Handle, table, raw);
        void ApplyRaw()
        {
            ctx.Write($"{what}: aplicando ajuste direto na tabela de partições (com backup e verificação).");
            ApplyRawSetLength(disk.Handle, disk.TotalSectors, disk.SectorSize, raw.Number, newLengthSectors, ctx);
            var final = ReadTable(disk);
            if (final.FindByNumber(raw.Number)?.LengthSectors != newLengthSectors)
                throw new PartitionException($"{what}: o tamanho da partição na tabela não ficou igual ao esperado.");
        }

        // 1) IOCTL no handle do disco físico
        if (TryGrowPartitionIoctl(disk.Handle, partitionNumber, deltaBytes, out int diskError))
        {
            var verify = ReadTable(disk);
            if (verify.FindByNumber(raw.Number)?.LengthSectors == newLengthSectors)
            {
                ctx.Write($"{what}: IOCTL_DISK_GROW_PARTITION (disco, partição {partitionNumber}, {(deltaBytes >= 0 ? "+" : "")}{deltaBytes} bytes): OK.");
                return;
            }
            ctx.Write($"{what}: IOCTL_DISK_GROW_PARTITION no disco respondeu OK, mas o tamanho na tabela não mudou.");
        }
        else
        {
            ctx.Write($"{what}: IOCTL_DISK_GROW_PARTITION no disco falhou ({DeviceHandle.DescribeWin32(diskError)}).");
        }

        // 2) IOCTL no handle do volume
        if (volume is not null)
        {
            if (TryOpenVolume(volume, write: true, out var volumeHandle, out int openError) && volumeHandle is not null)
            {
                using (volumeHandle)
                {
                    if (TryGrowPartitionIoctl(volumeHandle, partitionNumber, deltaBytes, out int volumeError))
                    {
                        var verify = ReadTable(disk);
                        if (verify.FindByNumber(raw.Number)?.LengthSectors == newLengthSectors)
                        {
                            ctx.Write($"{what}: IOCTL_DISK_GROW_PARTITION (volume, partição {partitionNumber}, {(deltaBytes >= 0 ? "+" : "")}{deltaBytes} bytes): OK.");
                            return;
                        }
                        ctx.Write($"{what}: IOCTL_DISK_GROW_PARTITION no volume respondeu OK, mas o tamanho na tabela não mudou.");
                    }
                    else
                    {
                        ctx.Write($"{what}: IOCTL_DISK_GROW_PARTITION no volume falhou ({DeviceHandle.DescribeWin32(volumeError)}).");
                    }
                }
            }
            else
            {
                ctx.Write($"{what}: não foi possível abrir o volume para o IOCTL ({DeviceHandle.DescribeWin32(openError)}).");
            }
        }

        // 3) Edição crua da tabela (MBR ou GPT) como último recurso
        ApplyRaw();
    }

    private static uint NewDiskSignature()
    {
        uint value;
        do { value = (uint)Random.Shared.NextInt64(1, 0xFFFF_FFFFL); } while (value == 0);
        return value;
    }

    // ------------------------------------------------------------------ inicializar disco

    public OperationResult InitializeDisk(int diskNumber, PartitionStyle style) =>
        Run($"Inicializar disco {diskNumber} como {style}", ctx => InitializeCore(diskNumber, style, ctx));

    private string InitializeCore(int diskNumber, PartitionStyle style, OpContext ctx)
    {
        if (style is not (PartitionStyle.Mbr or PartitionStyle.Gpt))
            throw new PartitionException("Estilo inválido. Escolha MBR ou GPT.");
        using var disk = OpenDisk(diskNumber, write: true);
        var table = ReadTable(disk);
        if (table.Partitions.Count > 0)
            throw new PartitionException("O disco já contém partições. A inicialização só é permitida em discos sem partições.");
        if (table.Style == style && style == PartitionStyle.Gpt)
            throw new PartitionException("O disco já está inicializado com GPT.");
        if (table.Style == style && style == PartitionStyle.Mbr && table.DiskSignature != 0)
            throw new PartitionException("O disco já está inicializado com MBR.");

        CreateBackupFile(disk.Handle, table, diskNumber, ctx);
        int ss = disk.SectorSize;

        if (style == PartitionStyle.Mbr)
        {
            uint signature = table.DiskSignature;
            if (signature == 0) signature = NewDiskSignature();
            var sector = MbrLayout.CreateEmptySector(ss, signature);
            WriteRangesVerified(disk.Handle, new[] { (0L, sector) }, ctx, "Inicialização MBR");
        }
        else
        {
            uint signature = table.DiskSignature;
            if (signature == 0) signature = NewDiskSignature();
            var layout = GptLayout.CreateNewDisk(disk.TotalSectors, ss, Guid.NewGuid(), signature);
            var writes = new List<(long Offset, byte[] Data)>
            {
                ((long)layout.BackupEntriesLba * ss, layout.Entries),
                ((long)layout.BackupLba * ss, layout.BackupHeaderSector),
                ((long)layout.PrimaryEntriesLba * ss, layout.Entries),
                (1L * ss, layout.PrimaryHeaderSector),
                (0L, layout.ProtectiveMbr),
            };
            WriteRangesVerified(disk.Handle, writes, ctx, "Inicialização GPT");
        }

        var verify = ReadTable(disk);
        if (verify.Style != style)
            throw new PartitionException($"A tabela {style} gravada não foi reconhecida na verificação (lido: {verify.Style}). {verify.Error}");
        return $"Disco {diskNumber} inicializado com tabela {style}. Espaço utilizável: {SizeUtil.FormatBytes(Math.Max(0, disk.SizeBytes - (style == PartitionStyle.Gpt ? (2L + GptLayout.GetEntryArraySectorCount(GptLayout.DefaultEntryCount, GptLayout.EntrySize, ss) + 1 + GptLayout.GetEntryArraySectorCount(GptLayout.DefaultEntryCount, GptLayout.EntrySize, ss)) * ss : 0)))}.";
    }

    // ------------------------------------------------------------------ criar partição

    public OperationResult CreatePartition(int diskNumber, CreatePartitionOptions options) =>
        Run($"Criar partição no disco {diskNumber}", ctx => CreateCore(diskNumber, options, ctx));

    private string CreateCore(int diskNumber, CreatePartitionOptions options, OpContext ctx)
    {
        var fs = options.FileSystem == FileSystemKind.Unknown ? FileSystemKind.Ntfs : options.FileSystem;
        if (fs is not (FileSystemKind.Ntfs or FileSystemKind.ExFat or FileSystemKind.Fat32 or FileSystemKind.Raw))
            throw new PartitionException($"Sistema de arquivos não suportado para criação: {fs.DisplayName()}.");
        string label = SanitizeLabel(options.Label, fs);
        if (!string.IsNullOrWhiteSpace(options.Label) && label != options.Label.Trim())
            ctx.Write($"Rótulo ajustado para \"{label}\" (limite de {fs.MaxLabelLength()} caracteres para {fs.DisplayName()}).");

        using var disk = OpenDisk(diskNumber, write: true);
        var table = ReadTable(disk);
        if (table.Style == PartitionStyle.Raw)
            throw new PartitionException("O disco não possui uma tabela de partições MBR/GPT válida. Inicialize o disco antes de criar partições.");
        var volumes = VolumeEnumerator.Enumerate();
        var info = BuildDiskInfo(disk, table, volumes);

        var region = LayoutPlanner.ChooseCreateRegion(info, options.FreeRegionStartLba)
            ?? throw new PartitionException("Não há espaço livre alinhado (mínimo 1 MB) disponível para uma nova partição.");
        long alignmentSectors = Math.Max(1, LayoutPlanner.DefaultAlignmentBytes / disk.SectorSize);
        long length;
        if (options.SizeBytes is null)
        {
            length = region.MaxSectors;
        }
        else
        {
            if (options.SizeBytes <= 0) throw new PartitionException("O tamanho da nova partição deve ser maior que zero.");
            long requestedSectors = (options.SizeBytes.Value + disk.SectorSize - 1) / disk.SectorSize;
            length = LayoutPlanner.AlignDown(requestedSectors, alignmentSectors);
            if (length <= 0 && requestedSectors >= alignmentSectors) length = alignmentSectors;
            if (length < alignmentSectors)
                throw new PartitionException($"O tamanho mínimo de uma partição é {SizeUtil.FormatBytes(alignmentSectors * disk.SectorSize)}.");
            if (length > region.MaxSectors)
            {
                long maxBytes = region.MaxSectors * disk.SectorSize;
                throw new PartitionException(
                    $"Não há espaço livre suficiente: solicitado {SizeUtil.FormatBytes(options.SizeBytes.Value)}, máximo disponível na região {SizeUtil.FormatBytes(maxBytes)}.");
            }
        }
        long start = region.StartLba;
        long end = start + length;
        if (table.Style == PartitionStyle.Mbr && (end > uint.MaxValue || length > uint.MaxValue))
            throw new PartitionException("A partição ultrapassa o limite de endereçamento da tabela MBR (2 TiB). Use GPT.");

        char? requestedLetter = null;
        if (options.LetterMode == LetterMode.Specific)
        {
            if (options.Letter is null) throw new PartitionException("Informe a letra de unidade desejada ou escolha Automática/Nenhuma.");
            requestedLetter = char.ToUpperInvariant(options.Letter.Value);
            if (requestedLetter < 'D' || requestedLetter > 'Z')
                throw new PartitionException($"Letra inválida: {requestedLetter}:. Use uma letra entre D: e Z:.");
            if (IsLetterInUse(requestedLetter.Value))
                throw new PartitionException($"A letra {requestedLetter}: já está em uso.");
        }

        ctx.Write($"Nova partição: início no setor {start} ({SizeUtil.FormatBytes(start * disk.SectorSize)}), tamanho {SizeUtil.FormatBytes(length * disk.SectorSize)} ({length} setores), tipo {fs.DisplayName()}{(label.Length > 0 ? $", rótulo \"{label}\"" : "")}.");
        CreateBackupFile(disk.Handle, table, diskNumber, ctx);

        if (table.Style == PartitionStyle.Mbr)
        {
            int slot = MbrLayout.FindFreeSlot(table.Sector0);
            if (slot < 0)
                throw new PartitionException("A tabela MBR já possui 4 partições primárias (o máximo suportado). Exclua uma partição ou use GPT.");
            var sector = (byte[])table.Sector0.Clone();
            uint signature = MbrLayout.GetDiskSignature(sector);
            if (signature == 0)
            {
                signature = NewDiskSignature();
                BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(440, 4), signature);
                ctx.Write($"Assinatura de disco MBR gerada: {signature:X8}.");
            }
            byte mbrType = fs == FileSystemKind.Fat32 ? (byte)0x0C : (byte)0x07;
            MbrLayout.SetEntry(sector, slot, 0x00, mbrType, (uint)start, (uint)length, useChs: true);
            WriteRangesVerified(disk.Handle, new[] { (0L, sector) }, ctx, $"Criação da partição no MBR (entrada {slot + 1})");
        }
        else
        {
            var header = table.GptHeader!;
            if ((ulong)end - 1 > header.LastUsableLba || (ulong)start < header.FirstUsableLba)
                throw new PartitionException("A região escolhida está fora da área utilizável da GPT.");
            int entryCount = (int)header.NumberOfPartitionEntries;
            int entrySize = (int)header.SizeOfPartitionEntry;
            int slot = PartitionTableCodec.FindFreeGptSlot(table.GptEntries!, entryCount, entrySize);
            if (slot < 0)
                throw new PartitionException($"A tabela GPT não tem mais entradas livres ({entryCount}).");
            string gptName = label.Length > 36 ? label[..36] : label;
            var entry = new GptPartitionEntry
            {
                Slot = slot,
                TypeGuid = GptGuids.BasicData,
                UniqueGuid = Guid.NewGuid(),
                StartLba = (ulong)start,
                EndLba = (ulong)(end - 1),
                Attributes = 0,
                Name = gptName,
            };
            var entries = (byte[])table.GptEntries!.Clone();
            GptLayout.WriteEntry(entries, entry);
            var writes = PartitionTableCodec.BuildGptWrites(table, entries);
            WriteRangesVerified(disk.Handle, writes, ctx, $"Criação da partição na GPT (entrada {slot + 1})");
        }

        long startOffset = start * disk.SectorSize;
        var volume = WaitForVolume(diskNumber, startOffset, 20000);
        if (volume is null)
        {
            return $"Partição criada na tabela do disco (setor inicial {start}, {SizeUtil.FormatBytes(length * disk.SectorSize)}), mas o Windows não reconheceu o volume em 20 s; formatação e letra não foram aplicadas.";
        }
        ctx.Write($"Volume reconhecido pelo Windows: {volume.GuidPath}");

        char? assignedLetter = null;
        bool temporaryLetter = false;
        bool needsFormat = fs is FileSystemKind.Ntfs or FileSystemKind.ExFat or FileSystemKind.Fat32;
        if (options.LetterMode == LetterMode.Specific && requestedLetter is char specific)
        {
            MountAtLetter(volume, specific, ctx);
            assignedLetter = specific;
        }
        else if (options.LetterMode == LetterMode.Auto)
        {
            char auto = PickFreeLetter(volume);
            MountAtLetter(volume, auto, ctx);
            assignedLetter = auto;
        }
        else if (needsFormat)
        {
            // Sem letra, mas format.com precisa de uma unidade: monta temporariamente e remove depois.
            char temp = PickFreeLetter(volume);
            MountAtLetter(volume, temp, ctx);
            assignedLetter = temp;
            temporaryLetter = true;
            ctx.Write($"Letra temporária {temp}: usada apenas para a formatação.");
        }
        else
        {
            // Sem letra e sem formatação: remove eventual letra atribuída automaticamente pelo Windows.
            var fresh = WaitForVolume(diskNumber, startOffset, 3000) ?? volume;
            foreach (string existing in fresh.DriveLetters)
            {
                if (existing.Length == 1) RemoveMountPoint($"{existing}:\\", ctx);
            }
        }

        if (needsFormat)
        {
            if (assignedLetter is not char letter)
                throw new PartitionException("Não foi possível obter uma letra de unidade para a formatação.");
            ctx.Write($"Executando format.com {letter}: /FS:{fs.FormatComName()}{(options.QuickFormat ? " /Q" : "")} /Y");
            var (ok, output) = RunFormat($"{letter}:", fs, options.QuickFormat);
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0))
                ctx.Write("  format> " + line);
            if (!ok)
                throw new PartitionException($"A partição foi criada na tabela, mas a formatação em {letter}: falhou: {SummarizeFormatOutput(output)}");
            if (label.Length > 0 && !NativeMethods.SetVolumeLabelW($"{letter}:\\", label))
                throw new PartitionException($"A partição foi criada e formatada, mas não foi possível definir o rótulo \"{label}\": {DeviceHandle.DescribeWin32(Marshal.GetLastWin32Error())}");
            if (temporaryLetter)
            {
                RemoveMountPoint($"{letter}:\\", ctx);
                assignedLetter = null;
                temporaryLetter = false;
            }
        }

        string? verifyFs = null;
        long verifySize = length * disk.SectorSize;
        try
        {
            var after = WaitForVolume(diskNumber, startOffset, 8000);
            if (after is not null)
            {
                verifyFs = after.HasFileSystem ? after.FileSystemName : "";
                if (after.TotalBytes > 0) verifySize = after.ExtentLength;
            }
        }
        catch { /* verificação é apenas informativa */ }

        string letterText = assignedLetter is char assigned ? $"montada em {assigned}:"
            : options.LetterMode == LetterMode.None && needsFormat ? "sem letra de unidade"
            : "sem letra de unidade";
        string fsText = needsFormat
            ? $"{fs.DisplayName()}{(verifyFs is not null && verifyFs.Length > 0 ? $" verificado como {verifyFs}" : "")}{(label.Length > 0 ? $", rótulo \"{label}\"" : "")}"
            : fs.DisplayName();
        return $"Partição criada ({SizeUtil.FormatBytes(verifySize)}, {fsText}, {letterText}).";
    }

    // ------------------------------------------------------------------ excluir partição

    public OperationResult DeletePartition(int diskNumber, int partitionNumber) =>
        Run($"Excluir partição {partitionNumber} do disco {diskNumber}", ctx => DeleteCore(diskNumber, partitionNumber, ctx));

    private string DeleteCore(int diskNumber, int partitionNumber, OpContext ctx)
    {
        using var disk = OpenDisk(diskNumber, write: true);
        var table = ReadTable(disk);
        if (table.Style == PartitionStyle.Raw)
            throw new PartitionException("O disco não possui uma tabela de partições MBR/GPT válida.");
        var volumes = VolumeEnumerator.Enumerate();
        var info = BuildDiskInfo(disk, table, volumes);
        var part = info.Partitions.FirstOrDefault(p => p.Number == partitionNumber)
            ?? throw new PartitionException($"Partição {partitionNumber} não encontrada no disco {diskNumber}.");
        var raw = table.FindByNumber(partitionNumber)!;

        if (part.IsProtected)
        {
            string reason = part.Volume?.IsSystem == true ? "é a partição do sistema/Windows"
                : table.Style == PartitionStyle.Mbr && raw.IsActive ? "está marcada como ativa (partição de inicialização)"
                : table.Style == PartitionStyle.Mbr && raw.IsExtended ? "é uma partição estendida (não suportada)"
                : table.Style == PartitionStyle.Gpt ? $"é uma partição protegida do tipo \"{part.TypeDisplay}\""
                : "está protegida";
            throw new PartitionException($"A partição {partitionNumber} não pode ser excluída porque {reason}.");
        }

        string description = part.Volume?.DriveLetter is string dl
            ? $"{dl}: {part.Volume.DisplayLabel}"
            : part.TypeDisplay;
        ctx.Write($"Excluindo partição {partitionNumber} ({SizeUtil.FormatBytes(part.Length)}, {description}).");
        CreateBackupFile(disk.Handle, table, diskNumber, ctx);

        DeviceHandle? lockedVolume = null;
        try
        {
            if (part.Volume is { } vol)
            {
                if (TryOpenVolume(vol, write: true, out lockedVolume, out int openError) && lockedVolume is not null)
                {
                    bool locked = false;
                    int lockError = 0;
                    for (int attempt = 0; attempt < 12; attempt++)
                    {
                        if (lockedVolume.TryIoctlNoOutput(NativeMethods.FSCTL_LOCK_VOLUME, null, out lockError))
                        {
                            locked = true;
                            break;
                        }
                        Thread.Sleep(250);
                    }
                    if (locked)
                    {
                        ctx.Write("Volume bloqueado para exclusão.");
                    }
                    else if (vol.HasFileSystem)
                    {
                        throw new PartitionException(
                            $"O volume {vol.GuidPath} está em uso e não pôde ser bloqueado ({DeviceHandle.DescribeWin32(lockError)}). Feche programas, arquivos e pastas abertos nesse volume e tente novamente.");
                    }
                    else
                    {
                        ctx.Write($"Aviso: não foi possível bloquear o volume sem sistema de arquivos ({DeviceHandle.DescribeWin32(lockError)}); continuando.");
                    }

                    if (locked)
                    {
                        if (lockedVolume.TryIoctlNoOutput(NativeMethods.FSCTL_DISMOUNT_VOLUME, null, out int dismountError))
                            ctx.Write("Volume desmontado.");
                        else
                            ctx.Write($"Aviso: FSCTL_DISMOUNT_VOLUME falhou ({DeviceHandle.DescribeWin32(dismountError)}); continuando.");
                    }

                    foreach (string letter in vol.DriveLetters)
                    {
                        if (letter.Length == 1) RemoveMountPoint($"{letter}:\\", ctx);
                    }
                    foreach (string mountPoint in vol.MountPoints) RemoveMountPoint(mountPoint, ctx);
                }
                else
                {
                    ctx.Write($"Aviso: não foi possível abrir o volume para bloqueio ({DeviceHandle.DescribeWin32(openError)}).");
                }
            }

            if (table.Style == PartitionStyle.Mbr)
            {
                var sector = (byte[])table.Sector0.Clone();
                MbrLayout.ClearEntry(sector, raw.Slot);
                WriteRangesVerified(disk.Handle, new[] { (0L, sector) }, ctx, $"Exclusão da partição no MBR (entrada {raw.Slot + 1})");
            }
            else
            {
                var entries = (byte[])table.GptEntries!.Clone();
                GptLayout.WriteEntry(entries, new GptPartitionEntry { Slot = raw.Slot });
                var writes = PartitionTableCodec.BuildGptWrites(table, entries);
                WriteRangesVerified(disk.Handle, writes, ctx, $"Exclusão da partição na GPT (entrada {raw.Slot + 1})");
            }
        }
        finally
        {
            lockedVolume?.Dispose();
        }

        bool gone = WaitForVolumeGone(diskNumber, part.StartOffset, 8000);
        var verify = ReadTable(disk);
        if (verify.FindByNumber(partitionNumber) is not null)
            throw new PartitionException("A partição ainda aparece na tabela após a exclusão. Verifique o disco.");
        if (!gone) ctx.Write("Aviso: o volume antigo ainda foi listado pelo Windows após a exclusão (pode sumir em instantes).");
        return $"Partição {partitionNumber} excluída. {SizeUtil.FormatBytes(part.Length)} liberados como espaço não alocado.";
    }

    // ------------------------------------------------------------------ formatar partição

    public OperationResult FormatPartition(int diskNumber, int partitionNumber, FormatOptions options) =>
        Run($"Formatar partição {partitionNumber} do disco {diskNumber}", ctx => FormatCore(diskNumber, partitionNumber, options, ctx));

    private string FormatCore(int diskNumber, int partitionNumber, FormatOptions options, OpContext ctx)
    {
        var fs = options.FileSystem == FileSystemKind.Unknown ? FileSystemKind.Ntfs : options.FileSystem;
        if (fs is not (FileSystemKind.Ntfs or FileSystemKind.ExFat or FileSystemKind.Fat32))
            throw new PartitionException($"Sistema de arquivos não suportado para formatação: {fs.DisplayName()}.");
        string label = SanitizeLabel(options.Label, fs);

        using var disk = OpenDisk(diskNumber, write: false);
        var table = ReadTable(disk);
        if (table.Style == PartitionStyle.Raw)
            throw new PartitionException("O disco não possui uma tabela de partições MBR/GPT válida.");
        var info = BuildDiskInfo(disk, table, VolumeEnumerator.Enumerate());
        var part = info.Partitions.FirstOrDefault(p => p.Number == partitionNumber)
            ?? throw new PartitionException($"Partição {partitionNumber} não encontrada no disco {diskNumber}.");
        if (part.IsProtected || part.Volume?.IsSystem == true)
            throw new PartitionException("Não é permitido formatar a partição do sistema ou uma partição protegida.");
        if (part.Volume is not { } vol)
            throw new PartitionException("O volume desta partição não foi reconhecido pelo Windows; não é possível formatá-lo.");

        ctx.Write($"Formatando partição {partitionNumber} ({SizeUtil.FormatBytes(part.Length)}) como {fs.DisplayName()}{(label.Length > 0 ? $", rótulo \"{label}\"" : "")}.");
        char? letter = vol.DriveLetter is { Length: 1 } existing ? existing[0] : null;
        bool temporaryLetter = false;
        if (letter is null)
        {
            char temp = PickFreeLetter(vol);
            MountAtLetter(vol, temp, ctx);
            letter = temp;
            temporaryLetter = true;
            ctx.Write($"Letra temporária {temp}: usada apenas para a formatação.");
        }

        ctx.Write($"Executando format.com {letter}: /FS:{fs.FormatComName()}{(options.Quick ? " /Q" : "")} /Y");
        var (ok, output) = RunFormat($"{letter}:", fs, options.Quick);
        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0))
            ctx.Write("  format> " + line);
        if (!ok)
            throw new PartitionException($"Falha ao formatar {letter}: com {fs.DisplayName()}: {SummarizeFormatOutput(output)}");
        if (label.Length > 0 && !NativeMethods.SetVolumeLabelW($"{letter}:\\", label))
            throw new PartitionException($"O volume foi formatado como {fs.DisplayName()}, mas não foi possível definir o rótulo \"{label}\": {DeviceHandle.DescribeWin32(Marshal.GetLastWin32Error())}");

        if (temporaryLetter)
        {
            RemoveMountPoint($"{letter}:\\", ctx);
            letter = null;
        }

        string verify = "";
        var after = WaitForVolume(diskNumber, part.StartOffset, 8000);
        if (after is not null) verify = after.HasFileSystem ? $" (verificado: {after.FileSystemName})" : "";
        return $"Partição {partitionNumber} formatada como {fs.DisplayName()}{verify}{(label.Length > 0 ? $", rótulo \"{label}\"" : "")}{(letter is char l ? $", montada em {l}:" : ", sem letra de unidade")}.";
    }

    // ------------------------------------------------------------------ estender partição

    public OperationResult ExtendPartition(int diskNumber, int partitionNumber, ExtendOptions options) =>
        Run($"Estender partição {partitionNumber} do disco {diskNumber}", ctx => ExtendCore(diskNumber, partitionNumber, options, ctx));

    private string ExtendCore(int diskNumber, int partitionNumber, ExtendOptions options, OpContext ctx)
    {
        using var disk = OpenDisk(diskNumber, write: true);
        var table = ReadTable(disk);
        if (table.Style == PartitionStyle.Raw)
            throw new PartitionException("O disco não possui uma tabela de partições MBR/GPT válida.");
        var info = BuildDiskInfo(disk, table, VolumeEnumerator.Enumerate());
        var part = info.Partitions.FirstOrDefault(p => p.Number == partitionNumber)
            ?? throw new PartitionException($"Partição {partitionNumber} não encontrada no disco {diskNumber}.");
        var raw = table.FindByNumber(partitionNumber)!;

        if (part.IsProtected || part.Volume?.IsSystem == true)
            throw new PartitionException("Não é permitido estender a partição do sistema/Windows ou uma partição protegida.");
        if (table.Style == PartitionStyle.Mbr && raw.IsExtended)
            throw new PartitionException("Não é possível estender partições estendidas (não suportadas).");
        if (table.Style == PartitionStyle.Mbr && raw.IsActive)
            throw new PartitionException("Não é possível estender a partição ativa de inicialização.");

        var vol = part.Volume;
        if (vol is not null && vol.HasFileSystem && !vol.IsNtfs && !vol.IsRefs)
            throw new PartitionException($"Não é possível estender volumes {vol.DisplayName} pelo Windows (apenas NTFS e ReFS têm extensão online suportada).");

        var gap = info.FreeRegions.FirstOrDefault(f => f.StartLba == part.EndLba)
            ?? throw new PartitionException("Não há espaço livre imediatamente após esta partição para estendê-la.");
        long newLength = LayoutPlanner.PlanExtendLength(part.StartLba, part.LengthSectors, gap.EndLba, options.ByBytes, disk.SectorSize);
        if (table.Style == PartitionStyle.Mbr && (part.StartLba + newLength) > uint.MaxValue)
            throw new PartitionException("O novo tamanho ultrapassa o limite de endereçamento da tabela MBR (2 TiB).");
        long deltaSectors = newLength - part.LengthSectors;
        long deltaBytes = deltaSectors * disk.SectorSize;
        long newSizeBytes = newLength * disk.SectorSize;

        if (vol is not null && vol.HasFileSystem)
        {
            long minDelta = vol.BytesPerCluster > 0 ? vol.BytesPerCluster : disk.SectorSize;
            if (deltaBytes < minDelta)
                throw new PartitionException(
                    $"O espaço adicional ({SizeUtil.FormatBytes(deltaBytes)}) é menor que um cluster do sistema de arquivos ({SizeUtil.FormatBytes(minDelta)}). Estenda em pelo menos esse valor.");
        }

        ctx.Write($"Estendendo partição {partitionNumber}: {SizeUtil.FormatBytes(part.Length)} -> {SizeUtil.FormatBytes(newSizeBytes)} (+{SizeUtil.FormatBytes(deltaBytes)}).");
        CreateBackupFile(disk.Handle, table, diskNumber, ctx);

        ChangePartitionLength(disk, vol, table, raw, newLength, ctx, "Estender partição");

        if (vol is not null && vol.HasFileSystem)
        {
            if (!TryExtendFilesystem(vol, part.LengthSectors, newLength, ctx, out string fsError))
            {
                ctx.Write("Falha ao estender o sistema de arquivos: " + fsError);
                bool rolledBack;
                try
                {
                    var extendedRaw = new RawPartition
                    {
                        Slot = raw.Slot, Number = raw.Number, StartLba = raw.StartLba, LengthSectors = newLength,
                        MbrType = raw.MbrType, IsActive = raw.IsActive, IsExtended = raw.IsExtended,
                        GptType = raw.GptType, GptUnique = raw.GptUnique, GptAttributes = raw.GptAttributes, GptName = raw.GptName,
                    };
                    ChangePartitionLength(disk, vol, ReadTable(disk), extendedRaw, part.LengthSectors, ctx, "Reverter tamanho da partição");
                    rolledBack = true;
                }
                catch (Exception ex)
                {
                    ctx.Write("Falha ao reverter o tamanho da partição: " + ex.Message);
                    rolledBack = false;
                }
                throw new PartitionException(
                    $"Não foi possível estender o sistema de arquivos {vol.DisplayName}: {fsError}. " +
                    (rolledBack ? "A partição foi restaurada ao tamanho original." : "ATENÇÃO: a partição ficou maior que o volume; o sistema de arquivos não foi estendido."));
            }

            var after = WaitForVolume(diskNumber, part.StartOffset, 8000);
            if (after is not null && after.NtfsNumberSectors > 0)
                ctx.Write($"Volume após extensão: {after.NtfsNumberSectors} setores ({SizeUtil.FormatBytes(after.NtfsNumberSectors * disk.SectorSize)}), tamanho total {SizeUtil.FormatBytes(after.TotalBytes)}.");
        }
        else
        {
            ctx.Write("Partição sem sistema de arquivos reconhecido: apenas o tamanho da partição foi ampliado.");
        }

        var verify = ReadTable(disk);
        if (verify.FindByNumber(partitionNumber)?.LengthSectors != newLength)
            throw new PartitionException("O tamanho da partição na tabela não confere com o esperado após a extensão.");

        var afterVol = WaitForVolume(diskNumber, part.StartOffset, 5000);
        string fsInfo = "";
        if (afterVol is not null && afterVol.HasFileSystem)
        {
            long volBytes = afterVol.NtfsNumberSectors > 0 ? afterVol.NtfsNumberSectors * disk.SectorSize : afterVol.TotalBytes;
            if (volBytes > 0) fsInfo = $" Volume {afterVol.DisplayName}: {SizeUtil.FormatBytes(volBytes)}.";
        }
        return $"Partição {partitionNumber} estendida para {SizeUtil.FormatBytes(newSizeBytes)} (+{SizeUtil.FormatBytes(deltaBytes)}).{fsInfo}";
    }

    private static bool TryExtendFilesystem(VolumeInfo vol, long oldPartSectors, long newPartSectors, OpContext ctx, out string error)
    {
        error = "";
        if (!TryOpenVolume(vol, write: true, out var volumeHandle, out int openError) || volumeHandle is null)
        {
            error = "não foi possível abrir o volume: " + DeviceHandle.DescribeWin32(openError);
            return false;
        }

        using (volumeHandle)
        {
            long oldVolumeSectors = vol.NtfsNumberSectors > 0 ? vol.NtfsNumberSectors : oldPartSectors;
            long currentPartSectors = newPartSectors - (newPartSectors - oldPartSectors);
            int clusterSectors = vol.BytesPerCluster > 0 && vol.BytesPerSector > 0 ? Math.Max(1, vol.BytesPerCluster / vol.BytesPerSector) : 1;

            var candidates = new List<long>();
            void Add(long sectors)
            {
                if (sectors <= 0) return;
                long aligned = clusterSectors > 1 ? sectors - (sectors % clusterSectors) : sectors;
                if (aligned > 0 && aligned != sectors && !candidates.Contains(aligned)) candidates.Add(aligned);
                if (!candidates.Contains(sectors)) candidates.Add(sectors);
            }

            if (vol.NtfsNumberSectors > 0)
            {
                long slack = Math.Max(1, oldPartSectors - vol.NtfsNumberSectors);
                Add(newPartSectors - slack);
                Add(newPartSectors - 1);
                Add(newPartSectors);
            }
            else
            {
                Add(newPartSectors - 1);
                Add(newPartSectors);
            }

            int lastError = 0;
            foreach (long target in candidates)
            {
                if (target <= oldVolumeSectors) continue;
                var input = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(input, target);
                if (volumeHandle.TryIoctlNoOutput(NativeMethods.FSCTL_EXTEND_VOLUME, input, out lastError))
                {
                    ctx.Write($"FSCTL_EXTEND_VOLUME (novo tamanho do volume: {target} setores = {SizeUtil.FormatBytes(target * (vol.BytesPerSector > 0 ? vol.BytesPerSector : 512))}): OK.");
                    return true;
                }
                ctx.Write($"FSCTL_EXTEND_VOLUME ({target} setores) falhou: {DeviceHandle.DescribeWin32(lastError)}.");
            }
            error = DeviceHandle.DescribeWin32(lastError);
            return false;
        }
    }

    // ------------------------------------------------------------------ encolher partição

    public OperationResult ShrinkPartition(int diskNumber, int partitionNumber, ShrinkOptions options) =>
        Run($"Encolher partição {partitionNumber} do disco {diskNumber}", ctx => ShrinkCore(diskNumber, partitionNumber, options, ctx));

    private string ShrinkCore(int diskNumber, int partitionNumber, ShrinkOptions options, OpContext ctx)
    {
        using var disk = OpenDisk(diskNumber, write: true);
        var table = ReadTable(disk);
        if (table.Style == PartitionStyle.Raw)
            throw new PartitionException("O disco não possui uma tabela de partições MBR/GPT válida.");
        var info = BuildDiskInfo(disk, table, VolumeEnumerator.Enumerate());
        var part = info.Partitions.FirstOrDefault(p => p.Number == partitionNumber)
            ?? throw new PartitionException($"Partição {partitionNumber} não encontrada no disco {diskNumber}.");
        var raw = table.FindByNumber(partitionNumber)!;

        if (part.IsProtected || part.Volume?.IsSystem == true)
            throw new PartitionException("Não é permitido encolher a partição do sistema/Windows ou uma partição protegida.");
        if (table.Style == PartitionStyle.Mbr && raw.IsExtended)
            throw new PartitionException("Não é possível encolher partições estendidas (não suportadas).");
        if (part.Volume is not { } vol)
            throw new PartitionException("O volume desta partição não foi reconhecido pelo Windows. Só é possível encolher volumes NTFS montáveis.");
        if (!vol.IsNtfs || vol.NtfsNumberSectors <= 0)
            throw new PartitionException($"Só é possível encolher volumes NTFS (o volume atual é {vol.DisplayName}).");

        long newLength = LayoutPlanner.PlanShrinkLength(part.StartLba, part.LengthSectors, options, disk.SectorSize);
        if (table.Style == PartitionStyle.Mbr && (part.StartLba + newLength) > uint.MaxValue)
            throw new PartitionException("O tamanho excede o limite de endereçamento da tabela MBR.");
        long deltaSectors = part.LengthSectors - newLength;
        long deltaBytes = deltaSectors * disk.SectorSize;
        long newSizeBytes = newLength * disk.SectorSize;

        long slack = Math.Max(1, part.LengthSectors - vol.NtfsNumberSectors);
        long newVolumeSectors = newLength - slack;
        if (newVolumeSectors <= 0)
            throw new PartitionException($"O novo tamanho ({SizeUtil.FormatBytes(newSizeBytes)}) é pequeno demais para o volume NTFS.");

        ctx.Write($"Encolhendo partição {partitionNumber}{(vol.DriveLetter is string letterName ? $" ({letterName}:)" : "")}: {SizeUtil.FormatBytes(part.Length)} -> {SizeUtil.FormatBytes(newSizeBytes)} (NTFS: {vol.NtfsNumberSectors} -> {newVolumeSectors} setores).");
        CreateBackupFile(disk.Handle, table, diskNumber, ctx);

        if (!TryOpenVolume(vol, write: true, out var volumeHandle, out int openError) || volumeHandle is null)
            throw new PartitionException($"Não foi possível abrir o volume para encolher: {DeviceHandle.DescribeWin32(openError)}");
        using (volumeHandle)
        {
            if (!ShrinkCall(volumeHandle, 1, newVolumeSectors, out int err))
            {
                throw new PartitionException(
                    $"Não foi possível preparar a redução do volume NTFS: {DeviceHandle.DescribeWin32(err)}. " +
                    "Verifique se há arquivos bloqueados ou não movíveis no fim do volume, pontos de análise, hibernação ou arquivo de paginação.");
            }
            ctx.Write($"FSCTL_SHRINK_VOLUME (preparar para {newVolumeSectors} setores): OK.");
            if (!ShrinkCall(volumeHandle, 2, 0, out err))
            {
                bool aborted = ShrinkCall(volumeHandle, 3, 0, out int abortError);
                ctx.Write($"FSCTL_SHRINK_VOLUME (confirmar) falhou: {DeviceHandle.DescribeWin32(err)}" +
                          (aborted ? "; redução cancelada com ShrinkAbort." : $"; falha também ao cancelar: {DeviceHandle.DescribeWin32(abortError)}"));
                string hint = err == NativeMethods.ERROR_ACCESS_DENIED
                    ? " Ainda há arquivos ou metadados do NTFS além do novo limite do volume (por exemplo, metadados internos do NTFS, arquivo de paginação, hibernação, pontos de análise ou pastas do sistema). Tente encolher uma quantidade menor."
                    : "";
                throw new PartitionException($"O NTFS não pôde concluir a redução do volume: {DeviceHandle.DescribeWin32(err)}.{hint}");
            }
            ctx.Write("FSCTL_SHRINK_VOLUME (confirmar): OK.");
        }

        ChangePartitionLength(disk, vol, table, raw, newLength, ctx, "Encolher partição");

        var verify = ReadTable(disk);
        if (verify.FindByNumber(partitionNumber)?.LengthSectors != newLength)
            throw new PartitionException("O tamanho da partição na tabela não confere com o esperado após a redução.");

        var afterVol = WaitForVolume(diskNumber, part.StartOffset, 8000);
        long ntfsAfter = afterVol?.NtfsNumberSectors ?? newVolumeSectors;
        string letterInfo = afterVol?.DriveLetter is string afterLetter ? $" Volume montado em {afterLetter}:." : "";
        return $"Partição {partitionNumber} encolhida para {SizeUtil.FormatBytes(newSizeBytes)} (NTFS: {SizeUtil.FormatBytes(ntfsAfter * disk.SectorSize)}). {SizeUtil.FormatBytes(deltaBytes)} liberados como espaço não alocado.{letterInfo}";
    }

    // ------------------------------------------------------------------ letra, rótulo, backup, restauração

    public OperationResult SetDriveLetter(int diskNumber, int partitionNumber, char letter) =>
        Run($"Atribuir letra {char.ToUpperInvariant(letter)}: à partição {partitionNumber} do disco {diskNumber}",
            ctx => SetDriveLetterCore(diskNumber, partitionNumber, letter, ctx));

    private string SetDriveLetterCore(int diskNumber, int partitionNumber, char letter, OpContext ctx)
    {
        letter = char.ToUpperInvariant(letter);
        if (letter < 'D' || letter > 'Z')
            throw new PartitionException($"Letra inválida: {letter}:. Use uma letra entre D: e Z:.");
        var part = FindPartitionForVolume(diskNumber, partitionNumber);
        if (part.Volume is not { } vol)
            throw new PartitionException("O volume desta partição não foi reconhecido pelo Windows.");
        if (part.Volume.IsSystem)
            throw new PartitionException("Não é permitido alterar a letra do volume do sistema.");
        if (vol.DriveLetters.Count == 1 && vol.DriveLetters[0][0] == letter)
        {
            ctx.Write($"O volume já está montado em {letter}:.");
            return $"A partição {partitionNumber} já está montada em {letter}:.";
        }
        if (IsLetterInUse(letter))
            throw new PartitionException($"A letra {letter}: já está em uso por outro volume.");
        foreach (string old in vol.DriveLetters)
            if (old.Length == 1) RemoveMountPoint($"{old}:\\", ctx);
        MountAtLetter(vol, letter, ctx);
        var verify = WaitForVolume(diskNumber, part.StartOffset, 5000);
        if (verify is null || !verify.DriveLetters.Contains(letter.ToString()))
            throw new PartitionException($"A letra {letter}: não apareceu na verificação do volume.");
        return $"Letra {letter}: atribuída à partição {partitionNumber}.";
    }

    public OperationResult RemoveDriveLetter(int diskNumber, int partitionNumber) =>
        Run($"Remover letra da partição {partitionNumber} do disco {diskNumber}", ctx => RemoveDriveLetterCore(diskNumber, partitionNumber, ctx));

    private string RemoveDriveLetterCore(int diskNumber, int partitionNumber, OpContext ctx)
    {
        var part = FindPartitionForVolume(diskNumber, partitionNumber);
        if (part.Volume is not { } vol)
            throw new PartitionException("O volume desta partição não foi reconhecido pelo Windows.");
        if (vol.IsSystem)
            throw new PartitionException("Não é permitido remover a letra do volume do sistema.");
        if (vol.DriveLetters.Count == 0)
        {
            ctx.Write("O volume já está sem letra de unidade.");
            return $"A partição {partitionNumber} já está sem letra de unidade.";
        }
        foreach (string letter in vol.DriveLetters)
            if (letter.Length == 1) RemoveMountPoint($"{letter}:\\", ctx);
        var verify = WaitForVolume(diskNumber, part.StartOffset, 5000);
        if (verify is not null && verify.DriveLetters.Count > 0)
            throw new PartitionException("A letra de unidade ainda aparece na verificação do volume.");
        return $"Letra de unidade removida da partição {partitionNumber}.";
    }

    public OperationResult SetLabel(int diskNumber, int partitionNumber, string label) =>
        Run($"Definir rótulo da partição {partitionNumber} do disco {diskNumber}", ctx => SetLabelCore(diskNumber, partitionNumber, label, ctx));

    private string SetLabelCore(int diskNumber, int partitionNumber, string label, OpContext ctx)
    {
        var part = FindPartitionForVolume(diskNumber, partitionNumber);
        if (part.Volume is not { } vol)
            throw new PartitionException("O volume desta partição não foi reconhecido pelo Windows.");
        if (vol.IsSystem)
            throw new PartitionException("Não é permitido alterar o rótulo do volume do sistema.");
        if (!vol.HasFileSystem)
            throw new PartitionException("O volume não possui sistema de arquivos reconhecido (formate-o antes de definir um rótulo).");
        string sanitized = SanitizeLabel(label, vol.Kind);
        if (sanitized.Length > 0 && sanitized.All(c => c == ' '))
            sanitized = "";
        string root = vol.DriveLetter is string letter ? $"{letter}:\\" : vol.DevicePath;
        if (!NativeMethods.SetVolumeLabelW(root, sanitized.Length == 0 ? null : sanitized))
        {
            int error = Marshal.GetLastWin32Error();
            throw new PartitionException($"Não foi possível definir o rótulo: {DeviceHandle.DescribeWin32(error)}");
        }
        ctx.Write($"Rótulo definido como \"{sanitized}\".");
        var verify = WaitForVolume(diskNumber, part.StartOffset, 5000);
        return $"Rótulo da partição {partitionNumber} definido como \"{sanitized}\"{(verify is not null && !string.IsNullOrEmpty(verify.Label) ? $" (verificado: \"{verify.Label}\")" : "")}.";
    }

    private PartitionInfo FindPartitionForVolume(int diskNumber, int partitionNumber)
    {
        using var disk = OpenDisk(diskNumber, write: false);
        var table = ReadTable(disk);
        if (table.Style == PartitionStyle.Raw)
            throw new PartitionException("O disco não possui uma tabela de partições MBR/GPT válida.");
        var info = BuildDiskInfo(disk, table, VolumeEnumerator.Enumerate());
        return info.Partitions.FirstOrDefault(p => p.Number == partitionNumber)
            ?? throw new PartitionException($"Partição {partitionNumber} não encontrada no disco {diskNumber}.");
    }

    public OperationResult BackupDiskTable(int diskNumber) =>
        Run($"Fazer backup da tabela de partições do disco {diskNumber}", ctx =>
        {
            using var disk = OpenDisk(diskNumber, write: false);
            var table = ReadTable(disk);
            if (table.Style == PartitionStyle.Raw)
                throw new PartitionException("O disco não possui uma tabela MBR/GPT reconhecida para copiar.");
            string file = CreateBackupFile(disk.Handle, table, diskNumber, ctx);
            return $"Backup da tabela {table.Style} do disco {diskNumber} salvo em {file}.";
        });

    public OperationResult RestoreBackup(string backupFile, bool diskNumberFromFile = true) =>
        Run($"Restaurar tabela de partições a partir de {backupFile}", ctx =>
        {
            var backup = TableBackup.ReadFile(backupFile);
            using var disk = OpenDisk(backup.DiskNumber, write: true);
            if (backup.TotalSectors != disk.TotalSectors)
                throw new PartitionException(
                    $"O backup pertence a um disco com {backup.TotalSectors} setores, mas o disco {disk.Number} tem {disk.TotalSectors} setores. Restauração recusada por segurança.");
            foreach (var range in backup.Ranges)
            {
                if (range.Offset < 0 || range.Offset + range.Data.Length > disk.SizeBytes)
                    throw new PartitionException("O backup contém um intervalo fora dos limites do disco.");
            }
            var currentTable = ReadTable(disk);
            CreateBackupFile(disk.Handle, currentTable, disk.Number, ctx);
            var writes = backup.Ranges.Select(r => (r.Offset, r.Data)).ToList();
            WriteRangesVerified(disk.Handle, writes, ctx, $"Restauração da tabela {backup.Style} do disco {disk.Number}");
            var verify = ReadTable(disk);
            if (verify.Style != backup.Style)
                throw new PartitionException($"A tabela restaurada não foi reconhecida como {backup.Style} (lido: {verify.Style}). {verify.Error}");
            return $"Tabela {backup.Style} do disco {disk.Number} restaurada a partir de {Path.GetFileName(backupFile)} ({backup.Ranges.Count} intervalo(s), criada em {backup.CreatedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}).";
        });
}
