using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskAssistant.Core;

public static class NtfsJunction
{
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const uint FsctlDeleteReparsePoint = 0x000900AC;
    private const uint IoReparseTagMountPoint = 0xA0000003U;

    private const uint GenericWrite = 0x40000000;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    public static void Create(string junctionPath, string targetPath)
    {
        var fullJunction = NormalizeDirectoryPath(junctionPath);
        var fullTarget = NormalizeDirectoryPath(targetPath);
        if (!Directory.Exists(fullTarget))
            throw new DirectoryNotFoundException("目标目录不存在，无法创建目录联接：" + fullTarget);
        if (File.Exists(fullJunction))
            throw new IOException("联接位置已存在同名文件：" + fullJunction);

        var createdDir = false;
        if (Directory.Exists(fullJunction))
        {
            if ((File.GetAttributes(fullJunction) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("联接位置已存在重解析点：" + fullJunction);
            if (Directory.EnumerateFileSystemEntries(fullJunction).Any())
                throw new IOException("联接位置已存在非空目录：" + fullJunction);
        }
        else
        {
            Directory.CreateDirectory(fullJunction);
            createdDir = true;
        }

        try
        {
            var subBytes = Encoding.Unicode.GetBytes(@"\??\" + fullTarget);
            var printBytes = Encoding.Unicode.GetBytes(fullTarget);
            var reparseDataLength = checked((ushort)(8 + subBytes.Length + 2 + printBytes.Length + 2));
            var buffer = new byte[8 + reparseDataLength];

            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), reparseDataLength);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10, 2), (ushort)subBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12, 2), (ushort)(subBytes.Length + 2));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14, 2), (ushort)printBytes.Length);
            subBytes.CopyTo(buffer, 16);
            printBytes.CopyTo(buffer, 16 + subBytes.Length + 2);

            using var handle = OpenDirectoryHandle(fullJunction, GenericWrite);
            if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            if (createdDir && Directory.Exists(fullJunction))
            {
                try { Directory.Delete(fullJunction, false); } catch { }
            }
            throw;
        }
    }

    public static bool TryReadTarget(string junctionPath, out string target)
    {
        target = "";
        try
        {
            if (string.IsNullOrWhiteSpace(junctionPath)) return false;
            var full = NormalizeDirectoryPath(junctionPath);
            if (!Directory.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0)
                return false;

            using var handle = OpenDirectoryHandle(full, 0);
            var buffer = new byte[16384];
            if (!DeviceIoControl(handle, FsctlGetReparsePoint, null, 0, buffer, buffer.Length, out var returned, IntPtr.Zero))
                return false;
            if (returned < 16) return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4)) != IoReparseTagMountPoint)
                return false;

            var subOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(8, 2));
            var subLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(10, 2));
            if (subLength == 0 || 16 + subOffset + subLength > returned)
                return false;

            var decoded = Encoding.Unicode.GetString(buffer, 16 + subOffset, subLength);
            if (decoded.StartsWith(@"\??\", StringComparison.Ordinal))
                decoded = decoded[4..];
            if (decoded.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
                return false;

            target = NormalizeDirectoryPath(decoded);
            return target.Length > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            return false;
        }
    }

    public static void Remove(string junctionPath)
    {
        var fullJunction = NormalizeDirectoryPath(junctionPath);
        if (!TryReadTarget(fullJunction, out _))
            throw new InvalidOperationException("目标不是有效的 NTFS 目录联接，已拒绝删除。");

        var buffer = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
        using (var handle = OpenDirectoryHandle(fullJunction, GenericWrite))
        {
            if (!DeviceIoControl(handle, FsctlDeleteReparsePoint, buffer, buffer.Length, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        Directory.Delete(fullJunction, false);
    }

    internal static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + Path.DirectorySeparatorChar : trimmed;
    }

    private static SafeFileHandle OpenDirectoryHandle(string path, uint desiredAccess)
    {
        var handle = CreateFileW(
            path,
            desiredAccess,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(err);
        }
        return handle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);
}
