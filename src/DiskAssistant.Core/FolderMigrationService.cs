using System.ComponentModel;
using System.Diagnostics;

namespace DiskAssistant.Core;

public enum FolderGuardStatus
{
    OnSystemDrive,
    AlreadyMigrated,
    NotDetected
}

public record FolderGuardRule(
    string Id,
    string Category,
    string DisplayName,
    string SourcePath,
    string TargetSubFolder,
    IReadOnlyList<string> RelatedProcesses,
    string Note,
    bool PreferOfficialMigration = false);

public record MigrationProgress(string Stage, int CopiedFiles, int TotalFiles, long CopiedBytes, long TotalBytes);

public record MigrationOutcome(MigrationRecord Record, string Summary);

public sealed class FolderGuardItem : INotifyPropertyChanged
{
    private long? bytes;
    private long? growthBytes;
    private bool recentlyActive;

    public FolderGuardItem(
        FolderGuardRule rule,
        FolderGuardStatus status,
        string targetPath,
        bool isAutoDiscovered = false)
    {
        Rule = rule;
        Status = status;
        TargetPath = targetPath;
        IsAutoDiscovered = isAutoDiscovered;
        CanMigrate = status == FolderGuardStatus.OnSystemDrive;
    }

    public FolderGuardRule Rule { get; }
    public FolderGuardStatus Status { get; }
    public string TargetPath { get; }
    public bool IsAutoDiscovered { get; }
    public bool CanMigrate { get; }
    public string Category => Rule.Category;
    public string DisplayName => Rule.DisplayName;
    public string SourcePath => Rule.SourcePath;
    public string Note => Rule.Note;
    public long? Bytes => bytes;
    public long? GrowthBytes => growthBytes;
    public bool RecentlyActive => recentlyActive;

    public string StatusText => Status switch
    {
        FolderGuardStatus.AlreadyMigrated => "已无感搬走",
        FolderGuardStatus.OnSystemDrive => bytes.HasValue ? Format.Bytes(bytes.Value) : "计算中…",
        _ => "未检测到"
    };

    public string GrowthBadgeText
    {
        get
        {
            if (Status == FolderGuardStatus.AlreadyMigrated) return "已改存目标盘";
            if (growthBytes is >= 50L * 1024 * 1024) return "近期新增 +" + Format.Bytes(growthBytes.Value);
            if (recentlyActive) return "近期有写入";
            return IsAutoDiscovered ? "自动发现" : "";
        }
    }

    public string SizeAndGrowthText => Status switch
    {
        FolderGuardStatus.AlreadyMigrated => "已无感搬走（不占 C 盘）",
        FolderGuardStatus.OnSystemDrive when bytes.HasValue && !string.IsNullOrEmpty(GrowthBadgeText) =>
            $"{Format.Bytes(bytes.Value)}  ·  {GrowthBadgeText}",
        FolderGuardStatus.OnSystemDrive when bytes.HasValue => Format.Bytes(bytes.Value),
        FolderGuardStatus.OnSystemDrive => "统计中…",
        _ => "未检测到"
    };

    public string TargetDisplayText => Status == FolderGuardStatus.AlreadyMigrated ? "位置 → " + TargetPath : "搬至 → " + TargetPath;

    public void SetBytes(long value) => SetStats(value, growthBytes, recentlyActive);

