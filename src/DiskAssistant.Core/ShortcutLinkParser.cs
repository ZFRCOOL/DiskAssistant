using System.Runtime.InteropServices;
using System.Text;

namespace DiskAssistant.Core;

public static class ShortcutLinkParser
{
    public static string? TryResolveTargetPath(string shortcutFilePath)
    {
        if (string.IsNullOrWhiteSpace(shortcutFilePath) || !File.Exists(shortcutFilePath))
            return null;

        var ext = Path.GetExtension(shortcutFilePath);
        if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
            return ParseUrlShortcut(shortcutFilePath);

        if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            return ParseLnkShortcut(shortcutFilePath);

        return null;
    }

    private static string? ParseUrlShortcut(string path)
    {
        try
        {
            string? urlTarget = null;
            string? iconTarget = null;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                {
                    var val = line[4..].Trim();
                    if (val.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                        urlTarget = Uri.UnescapeDataString(val[8..]).Replace('/', '\\');
                    else if (Path.IsPathFullyQualified(val))
                        urlTarget = val;
                }
                else if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                {
                    var val = Environment.ExpandEnvironmentVariables(line[9..].Trim());
                    if (Path.IsPathFullyQualified(val))
                        iconTarget = val;
                }
            }
            return urlTarget ?? iconTarget;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ParseLnkShortcut(string path)
    {
        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length < 76) return null;
            int headerSize = BitConverter.ToInt32(data, 0);
            if (headerSize != 0x4C) return null;

            uint flags = BitConverter.ToUInt32(data, 20);
            bool hasTargetIdList = (flags & 0x01) != 0;
            bool hasLinkInfo = (flags & 0x02) != 0;
            bool hasName = (flags & 0x04) != 0;
            bool hasRelativePath = (flags & 0x08) != 0;
            bool hasWorkingDir = (flags & 0x10) != 0;
            bool hasArguments = (flags & 0x20) != 0;
            bool hasIconLocation = (flags & 0x40) != 0;
            bool isUnicode = (flags & 0x80) != 0;

            int offset = 76;
            string? pidlTarget = null;
            if (hasTargetIdList)
            {
                if (offset + 2 > data.Length) return null;
                ushort idListSize = BitConverter.ToUInt16(data, offset);
                offset += 2;
                if (idListSize > 0 && offset + idListSize <= data.Length)
                {
                    pidlTarget = TryGetPathFromIdList(data, offset, idListSize);
                }
                offset += idListSize;
            }

            if (!string.IsNullOrWhiteSpace(pidlTarget))
                return pidlTarget;

            string? localTarget = null;
            if (hasLinkInfo && offset + 28 <= data.Length)
            {
                int linkInfoStart = offset;
                int linkInfoSize = BitConverter.ToInt32(data, linkInfoStart);
                int linkInfoHeaderSize = BitConverter.ToInt32(data, linkInfoStart + 4);
                int linkInfoFlags = BitConverter.ToInt32(data, linkInfoStart + 8);

                if (linkInfoSize >= 28 && linkInfoStart + linkInfoSize <= data.Length && (linkInfoFlags & 0x01) != 0)
                {
                    int localBasePathOffset = BitConverter.ToInt32(data, linkInfoStart + 16);
                    int commonPathSuffixOffset = BitConverter.ToInt32(data, linkInfoStart + 24);

                    if (linkInfoHeaderSize >= 0x24 && linkInfoStart + 36 <= data.Length)
                    {
                        int localBaseUnicodeOffset = BitConverter.ToInt32(data, linkInfoStart + 28);
                        int suffixUnicodeOffset = BitConverter.ToInt32(data, linkInfoStart + 32);
                        var baseStr = localBaseUnicodeOffset > 0 ? ReadNullTerminatedUnicode(data, linkInfoStart + localBaseUnicodeOffset, linkInfoStart + linkInfoSize) : null;
                        var suffixStr = suffixUnicodeOffset > 0 ? ReadNullTerminatedUnicode(data, linkInfoStart + suffixUnicodeOffset, linkInfoStart + linkInfoSize) : null;
                        if (!string.IsNullOrEmpty(baseStr))
                            localTarget = string.IsNullOrEmpty(suffixStr) ? baseStr : baseStr + suffixStr;
                    }

                    if (string.IsNullOrEmpty(localTarget) && localBasePathOffset > 0)
                    {
                        var baseAnsi = ReadNullTerminatedAnsi(data, linkInfoStart + localBasePathOffset, linkInfoStart + linkInfoSize);
                        var suffixAnsi = commonPathSuffixOffset > 0 ? ReadNullTerminatedAnsi(data, linkInfoStart + commonPathSuffixOffset, linkInfoStart + linkInfoSize) : null;
                        if (!string.IsNullOrEmpty(baseAnsi))
                            localTarget = string.IsNullOrEmpty(suffixAnsi) ? baseAnsi : baseAnsi + suffixAnsi;
                    }
                }

                if (linkInfoSize > 0) offset += linkInfoSize;
            }

            if (!string.IsNullOrWhiteSpace(localTarget))
                return Environment.ExpandEnvironmentVariables(localTarget);

            // Fallback to StringData (WorkingDir / IconLocation)
            string? ReadCountedString()
            {
                if (offset + 2 > data.Length) return null;
                ushort charCount = BitConverter.ToUInt16(data, offset);
                offset += 2;
                int byteLen = charCount * (isUnicode ? 2 : 1);
                if (offset + byteLen > data.Length) return null;
                var str = isUnicode
                    ? Encoding.Unicode.GetString(data, offset, byteLen)
                    : DecodeAcp(data, offset, byteLen);
                offset += byteLen;
                return str;
            }

            if (hasName) _ = ReadCountedString();
            string? relPath = hasRelativePath ? ReadCountedString() : null;
            string? workingDir = hasWorkingDir ? ReadCountedString() : null;
            if (hasArguments) _ = ReadCountedString();
            string? iconLocation = hasIconLocation ? ReadCountedString() : null;

            if (!string.IsNullOrWhiteSpace(workingDir) && !string.IsNullOrWhiteSpace(relPath))
            {
                try
                {
                    var combined = Path.GetFullPath(Path.Combine(Environment.ExpandEnvironmentVariables(workingDir), relPath));
                    return combined;
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(iconLocation))
            {
                var expanded = Environment.ExpandEnvironmentVariables(iconLocation);
                if (Path.IsPathFullyQualified(expanded)) return expanded;
            }

            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                var expanded = Environment.ExpandEnvironmentVariables(workingDir);
                if (Path.IsPathFullyQualified(expanded)) return expanded;
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ReadNullTerminatedAnsi(byte[] data, int start, int limit)
    {
        if (start < 0 || start >= limit || start >= data.Length) return null;
        int end = start;
        int max = Math.Min(limit, data.Length);
        while (end < max && data[end] != 0) end++;
        return end > start ? DecodeAcp(data, start, end - start) : "";
    }

    private static string DecodeAcp(byte[] data, int offset, int length)
    {
        if (length <= 0) return "";
        var slice = offset == 0 && length == data.Length ? data : data.AsSpan(offset, length).ToArray();
        int charCount = MultiByteToWideChar(0, 0, slice, slice.Length, null, 0);
        if (charCount <= 0) return Encoding.UTF8.GetString(slice);
        var chars = new char[charCount];
        int written = MultiByteToWideChar(0, 0, slice, slice.Length, chars, chars.Length);
        return written > 0 ? new string(chars, 0, written) : Encoding.UTF8.GetString(slice);
    }

    private static string? TryGetPathFromIdList(byte[] data, int offset, int length)
    {
        var ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.Copy(data, offset, ptr, length);
            var sb = new StringBuilder(1024);
            return SHGetPathFromIDListW(ptr, sb) && sb.Length > 0 ? sb.ToString() : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder pszPath);

    [DllImport("kernel32.dll")]
    private static extern int MultiByteToWideChar(uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte, [Out] char[]? lpWideCharStr, int cchWideChar);

    private static string? ReadNullTerminatedUnicode(byte[] data, int start, int limit)
    {
        if (start < 0 || start >= limit || start + 1 >= data.Length) return null;
        int end = start;
        int max = Math.Min(limit, data.Length) - 1;
        while (end < max && (data[end] != 0 || data[end + 1] != 0)) end += 2;
        return end > start ? Encoding.Unicode.GetString(data, start, end - start) : "";
    }
}
