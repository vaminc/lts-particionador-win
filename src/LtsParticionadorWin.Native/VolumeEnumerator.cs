using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using LtsParticionadorWin.Core;

namespace LtsParticionadorWin.Native;

/// <summary>Enumera volumes montáveis via FindFirstVolumeW e consulta extensões, rótulo, sistema de arquivos e NTFS.</summary>
internal static class VolumeEnumerator
{
    private const int ExtentSize = 24;

    public static List<VolumeInfo> Enumerate()
    {
        var result = new List<VolumeInfo>();
        var buffer = new StringBuilder(1024);
        IntPtr find = NativeMethods.FindFirstVolumeW(buffer, buffer.Capacity);
        if (find == new IntPtr(-1) || find == IntPtr.Zero) return result;

        try
        {
            // Evita caixas de diálogo do Windows para mídia removível vazia.
            NativeMethods.SetThreadErrorMode(NativeMethods.SEM_FAILCRITICALERRORS | NativeMethods.SEM_NOOPENFILEERRORBOX, out _);
            do
            {
                string guidPath = buffer.ToString();
                if (string.IsNullOrWhiteSpace(guidPath)) continue;
                var info = TryReadVolume(guidPath);
                if (info is not null) result.Add(info);
            }
            while (NativeMethods.FindNextVolumeW(find, buffer, buffer.Capacity));
        }
        finally
        {
            NativeMethods.FindVolumeClose(find);
        }
        return result;
    }