    public void SetStats(long value, long? growth, bool recent)
    {
        bytes = value;
        growthBytes = growth;
        recentlyActive = recent;
        PropertyChanged?.Invoke(this, new(nameof(Bytes)));
        PropertyChanged?.Invoke(this, new(nameof(GrowthBytes)));
        PropertyChanged?.Invoke(this, new(nameof(RecentlyActive)));
        PropertyChanged?.Invoke(this, new(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new(nameof(GrowthBadgeText)));
        PropertyChanged?.Invoke(this, new(nameof(SizeAndGrowthText)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class FolderMigrationService
{
    private record TreeStats(int Files, long Bytes, bool HasNestedReparsePoint);

    public static IReadOnlyList<FolderGuardRule> KnownRules()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        return
        [
            new("openscreen", "录屏与视频", "Openscreen 录屏与工程", Path.Combine(roaming, "openscreen"), @"links\openscreen", ["Openscreen"], "包含高清录屏 MP4 原片、工程和本地语音模型；退出 Openscreen 后无感搬家，新录像将自动写到目标盘。"),
            new("recordly", "录屏与视频", "Recordly 录屏数据", Path.Combine(roaming, "Recordly"), @"links\Recordly", ["Recordly"], "退出 Recordly 后无感搬家，录制内容与缓存自动改存其他盘。"),
            new("aclos-highlight", "录屏与视频", "ACLOS 游戏高光录屏", Path.Combine(profile, "AppData", "ACLOS"), @"links\ACLOS", ["aclos", "ACLOS"], "存放游戏自动录制的高光回放 MP4；无感搬家后不再持续吞噬 C 盘空间。"),
            new("obs-studio", "录屏与视频", "OBS Studio 配置与插件数据", Path.Combine(roaming, "obs-studio"), @"links\obs-studio", ["obs64", "obs32"], "退出 OBS 后无感搬家，场景配置与插件缓存全部原样保留。"),
            new("wegame", "国产软件数据", "WeGame 数据与多版本内置内核", Path.Combine(roaming, "Tencent", "WeGame"), @"links\WeGame", ["wegame", "tgp_daemon", "qbclient"], "退出 WeGame 后无感搬家；含多代内核，后续更新也会自动落到目标盘。"),
            new("qqlive", "国产软件数据", "腾讯视频 QQLive 组件与缓存", Path.Combine(roaming, "Tencent", "QQLive"), @"links\QQLive", ["QQLive", "QQLiveService", "QQLiveLCService"], "含小游戏与弹幕组件；需先退出右下角托盘与服务进程再外迁。"),
            new("wps-addons", "国产软件数据", "WPS Office 插件生态包 (addons)", Path.Combine(roaming, "kingsoft", "wps", "addons"), @"links\wps-addons", ["wps", "et", "wpp", "wpspdf", "wpscloudsvr", "wpscenter"], "WPS 文档保存路径改盘后，插件包仍默认落 C 盘此处；退出 WPS 后可安全外迁。"),
            new("wps-download", "国产软件数据", "WPS 更新与组件下载缓存 (download)", Path.Combine(roaming, "kingsoft", "wps", "download"), @"links\wps-download", ["wps", "et", "wpp", "wpspdf", "wpscloudsvr", "wpscenter"], "退出 WPS 后外迁，后续组件下载与更新包不再占用 C 盘。"),
            new("jianying-userdata", "创意与媒体", "剪映 User Data（含素材缓存与组件）", Path.Combine(local, "JianyingPro", "User Data"), @"links\JianyingPro-UserData", ["JianyingPro", "VEHelper"], "关闭剪映后整目录外迁，工程草稿与缓存一并改道到目标盘。"),
            new("wechat-files", "社交通讯", "微信聊天记录与文件 (WeChat Files)", Path.Combine(documents, "WeChat Files"), @"links\WeChatFiles", ["WeChat", "Weixin", "WeChatAppEx"], "推荐优先在微信「设置 → 文件管理」中更改目录；如需联接外迁，请先完全退出微信。", PreferOfficialMigration: true),
            new("whisper-cache", "AI 模型", "Whisper 语音模型缓存", Path.Combine(profile, ".cache", "whisper"), @"links\whisper-cache", [], "Windows 下原生 Whisper 常不读 XDG_CACHE_HOME，适合通过目录联接改道。"),
            new("codex-home", "AI 编程工具", "Codex 本地配置与沙盒数据 (.codex)", Path.Combine(profile, ".codex"), @"links\codex", ["codex", "codex-windows-sandbox-service"], "关闭 Codex 客户端及后台沙盒服务后外迁。"),
            new("openai-local", "AI 客户端", "OpenAI / ChatGPT 本地应用数据", Path.Combine(local, "OpenAI"), @"links\OpenAI", ["ChatGPT", "Codex"], "退出对应桌面端后外迁，保留完整登录态与本地缓存。"),
            new("lingma", "AI 编程工具", "通义灵码 (.lingma)", Path.Combine(profile, ".lingma"), @"links\lingma", ["Lingma"], "关闭编辑器与灵码进程后外迁，索引与扩展包改存目标盘。"),
            new("marscode", "AI 编程工具", "MarsCode (.marscode)", Path.Combine(profile, ".marscode"), @"links\marscode", [], "关闭 IDE 后外迁本地运行时与索引。"),
            new("trae-cn", "AI 编程工具", "Trae CN 用户数据", Path.Combine(roaming, "Trae CN"), @"links\Trae-CN", ["Trae CN", "Trae"], "完全退出 Trae CN 后外迁配置与扩展数据。"),
            new("cursor-dot", "AI 编程工具", "Cursor 用户扩展与配置 (.cursor)", Path.Combine(profile, ".cursor"), @"links\cursor", ["Cursor"], "完全退出 Cursor 后外迁扩展与索引数据。"),
            new("jetbrains-local", "开发 IDE", "JetBrains IDE 本地索引与缓存", Path.Combine(local, "JetBrains"), @"links\JetBrains-Local", ["pycharm64", "idea64", "rider64", "webstorm64", "clion64"], "关闭所有 JetBrains IDE 后外迁，索引与插件不再占满 C 盘。")
        ];
    }

    public IReadOnlyList<FolderGuardItem> DiscoverKnownTargets(string guardRoot, RecoveryStore? store = null)
    {
        var items = new List<FolderGuardItem>();
        var normalizedGuard = string.IsNullOrWhiteSpace(guardRoot) ? @"F:\DiskGuard" : Path.GetFullPath(guardRoot);
        foreach (var rule in KnownRules())
        {
            if (NtfsJunction.TryReadTarget(rule.SourcePath, out var existingTarget))
            {
                items.Add(new(rule, FolderGuardStatus.AlreadyMigrated, existingTarget));
                continue;
            }
            if (Directory.Exists(rule.SourcePath) && !SafetyGuard.IsReparsePoint(rule.SourcePath))
            {
                var plannedTarget = Path.Combine(normalizedGuard, rule.TargetSubFolder);
                items.Add(new(rule, FolderGuardStatus.OnSystemDrive, plannedTarget));
            }
        }
        return items;
    }

    public static long ComputeDirectorySize(string path, CancellationToken token) =>
        ComputeDirectoryStats(path, token).Bytes;

    public static (long Bytes, DateTimeOffset? LatestWriteUtc) ComputeDirectoryStats(string path, CancellationToken token)
    {
        if (!Directory.Exists(path) || SafetyGuard.IsReparsePoint(path)) return (0, null);
        long total = 0;
        DateTimeOffset? latest = null;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in DirectoryEntries.Read(current, token))
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry.Path);
                    }
                    else
                    {
                        total += entry.Bytes;
                        if (entry.LastWriteUtc is { } write && (latest == null || write > latest))
                            latest = write;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return (total, latest);
    }

    public MigrationOutcome Migrate(
        string sourcePath,
        string destinationParent,
        string displayName,
        IReadOnlyList<string> relatedProcesses,
        RecoveryStore store,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken token = default,
        bool allowSameVolumeForTest = false,
        string? targetFolderName = null)
    {
        // Phase 1: Validation, process check, pre-flight tree count & space check
        var check = SafetyGuard.CanMigrate(sourcePath, destinationParent, allowSameVolumeForTest);
        if (!check.Allowed) throw new InvalidOperationException(check.Reason);

        var running = relatedProcesses.Where(CacheService.IsRunning).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (running.Length > 0)
            throw new InvalidOperationException($"检测到相关程序正在运行（{string.Join("、", running)}），请先彻底退出后再外迁。本工具不会强制结束进程。");

        var fullSource = NtfsJunction.NormalizeDirectoryPath(sourcePath);
        var fullDestParent = NtfsJunction.NormalizeDirectoryPath(destinationParent);
        var folderName = string.IsNullOrWhiteSpace(targetFolderName) ? Path.GetFileName(fullSource) : targetFolderName.Trim();
        if (string.IsNullOrWhiteSpace(folderName) || folderName.IndexOfAny(['\\', '/', ':']) >= 0 || folderName is "." or "..")
            throw new InvalidOperationException("目标文件夹名称无效。");
        var targetPath = Path.Combine(fullDestParent, folderName);

        if (File.Exists(targetPath))
            throw new IOException("目标位置已存在同名文件：" + targetPath);
        if (Directory.Exists(targetPath) && Directory.EnumerateFileSystemEntries(targetPath).Any())
            throw new IOException("目标目录已存在且非空，为避免覆盖数据已停止迁移：" + targetPath);

        progress?.Report(new("正在统计文件与检查空间…", 0, 0, 0, 0));
        var stats = ScanStats(fullSource, token);
        if (stats.HasNestedReparsePoint)
            throw new InvalidOperationException("源目录内部包含目录联接或符号链接，为防止递归误复制已中止操作。");

        Directory.CreateDirectory(fullDestParent);
        var destDrive = new DriveInfo(Path.GetPathRoot(fullDestParent)!);
        var requiredBytes = allowSameVolumeForTest
            ? stats.Bytes + 1_048_576L
            : (long)(stats.Bytes * 1.1) + 256L * 1024 * 1024;
        if (destDrive.AvailableFreeSpace < requiredBytes)
            throw new IOException($"目标盘剩余空间不足（当前可用 {Format.Bytes(destDrive.AvailableFreeSpace)}，安全外迁建议至少保留 {Format.Bytes(requiredBytes)}）。");

        var id = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8];
        var stagingPath = targetPath + ".staging-" + id;
        var backupPath = fullSource + ".diskassistant-bak-" + id;

        var renamedToBackup = false;
        var movedToTarget = false;
        var junctionCreated = false;

        try
        {
            // Phase 2: Copy tree to staging on destination volume
            CopyTree(fullSource, stagingPath, stats, "正在复制文件到目标盘…", progress, token);

            // Phase 3: Verify staging completeness
            progress?.Report(new("正在校验副本完整性…", stats.Files, stats.Files, stats.Bytes, stats.Bytes));
            var stagedStats = ScanStats(stagingPath, token);
            if (stagedStats.Files != stats.Files || stagedStats.Bytes != stats.Bytes)
                throw new IOException($"副本校验未通过（预期 {stats.Files} 个文件/{stats.Bytes} B，实际 {stagedStats.Files} 个/{stagedStats.Bytes} B），源目录保持不变。");

            // Phase 4: Atomic same-volume rename (also probes for locked files)
            progress?.Report(new("正在切换原目录并检测文件占用…", stats.Files, stats.Files, stats.Bytes, stats.Bytes));
            try
            {
                Directory.Move(fullSource, backupPath);
                renamedToBackup = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException("源目录中仍有文件被其他程序占用，请先关闭相关软件后再试。源目录未被改动。(" + e.Message + ")", e);
            }

            // Phase 5: Commit target + create NTFS junction + record recovery manifest
            progress?.Report(new("正在建立 NTFS 目录联接…", stats.Files, stats.Files, stats.Bytes, stats.Bytes));
            if (Directory.Exists(targetPath)) Directory.Delete(targetPath, false);
            Directory.Move(stagingPath, targetPath);
            movedToTarget = true;

            NtfsJunction.Create(fullSource, targetPath);
            junctionCreated = true;

            if (!NtfsJunction.TryReadTarget(fullSource, out var verified) ||
                !verified.Equals(targetPath, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(fullSource))
                throw new IOException("目录联接创建后校验失败，正在自动还原。");

            var record = new MigrationRecord(id, DateTimeOffset.UtcNow, displayName, fullSource, targetPath, stats.Bytes, stats.Files);
            store.SaveMigration(record);
            OperationLog.TryWrite("folder-migrate", record);

            // Phase 6: Delete source backup
            progress?.Report(new("正在清理原盘临时备份…", stats.Files, stats.Files, stats.Bytes, stats.Bytes));
            ForceDeleteDirectory(backupPath);

            return new(record, $"已安全外迁 {stats.Files:N0} 个文件（{Format.Bytes(stats.Bytes)}）至 {targetPath}，原路径已建立目录联接。");
        }
        catch
        {
            if (junctionCreated)
            {
                try { NtfsJunction.Remove(fullSource); } catch { }
            }
            if (renamedToBackup && !Directory.Exists(fullSource) && Directory.Exists(backupPath))
            {
                try { Directory.Move(backupPath, fullSource); } catch { }
            }
            if (movedToTarget && Directory.Exists(targetPath))
            {
                try { ForceDeleteDirectory(targetPath); } catch { }
            }
            if (Directory.Exists(stagingPath))
            {
                try { ForceDeleteDirectory(stagingPath); } catch { }
            }
            throw;
        }
    }

    public string Restore(
        MigrationRecord record,
        RecoveryStore store,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken token = default,
        bool allowSameVolumeForTest = false)
    {
        var fullSource = NtfsJunction.NormalizeDirectoryPath(record.SourcePath);
        var fullTarget = NtfsJunction.NormalizeDirectoryPath(record.TargetPath);

        if (!NtfsJunction.TryReadTarget(fullSource, out var currentTarget) ||
            !currentTarget.Equals(fullTarget, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("原路径已不是指向该目标的目录联接，为防止误操作已停止迁回。");

        if (!Directory.Exists(fullTarget))
            throw new DirectoryNotFoundException("目标目录已不存在，无法迁回：" + fullTarget);

        progress?.Report(new("正在统计外置目录数据…", 0, 0, 0, 0));
        var stats = ScanStats(fullTarget, token);
        if (stats.HasNestedReparsePoint)
            throw new InvalidOperationException("目标目录内部包含重解析点，暂不支持自动迁回。");

        var sourceDrive = new DriveInfo(Path.GetPathRoot(fullSource)!);
        var requiredBytes = allowSameVolumeForTest
            ? stats.Bytes + 1_048_576L
            : (long)(stats.Bytes * 1.1) + 128L * 1024 * 1024;
        if (sourceDrive.AvailableFreeSpace < requiredBytes)
            throw new IOException($"原磁盘剩余空间不足（当前可用 {Format.Bytes(sourceDrive.AvailableFreeSpace)}，迁回需要约 {Format.Bytes(requiredBytes)}）。");

        var restoreStaging = fullSource + ".restore-" + record.Id;
        var junctionRemoved = false;

        try
        {
            CopyTree(fullTarget, restoreStaging, stats, "正在将数据迁回原磁盘…", progress, token);

            progress?.Report(new("正在校验迁回数据完整性…", stats.Files, stats.Files, stats.Bytes, stats.Bytes));
            var stagedStats = ScanStats(restoreStaging, token);
            if (stagedStats.Files != stats.Files || stagedStats.Bytes != stats.Bytes)
                throw new IOException("迁回副本校验未通过，原目录联接保持不变。");

            progress?.Report(new("正在解除目录联接并还原目录…", stats.Files, stats.Files, stats.Bytes, stats.Bytes));
            NtfsJunction.Remove(fullSource);
            junctionRemoved = true;

            Directory.Move(restoreStaging, fullSource);
            store.RemoveMigration(record.Id);
            OperationLog.TryWrite("folder-restore", record);
        }
        catch
        {
            if (junctionRemoved && !Directory.Exists(fullSource) && Directory.Exists(fullTarget))
            {
                try { NtfsJunction.Create(fullSource, fullTarget); } catch { }
            }
            if (Directory.Exists(restoreStaging))
            {
                try { ForceDeleteDirectory(restoreStaging); } catch { }
            }
            throw;
        }

        try
        {
            ForceDeleteDirectory(fullTarget);
            return $"已成功迁回 {stats.Files:N0} 个文件（{Format.Bytes(stats.Bytes)}）至 {fullSource}，并已清理目标盘副本。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"已成功将数据迁回 {fullSource} 并恢复正常目录；目标盘旧副本（{fullTarget}）有文件被占用未完全删净（{e.Message}），可手动删除。";
        }
    }

    private static TreeStats ScanStats(string root, CancellationToken token)
    {
        int files = 0;
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in DirectoryEntries.Read(current, token))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return new(files, bytes, true);
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry.Path);
                else
                {
                    files++;
                    bytes += entry.Bytes;
                }
            }
        }
        return new(files, bytes, false);
    }

