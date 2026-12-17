namespace DiskAssistant.Core;

public record SafetyCheckResult(bool Allowed, string Reason);

public static class SafetyGuard
{
    private static readonly string[] ProtectedSystemSegments =
        ["System Volume Information", "$RECYCLE.BIN", "Recovery", "WindowsApps", "$WINDOWS.~BT", "$Windows.~WS"];

    private static readonly string[] ProtectedSystemFileNames =
        ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "ntuser.dat", "bootmgr"];

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.GetFullPath(path);
            if (!File.Exists(full) && !Directory.Exists(full)) return false;
            return (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    private static readonly HashSet<string> SharedVendorDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Common Files", "WindowsPowerShell", "Windows NT", "Internet Explorer",
        "Google", "NVIDIA", "NVIDIA Corporation", "Intel", "AMD", "Tencent", "kingsoft", "Adobe",
        "Programs", "Packages", "Temp", "Local", "Roaming", "LocalLow", "MicrosoftEdge"
    };

    public static SafetyCheckResult CanRecycle(string? path)
    {
        var baseCheck = CheckProtectedPath(path, allowFiles: true, actionLabel: "移入回收站");
        return baseCheck.Allowed ? new(true, "允许安全移入回收站（可从回收站还原）") : baseCheck;
    }

    public static SafetyCheckResult CanCleanUninstallDirectory(
        string? candidatePath,
        string? appInstallLocation,
        IReadOnlyList<InstalledApp>? remainingApps = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath) || candidatePath.StartsWith(@"\\"))
            return new(false, "残留路径无效，已拒绝。");
        if (candidatePath.Split('\\', '/').Contains(".."))
            return new(false, "路径包含上级跳转，已拒绝。");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        if (!Directory.Exists(full)) return new(false, "目录不存在。");
        if (IsReparsePoint(full)) return new(false, "目录为联接或符号链接，为防误伤目标盘已跳过。");

        var leaf = Path.GetFileName(full);
        if (SharedVendorDirectoryNames.Contains(leaf))
            return new(false, "属于多软件共用的公共或厂商根目录，禁止整体清理。");

        if (remainingApps != null)
        {
            foreach (var other in remainingApps)
            {
                if (string.IsNullOrWhiteSpace(other.Location)) continue;
                try
                {
                    var otherLoc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(other.Location));
                    if (AtOrUnder(full, otherLoc) || AtOrUnder(otherLoc, full))
                        return new(false, $"与仍在使用的软件「{other.Name}」安装目录关联，已保留。");
                }
                catch (ArgumentException) { }
            }
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var underPf = AtOrUnder(full, pf) || AtOrUnder(full, pf86);
        if (underPf)
        {
            if (string.IsNullOrWhiteSpace(appInstallLocation))
                return new(false, "位于 Program Files 目录内且无法确认专属安装位置，已保护。");
            var installFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appInstallLocation));
            var rootPf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var rootPf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (installFull.Equals(rootPf, StringComparison.OrdinalIgnoreCase) ||
                installFull.Equals(rootPf86, StringComparison.OrdinalIgnoreCase))
                return new(false, "禁止清理整个 Program Files 根目录。");
            if (!AtOrUnder(full, installFull))
                return new(false, "未匹配该软件原始安装目录，已保护。");
            // Check base non-PF invariants (root, system segments, reparse parent, DataDirectory)
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (AtOrUnder(full, windows) || AtOrUnder(full, OperationLog.DataDirectory))
                return new(false, "系统与工具数据目录受保护。");
            return new(true, "已验证为该软件专属残留安装目录，可安全移入回收站。");
        }

        return CanRecycle(full);
    }

    public static SafetyCheckResult CanMigrateSource(string? sourcePath)
    {
        var baseCheck = CheckProtectedPath(sourcePath, allowFiles: false, actionLabel: "外迁");
        if (!baseCheck.Allowed) return baseCheck;

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath!));
        var root = Path.GetPathRoot(full)!;
        var drive = new DriveInfo(root);
        if (!drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            return new(false, "仅支持在 NTFS 分区上创建目录联接。");

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var appDataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData");
        if (AtOrUnder(full, Path.Combine(localAppData, "Programs")))
            return new(false, "程序本体安装目录（AppData\\Local\\Programs）跨盘联接会破坏软件自动更新，禁止搬家。");

        if (AtOrUnder(full, Path.Combine(localAppData, "Temp")))
            return new(false, "系统用户临时目录（AppData\\Local\\Temp）请使用「一键清垃圾」，不允许整目录搬家。");

        if (AtOrUnder(full, Path.Combine(roamingAppData, "Microsoft")) ||
            AtOrUnder(full, Path.Combine(localAppData, "Microsoft")) ||
            AtOrUnder(full, Path.Combine(appDataRoot, "LocalLow", "Microsoft")))
            return new(false, "Windows 核心账号凭据与系统组件容器（Microsoft 目录）受保护，禁止整目录搬家。");

        var appBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if (AtOrUnder(appBase, full) || AtOrUnder(full, appBase))
            return new(false, "不能外迁正在运行的 DiskAssistant 程序所在目录。");

        return new(true, "允许安全外迁并建立 NTFS 目录联接");
    }

    public static SafetyCheckResult CanMigrate(string? sourcePath, string? destinationParent, bool allowSameVolumeForTest = false)
    {
        var sourceCheck = CanMigrateSource(sourcePath);
        if (!sourceCheck.Allowed) return sourceCheck;

        if (string.IsNullOrWhiteSpace(destinationParent))
            return new(false, "目标存放目录不能为空。");
        if (!Path.IsPathFullyQualified(destinationParent) || destinationParent.StartsWith(@"\\"))
            return new(false, "目标存放目录必须是有效的本地绝对路径。");
        if (destinationParent.Split('\\', '/').Contains(".."))
            return new(false, "目标存放目录包含上级跳转，已拒绝。");

        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath!));
        var fullDestParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationParent));
        var destRoot = Path.GetPathRoot(fullDestParent);
        var sourceRoot = Path.GetPathRoot(fullSource);
        if (string.IsNullOrWhiteSpace(destRoot) || string.IsNullOrWhiteSpace(sourceRoot))
            return new(false, "无法识别源路径或目标路径所属磁盘。");

        var destDrive = new DriveInfo(destRoot);
        if (!destDrive.IsReady || destDrive.DriveType != DriveType.Fixed)
            return new(false, "目标盘必须是已就绪的本地固定磁盘。");

        if (!allowSameVolumeForTest && sourceRoot.Equals(destRoot, StringComparison.OrdinalIgnoreCase))
            return new(false, "目标盘必须与源目录所在磁盘不同，否则无法释放原盘空间。");

        if (AtOrUnder(fullDestParent, fullSource))
            return new(false, "目标目录不能位于源目录内部。");

        if (Directory.Exists(fullDestParent) && IsReparsePoint(fullDestParent))
            return new(false, "目标存放目录本身是重解析点，已拒绝。");

        return new(true, "允许安全外迁并建立 NTFS 目录联接");
    }

    private static SafetyCheckResult CheckProtectedPath(string? path, bool allowFiles, string actionLabel)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return new(false, "路径为空，无法操作。");
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\"))
                return new(false, "仅支持本地绝对路径，不支持网络路径或相对路径。");
            if (path.Split('\\', '/').Contains(".."))
                return new(false, "路径包含上级跳转，已拒绝。");

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var isFile = File.Exists(full);
            var isDir = Directory.Exists(full);
            if (!isFile && !isDir)
                return new(false, "目标不存在或不可访问。");
            if (!allowFiles && !isDir)
                return new(false, $"仅支持对文件夹执行{actionLabel}操作。");

            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root) || full.Length <= 3 || full.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
                return new(false, $"禁止{actionLabel}磁盘根目录。");

            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed)
                return new(false, $"仅支持对本地固定磁盘安全{actionLabel}。");

            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return new(false, $"该路径为目录联接或符号链接，为防止误伤目标盘数据，不支持直接{actionLabel}。");

            for (var parent = Path.GetDirectoryName(full); !string.IsNullOrEmpty(parent) && parent.Length > 3; parent = Path.GetDirectoryName(parent))
            {
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    return new(false, $"该路径位于目录联接或符号链接内部，不支持直接{actionLabel}。");
            }

            if (isFile && (File.GetAttributes(full) & FileAttributes.System) != 0)
                return new(false, $"受保护的系统文件不能{actionLabel}。");

            var fileName = Path.GetFileName(full);
            if (isFile && ProtectedSystemFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                return new(false, $"关键系统文件（{fileName}）不允许{actionLabel}。");

            var parts = full.Split('\\', '/');
            if (parts.Any(p => ProtectedSystemSegments.Contains(p, StringComparer.OrdinalIgnoreCase)))
                return new(false, $"受保护的系统目录或其内部内容不能{actionLabel}。");

            bool Same(string? candidate) => !string.IsNullOrWhiteSpace(candidate) &&
                full.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), StringComparison.OrdinalIgnoreCase);

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (AtOrUnder(full, windows) || AtOrUnder(full, programFiles) || AtOrUnder(full, programFilesX86))
                return new(false, "Windows 系统与程序安装目录受保护，请通过系统设置或官方卸载入口处理。");

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (AtOrUnder(full, Path.Combine(localAppData, "Packages")))
                return new(false, $"微软商店（UWP/MSIX）受保护应用容器目录不能直接{actionLabel}。");

            if (AtOrUnder(full, OperationLog.DataDirectory))
                return new(false, $"不能{actionLabel}本工具正在使用的运行数据目录，可在「还原与工具」中的扫描缓存管理处理。");

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var usersRoot = Path.GetDirectoryName(userProfile);
            var appDataRoot = Path.Combine(userProfile, "AppData");
            var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localLowAppData = Path.Combine(appDataRoot, "LocalLow");
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            if (Same(programData) || Same(usersRoot) || Same(userProfile) || Same(appDataRoot) ||
                Same(localAppData) || Same(roamingAppData) || Same(localLowAppData) || Same(desktop) || Same(documents))
                return new(false, "核心系统或用户根容器目录受保护，请进入内部选择具体的子文件夹。");

            return new(true, "允许操作");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return new(false, "无法验证路径权限：" + e.Message);
        }
    }

    private static bool AtOrUnder(string path, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        return path.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