    private static VolumeInfo? TryReadVolume(string guidPath)
    {
        if (!guidPath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return null;
        if (!guidPath.EndsWith('\\')) guidPath += "\\";
        // CreateFileW não aceita o GUID de volume com a barra invertida final (retorna ERROR_PATH_NOT_FOUND).
        string devicePath = @"\\.\" + guidPath.Substring(4).TrimEnd('\\');

        if (!DeviceHandle.TryOpen(devicePath, write: false, out var handle, out _) || handle is null)
            return null;

        using (handle)
        {
            var extentBuffer = new byte[1024];
            if (!handle.TryIoctl(NativeMethods.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, extentBuffer, out int returned, out int error))
            {
                if (error == NativeMethods.ERROR_MORE_DATA)
                {
                    extentBuffer = new byte[64 * 1024];
                    if (!handle.TryIoctl(NativeMethods.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, extentBuffer, out returned, out _))
                        return null;
                }
                else
                {
                    return null;
                }
            }

            if (returned < 8) return null;
            uint extentCount = BinaryPrimitives.ReadUInt32LittleEndian(extentBuffer.AsSpan(0, 4));
            if (extentCount == 0) return null;
            int diskNumber = (int)BinaryPrimitives.ReadUInt32LittleEndian(extentBuffer.AsSpan(8, 4));
            long startOffset = BinaryPrimitives.ReadInt64LittleEndian(extentBuffer.AsSpan(16, 8));
            long extentLength = BinaryPrimitives.ReadInt64LittleEndian(extentBuffer.AsSpan(24, 8));

            // Pontos de montagem (letras e pastas).
            var mountPoints = ReadMountPoints(guidPath);
            var letters = mountPoints
                .Where(p => p.Length == 3 && char.IsLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/'))
                .Select(p => char.ToUpperInvariant(p[0]).ToString())
                .Distinct()
                .ToList();
            var folders = mountPoints.Where(p => !(p.Length == 3 && char.IsLetter(p[0]) && p[1] == ':')).ToList();

            string rootPath = letters.Count > 0 ? letters[0] + ":\\" : guidPath;

            string label = "";
            string serial = "";
            string fsName = "";
            var labelBuffer = new StringBuilder(261);
            var fsBuffer = new StringBuilder(261);
            if (NativeMethods.GetVolumeInformationW(rootPath, labelBuffer, labelBuffer.Capacity, out uint serialNumber, out _, out _, fsBuffer, fsBuffer.Capacity))
            {
                label = labelBuffer.ToString();
                fsName = fsBuffer.ToString();
                serial = serialNumber.ToString("X8");
            }
            else if (!ReferenceEquals(rootPath, guidPath))
            {
                // Sem letra pode falhar em um caminho e funcionar no GUID; tenta novamente.
                labelBuffer.Clear();
                fsBuffer.Clear();
                if (NativeMethods.GetVolumeInformationW(guidPath, labelBuffer, labelBuffer.Capacity, out serialNumber, out _, out _, fsBuffer, fsBuffer.Capacity))
                {
                    label = labelBuffer.ToString();
                    fsName = fsBuffer.ToString();
                    serial = serialNumber.ToString("X8");
                }
            }

            long totalBytes = 0;
            long freeBytes = 0;
            if (NativeMethods.GetDiskFreeSpaceExW(rootPath, out ulong freeAvail, out ulong total, out ulong totalFree))
            {
                totalBytes = (long)total;
                freeBytes = (long)totalFree;
            }
            else if (!ReferenceEquals(rootPath, guidPath) && NativeMethods.GetDiskFreeSpaceExW(guidPath, out freeAvail, out total, out totalFree))
            {
                totalBytes = (long)total;
                freeBytes = (long)totalFree;
            }

            long ntfsSectors = 0, totalClusters = 0, freeClusters = 0;
            int bytesPerSector = 0, bytesPerCluster = 0;
            if (fsName.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || fsName.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
            {
                var ntfs = new byte[512];
                if (handle.TryIoctl(NativeMethods.FSCTL_GET_NTFS_VOLUME_DATA, null, ntfs, out int nret, out _) && nret >= 56)
                {
                    ntfsSectors = BinaryPrimitives.ReadInt64LittleEndian(ntfs.AsSpan(8, 8));
                    totalClusters = BinaryPrimitives.ReadInt64LittleEndian(ntfs.AsSpan(16, 8));
                    freeClusters = BinaryPrimitives.ReadInt64LittleEndian(ntfs.AsSpan(24, 8));
                    bytesPerSector = (int)BinaryPrimitives.ReadUInt32LittleEndian(ntfs.AsSpan(40, 4));
                    bytesPerCluster = (int)BinaryPrimitives.ReadUInt32LittleEndian(ntfs.AsSpan(44, 4));
                    if (totalBytes == 0 && totalClusters > 0 && bytesPerCluster > 0)
                        totalBytes = totalClusters * bytesPerCluster;
                    if (freeBytes == 0 && freeClusters > 0 && bytesPerCluster > 0)
                        freeBytes = freeClusters * bytesPerCluster;
                }
            }

            return new VolumeInfo
            {
                GuidPath = guidPath,
                DevicePath = devicePath,
                DiskNumber = diskNumber,
                ExtentCount = (int)extentCount,
                StartOffset = startOffset,
                ExtentLength = extentLength,
                Label = label,
                FileSystemName = fsName,
                SerialNumber = serial,
                DriveLetters = letters,
                MountPoints = folders,
                TotalBytes = totalBytes,
                FreeBytes = freeBytes,
                NtfsNumberSectors = ntfsSectors,
                NtfsTotalClusters = totalClusters,
                NtfsFreeClusters = freeClusters,
                BytesPerSector = bytesPerSector,
                BytesPerCluster = bytesPerCluster,
                IsSystem = IsSystemVolume(letters, folders),
            };
        }
    }

    private static List<string> ReadMountPoints(string guidPath)
    {
        var result = new List<string>();
        uint needed = 0;
        var buf = new char[1024];
        bool ok = NativeMethods.GetVolumePathNamesForVolumeNameW(guidPath, buf, (uint)buf.Length, out needed);
        if (!ok && needed > buf.Length)
        {
            buf = new char[needed + 2];
            ok = NativeMethods.GetVolumePathNamesForVolumeNameW(guidPath, buf, (uint)buf.Length, out needed);
        }
        if (!ok) return result;

        int start = 0;
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i] != '\0') continue;
            if (i == start) break; // fim da lista com dois terminadores
            result.Add(new string(buf, start, i - start));
            start = i + 1;
        }
        return result;
    }

    private static bool IsSystemVolume(List<string> letters, List<string> folders)
    {
        string? systemDrive = Environment.GetEnvironmentVariable("SystemDrive");
        if (!string.IsNullOrEmpty(systemDrive))
        {
            string letter = systemDrive.TrimEnd('\\').ToUpperInvariant();
            if (letter.Length >= 1 && letters.Any(l => string.Equals(l, letter[..1], StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windowsDir))
        {
            string root = Path.GetPathRoot(windowsDir) ?? "";
            if (root.Length >= 2 && letters.Any(l => string.Equals(l + ":\\", root, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}