    private static void CopyTree(string sourceRoot, string destRoot, TreeStats total, string stageLabel, IProgress<MigrationProgress>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(destRoot);
        var clock = Stopwatch.StartNew();
        int copiedFiles = 0;
        long copiedBytes = 0;

        var pending = new Stack<(string Src, string Dst)>();
        pending.Push((sourceRoot, destRoot));
        while (pending.TryPop(out var pair))
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(pair.Dst);
            foreach (var entry in DirectoryEntries.Read(pair.Src, token))
            {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("复制过程中发现意外的链接节点：" + entry.Path);

                var name = Path.GetFileName(entry.Path);
                var targetChild = Path.Combine(pair.Dst, name);
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(targetChild);
                    pending.Push((entry.Path, targetChild));
                }
                else
                {
                    File.Copy(entry.Path, targetChild, overwrite: true);
                    var modified = File.GetLastWriteTimeUtc(entry.Path);
                    if ((File.GetAttributes(targetChild) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(targetChild, FileAttributes.Normal);
                    File.SetLastWriteTimeUtc(targetChild, modified);
                    copiedFiles++;
                    copiedBytes += entry.Bytes;
                    if (clock.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new(stageLabel, copiedFiles, total.Files, copiedBytes, total.Bytes));
                        clock.Restart();
                    }
                }
            }
        }
        progress?.Report(new(stageLabel, copiedFiles, total.Files, copiedBytes, total.Bytes));
    }

    private static void ForceDeleteDirectory(string root)
    {
        if (!Directory.Exists(root)) return;
        var dirs = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var current))
        {
            dirs.Add(current);
            foreach (var file in Directory.EnumerateFiles(current))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                File.Delete(file);
            }
            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(sub);
            }
        }
        for (var i = dirs.Count - 1; i >= 0; i--)
        {
            var attrs = File.GetAttributes(dirs[i]);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(dirs[i], attrs & ~FileAttributes.ReadOnly);
            Directory.Delete(dirs[i], false);
        }
    }
}
