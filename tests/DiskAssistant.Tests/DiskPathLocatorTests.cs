using DiskAssistant.Core;

namespace DiskAssistant.Tests;

internal static class DiskPathLocatorTests
{
    public static void Run(Action<bool, string> check, string sandbox)
    {
        var normalDir = Directory.CreateDirectory(Path.Combine(sandbox, "dir_with underscore and space")).FullName;
        var dirLoc = DiskPathLocator.Resolve(normalDir, isDirectory: true);
        check(dirLoc.IsDirectory && dirLoc.Exists && !dirLoc.IsDriveRoot &&
            dirLoc.ActualFolderPath.Equals(normalDir, StringComparison.OrdinalIgnoreCase) &&
            dirLoc.LinkTargetPath == null,
            "普通目录解析保留真实路径且标记存在");

        var dirStart = DiskPathLocator.BuildOpenFolderStartInfo(dirLoc);
        check(dirStart != null && !dirStart.UseShellExecute &&
            dirStart.FileName == "explorer.exe" &&
            dirStart.ArgumentList.Count == 1 &&
            dirStart.ArgumentList[0].Equals(normalDir, StringComparison.OrdinalIgnoreCase),
            "普通目录打开资源管理器参数正确");

        var dirSelectParent = DiskPathLocator.BuildSelectInParentStartInfo(normalDir);
        check(dirSelectParent != null && !dirSelectParent.UseShellExecute &&
            dirSelectParent.Arguments == $"/select,\"{normalDir}\"",
            "目录在上一级文件夹中选中参数正确");

        var driveRoot = Path.GetPathRoot(normalDir)!;
        var rootLoc = DiskPathLocator.Resolve(driveRoot, isDirectory: true);
        check(rootLoc.IsDriveRoot && rootLoc.Exists, "盘符根目录正确识别为 IsDriveRoot");

        var specialFile = Path.Combine(normalDir, "video, clip 01.mp4");
        File.WriteAllText(specialFile, "demo-video");
        var fileLoc = DiskPathLocator.Resolve(specialFile, isDirectory: false);
        check(!fileLoc.IsDirectory && fileLoc.Exists &&
            fileLoc.ActualFolderPath.Equals(normalDir, StringComparison.OrdinalIgnoreCase) &&
            fileLoc.SelectTargetPath != null &&
            fileLoc.SelectTargetPath.Equals(specialFile, StringComparison.OrdinalIgnoreCase),
            "含空格与逗号的文件正确解析出所在文件夹与选中路径");

        var fileStart = DiskPathLocator.BuildOpenFolderStartInfo(fileLoc);
        check(fileStart != null && !fileStart.UseShellExecute &&
            fileStart.FileName == "explorer.exe" &&
            fileStart.Arguments == $"/select,\"{specialFile}\"",
            "文件定位使用 Arguments 且正确传递 /select 引号参数");

        var junctionPath = Path.Combine(Environment.CurrentDirectory, ".test-data", "link-root", "junction");
        var junctionTarget = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, ".test-data", "link-target"));
        var liveJunctionLoc = DiskPathLocator.Resolve(junctionPath, isDirectory: true);
        check(liveJunctionLoc.Exists && liveJunctionLoc.LinkTargetPath != null &&
            liveJunctionLoc.ActualFolderPath.Equals(junctionTarget, StringComparison.OrdinalIgnoreCase),
            "未传缓存目标时也能实时解析 NTFS 目录联接的实际文件夹");

        var cachedJunctionLoc = DiskPathLocator.Resolve(junctionPath, isDirectory: true, cachedLinkTarget: junctionTarget);
        check(cachedJunctionLoc.Exists && cachedJunctionLoc.LinkTargetPath != null &&
            cachedJunctionLoc.ActualFolderPath.Equals(junctionTarget, StringComparison.OrdinalIgnoreCase),
            "传入缓存 LinkTarget 时目录联接正确指向实际文件夹");

        var missingPath = Path.Combine(sandbox, "missing-folder", "ghost.bin");
        var missingFileLoc = DiskPathLocator.Resolve(missingPath, isDirectory: false);
        check(!missingFileLoc.Exists &&
            DiskPathLocator.BuildOpenFolderStartInfo(missingFileLoc) == null &&
            DiskPathLocator.BuildSelectInParentStartInfo(missingPath) == null,
            "不存在的路径返回 Exists=false 且不构造启动参数");

        var shortPath = @"E:\SteamLibrary\common";
        check(DiskPathLocator.FormatMenuPath(shortPath, 64) == shortPath, "短路径格式化保持原样");

        var longPath = @"E:\VeryLongArchiveFolder\NestedWorkspace\SubModule\SteamLibrary\common\MyFavoriteGame";
        var formatted = DiskPathLocator.FormatMenuPath(longPath, 48);
        check(formatted.Length <= 48 && formatted.StartsWith(@"E:\…\", StringComparison.Ordinal) &&
            formatted.EndsWith("MyFavoriteGame", StringComparison.Ordinal),
            "超长路径中间截断且保留盘符前缀与末尾目录名");
    }
}
