using System.Diagnostics;
using System.IO;
using System.Security;

namespace DiskAssistant.Core;

/// <summary>
/// 描述扫描节点在文件系统中的实际解析位置及定位方式。
/// </summary>
public sealed record ResolvedDiskLocation(
    string OriginalPath,
    string ActualFolderPath,
    string? SelectTargetPath,
    string? LinkTargetPath,
    bool IsDirectory,
    bool Exists,
    bool IsDriveRoot);

/// <summary>
/// 解析扫描条目对应的实际文件夹路径并构造安全的资源管理器启动参数。
/// </summary>
public static class DiskPathLocator
{
    /// <summary>
    /// 解析扫描条目（普通文件夹、目录联接/符号链接或文件）对应的实际文件夹与定位目标。
    /// </summary>
    public static ResolvedDiskLocation Resolve(string path, bool isDirectory, string? cachedLinkTarget = null)
    {
        if (isDirectory)
        {
            string? linkTarget = !string.IsNullOrWhiteSpace(cachedLinkTarget) ? cachedLinkTarget : null;
            if (linkTarget == null && Directory.Exists(path))
            {
                if (NtfsJunction.TryReadTarget(path, out var junctionTarget))
                {
                    linkTarget = junctionTarget;
                }
                else
                {
                    linkTarget = TryResolveLinkTarget(() => new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName);
                }
            }

            var actualFolder = NormalizePath(linkTarget ?? path, isDirectory: true);
            var exists = Directory.Exists(actualFolder);
            var isDriveRoot = IsRootDirectory(actualFolder);
            return new ResolvedDiskLocation(
                path,
                actualFolder,
                null,
                linkTarget != null ? actualFolder : null,
                true,
                exists,
                isDriveRoot);
        }

        string? fileLinkTarget = null;
        if (File.Exists(path))
        {
            fileLinkTarget = TryResolveLinkTarget(() => new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName);
        }

        var resolvedFile = NormalizePath(fileLinkTarget ?? path, isDirectory: false);
        var parentDir = Path.GetDirectoryName(resolvedFile) ?? resolvedFile;
        var fileOrParentExists = File.Exists(resolvedFile) || Directory.Exists(parentDir);
        return new ResolvedDiskLocation(
            path,
            parentDir,
            resolvedFile,
            fileLinkTarget != null ? resolvedFile : null,
            false,
            fileOrParentExists,
            false);
    }

    /// <summary>
    /// 构造在资源管理器中直接打开实际文件夹（或打开所在文件夹并选中文件）的启动配置。
    /// </summary>
    public static ProcessStartInfo? BuildOpenFolderStartInfo(ResolvedDiskLocation location)
    {
        if (!location.IsDirectory && !string.IsNullOrWhiteSpace(location.SelectTargetPath) && File.Exists(location.SelectTargetPath))
        {
            return new ProcessStartInfo("explorer.exe")
            {
                Arguments = $"/select,\"{location.SelectTargetPath}\"",
                UseShellExecute = false
            };
        }

        if (Directory.Exists(location.ActualFolderPath))
        {
            return new ProcessStartInfo("explorer.exe")
            {
                ArgumentList = { location.ActualFolderPath },
                UseShellExecute = false
            };
        }

        return null;
    }

    /// <summary>
    /// 构造在上一级目录中打开并选中指定条目的启动配置。
    /// </summary>
    public static ProcessStartInfo? BuildSelectInParentStartInfo(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!File.Exists(path) && !Directory.Exists(path)) return null;

        var normalized = NormalizePath(path, Directory.Exists(path));
        return new ProcessStartInfo("explorer.exe")
        {
            Arguments = $"/select,\"{normalized}\"",
            UseShellExecute = false
        };
    }

    /// <summary>
    /// 将长路径中间截断为适合右键菜单展示的紧凑格式，保留盘符前缀与末尾目录名。
    /// </summary>
    public static string FormatMenuPath(string path, int maxLength = 64)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= maxLength) return path;
        if (maxLength <= 1) return path[..Math.Max(0, maxLength)];

        var root = Path.GetPathRoot(path) ?? string.Empty;
        if (root.Length > 0 && !root.EndsWith('\\') && !root.EndsWith('/'))
            root += Path.DirectorySeparatorChar;

        var marker = root + "…";
        if (marker.Length + 2 >= maxLength)
            return "…" + path[^(maxLength - 1)..];

        var remainder = path[root.Length..];
        var segments = remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return path[..maxLength];

        var tail = string.Empty;
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var candidate = Path.DirectorySeparatorChar + segments[i] + tail;
            if (marker.Length + candidate.Length > maxLength) break;
            tail = candidate;
        }

        if (tail.Length > 0)
            return marker + tail;

        var last = segments[^1];
        var available = maxLength - marker.Length - 1;
        return marker + Path.DirectorySeparatorChar + last[^available..];
    }

    private static string? TryResolveLinkTarget(Func<string?> resolver)
    {
        try
        {
            var target = resolver();
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    private static string NormalizePath(string path, bool isDirectory)
    {
        try
        {
            return isDirectory ? NtfsJunction.NormalizeDirectoryPath(path) : Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return path;
        }
    }

    private static bool IsRootDirectory(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return trimmed.Length > 0 && Path.GetDirectoryName(trimmed) == null;
    }
}
