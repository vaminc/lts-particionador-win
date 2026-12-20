using System.ComponentModel;
using System.Runtime.InteropServices;
using LtsParticionadorWin.Core;
using Microsoft.Win32.SafeHandles;

namespace LtsParticionadorWin.Native;

/// <summary>
/// Envolve um handle de dispositivo/volume/arquivo aberto com CreateFileW e oferece leitura/escrita
/// em offsets absolutos e chamadas DeviceIoControl com mensagens de erro amigáveis.
/// </summary>
internal sealed class DeviceHandle : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly string _path;

    private DeviceHandle(SafeFileHandle handle, string path)
    {
        _handle = handle;
        _path = path;
    }

    public string Path => _path;

    public static bool TryOpen(string path, bool write, out DeviceHandle? handle, out int error)
    {
        uint access = NativeMethods.GENERIC_READ | (write ? NativeMethods.GENERIC_WRITE : 0);
        var h = NativeMethods.CreateFileW(
            path,
            access,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);
        if (h.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            h.Dispose();
            handle = null;
            return false;
        }
        error = 0;
        handle = new DeviceHandle(h, path);
        return true;
    }

    public static DeviceHandle Open(string path, bool write)
    {
        if (TryOpen(path, write, out var handle, out int error))
            return handle!;

        string friendly = error switch
        {
            NativeMethods.ERROR_ACCESS_DENIED =>
                $"Acesso negado a {path}. Execute o programa como administrador.",
            NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND =>
                $"Dispositivo não encontrado: {path}.",
            _ => $"Não foi possível abrir {path}: {DescribeWin32(error)}",
        };
        throw new PartitionException(friendly);
    }

    public static string DescribeWin32(int error) => $"código {error} ({new Win32Exception(error).Message})";

    public byte[] ReadBytes(long offset, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return Array.Empty<byte>();
        if (!NativeMethods.SetFilePointerEx(_handle, offset, out _, 0))
            throw new PartitionException($"Falha ao posicionar leitura em {offset} ({_path}): {DescribeWin32(Marshal.GetLastWin32Error())}");

        var buffer = new byte[count];
        int total = 0;
        int chunkSize = Math.Min(count, 1024 * 1024);
        var chunk = total == 0 && chunkSize == count ? buffer : new byte[chunkSize];
        while (total < count)
        {
            int toRead = Math.Min(chunk.Length, count - total);
            if (!NativeMethods.ReadFile(_handle, chunk, toRead, out int read, IntPtr.Zero))
                throw new PartitionException($"Falha de leitura em {offset + total} ({_path}): {DescribeWin32(Marshal.GetLastWin32Error())}");
            if (read <= 0)
                throw new PartitionException($"Leitura curta em {offset + total} ({_path}).");
            if (!ReferenceEquals(chunk, buffer))
                Array.Copy(chunk, 0, buffer, total, read);
            total += read;
        }
        return buffer;
    }

    public void WriteBytes(long offset, byte[] data, bool flush = true)
    {
        if (!NativeMethods.SetFilePointerEx(_handle, offset, out _, 0))
            throw new PartitionException($"Falha ao posicionar gravação em {offset} ({_path}): {DescribeWin32(Marshal.GetLastWin32Error())}");

        int total = 0;
        while (total < data.Length)
        {
            int toWrite = Math.Min(data.Length - total, 1024 * 1024);
            byte[] chunk;
            if (total == 0 && toWrite == data.Length)
            {
                chunk = data;
            }
            else
            {
                chunk = new byte[toWrite];
                Array.Copy(data, total, chunk, 0, toWrite);
            }
            if (!NativeMethods.WriteFile(_handle, chunk, chunk.Length, out int written, IntPtr.Zero))
                throw new PartitionException($"Falha de gravação em {offset + total} ({_path}): {DescribeWin32(Marshal.GetLastWin32Error())}");
            if (written != chunk.Length)
                throw new PartitionException($"Gravação incompleta em {offset + total} ({_path}): {written} de {chunk.Length} bytes.");
            total += written;
        }

        if (flush && !NativeMethods.FlushFileBuffers(_handle))
            throw new PartitionException($"Falha ao sincronizar gravação ({_path}): {DescribeWin32(Marshal.GetLastWin32Error())}");
    }

    public void Flush()
    {
        if (!NativeMethods.FlushFileBuffers(_handle))
            throw new PartitionException($"Falha ao sincronizar ({_path}): {DescribeWin32(Marshal.GetLastWin32Error())}");
    }

    public bool TryIoctl(uint code, byte[]? input, byte[]? output, out int returned, out int error)
    {
        bool ok = NativeMethods.DeviceIoControl(
            _handle, code, input, input?.Length ?? 0, output, output?.Length ?? 0, out returned, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public bool TryIoctlNoOutput(uint code, byte[]? input, out int error)
    {
        bool ok = NativeMethods.DeviceIoControl(
            _handle, code, input, input?.Length ?? 0, null, 0, out _, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    /// <summary>Chama um IOCTL com buffer de saída de tamanho variável, crescendo em ERROR_MORE_DATA/INSUFFICIENT_BUFFER.</summary>
    public byte[]? TryIoctlVariable(uint code, byte[]? input, int initialSize, int maxSize = 8 * 1024 * 1024)
    {
        int size = Math.Max(initialSize, 8);
        while (true)
        {
            var output = new byte[size];
            if (TryIoctl(code, input, output, out int returned, out int error))
            {
                if (returned <= 0) return output;
                if (returned >= output.Length) return output;
                var trimmed = new byte[returned];
                Array.Copy(output, trimmed, returned);
                return trimmed;
            }
            if ((error == NativeMethods.ERROR_MORE_DATA || error == 122) && size < maxSize)
            {
                size = Math.Min(maxSize, size * 2);
                continue;
            }
            return null;
        }
    }

    public byte[] IoctlVariable(uint code, byte[]? input, int initialSize, string what)
    {
        var output = new byte[Math.Max(initialSize, 8)];
        int size = output.Length;
        while (true)
        {
            if (TryIoctl(code, input, output, out int returned, out int error))
            {
                if (returned > 0 && returned < output.Length)
                {
                    var trimmed = new byte[returned];
                    Array.Copy(output, trimmed, returned);
                    return trimmed;
                }
                return output;
            }
            if ((error == NativeMethods.ERROR_MORE_DATA || error == 122) && size < 8 * 1024 * 1024)
            {
                size *= 2;
                output = new byte[size];
                continue;
            }
            throw new PartitionException($"{what} falhou: {DescribeWin32(error)}");
        }
    }

    public void Ioctl(uint code, byte[]? input, string what)
    {
        if (!TryIoctlNoOutput(code, input, out int error))
            throw new PartitionException($"{what} falhou: {DescribeWin32(error)}");
    }

    public void UpdateProperties(string what = "Atualizar propriedades do disco")
    {
        Ioctl(NativeMethods.IOCTL_DISK_UPDATE_PROPERTIES, null, what);
    }

    public void Dispose() => _handle.Dispose();
}
