using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskAssistant.Core;

internal record DirectoryEntry(string Path, FileAttributes Attributes, long Bytes, long? AllocatedBytes, ulong FileIdHigh = 0, ulong FileIdLow = 0, DateTimeOffset? LastWriteUtc = null);

internal static class DirectoryEntries
{
    // Extended directory records provide sizes and file identities in one batch per directory.
    internal static IReadOnlyList<DirectoryEntry> Read(string path, CancellationToken token)
    {
        using var handle = CreateFile(path, 1, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) return ReadManaged(path, token);
        const int capacity = 64 * 1024;
        var buffer = Marshal.AllocHGlobal(capacity);
        var entries = new List<DirectoryEntry>();
        try
        {
            var infoClass = 20;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!GetFileInformationByHandleEx(handle, infoClass, buffer, capacity))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 18) return entries;
                    if (entries.Count == 0) return ReadManaged(path, token);
                    throw new IOException("目录批量读取失败", new Win32Exception(error));
                }
                infoClass = 19;
                var offset = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (offset < 0 || offset > capacity - 88) throw new IOException("目录记录超出缓冲区");
                    var record = IntPtr.Add(buffer, offset);
                    var nameLength = Marshal.ReadInt32(record, 60);
                    if (nameLength < 0 || nameLength % 2 != 0 || nameLength > capacity - offset - 88)
                        throw new IOException("目录名称长度无效");
                    var name = Marshal.PtrToStringUni(IntPtr.Add(record, 88), nameLength / 2)!;
                    if (name is not "." and not "..")
                    {
                        var attributes = (FileAttributes)Marshal.ReadInt32(record, 56);
                        var full = System.IO.Path.Combine(path, name);
                        long? allocation = Marshal.ReadInt64(record, 48);
                        if ((attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
                            allocation = CompressedSize(full);
                        var idLow = unchecked((ulong)Marshal.ReadInt64(record, 72));
                        var idHigh = unchecked((ulong)Marshal.ReadInt64(record, 80));
                        DateTimeOffset? lastWrite = null;
                        var rawWrite = Marshal.ReadInt64(record, 24);
                        if (rawWrite > 0)
                        {
                            try { lastWrite = DateTimeOffset.FromFileTime(rawWrite).ToUniversalTime(); }
                            catch (ArgumentOutOfRangeException) { }
                        }
                        entries.Add(new(full, attributes, Marshal.ReadInt64(record, 40), allocation, idHigh, idLow, lastWrite));
                    }
                    var next = Marshal.ReadInt32(record, 0);
                    if (next == 0) break;
                    if (next < 88 || next % 8 != 0) throw new IOException("目录记录偏移无效");
                    offset = checked(offset + next);
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static IReadOnlyList<DirectoryEntry> ReadManaged(string path, CancellationToken token)
    {
        var entries = new List<DirectoryEntry>();
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            var directory = (info.Attributes & FileAttributes.Directory) != 0;
            entries.Add(new(info.FullName, info.Attributes, directory ? 0 : ((FileInfo)info).Length, null, 0, 0, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }
        return entries;
    }

    private static long? CompressedSize(string path)
    {
        var low = GetCompressedFileSize(path, out var high);
        if (low == uint.MaxValue && Marshal.GetLastWin32Error() != 0) return null;
        return checked((long)(((ulong)high << 32) | low));
    }

    internal static string? VolumeIdentity(string root)
    {
        var name = new System.Text.StringBuilder(128);
        if (!GetVolumeNameForVolumeMountPoint(root, name, name.Capacity)) return null;
        if (!GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0)) return null;
        return name + serial.ToString("X8");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, IntPtr buffer, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSize(string path, out uint high);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, System.Text.StringBuilder name, int capacity);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, System.Text.StringBuilder? label, int labelSize, out uint serial, out uint componentLength, out uint flags, System.Text.StringBuilder? system, int systemSize);
}
