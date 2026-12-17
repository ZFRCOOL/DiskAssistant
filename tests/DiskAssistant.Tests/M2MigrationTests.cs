using System.Security.Cryptography;
using DiskAssistant.Core;

namespace DiskAssistant.Tests;

internal static class M2MigrationTests
{
    public static void Run(Action<bool, string> check, string sandbox)
    {
        RunJunctionTests(check, sandbox);
        RunSafetyMigrateTests(check, sandbox);
        RunMigrationHappyAndRestoreTests(check, sandbox);
        RunMigrationRollbackAndGuardTests(check, sandbox);
        RunJunctionScanAndIndexV3Tests(check, sandbox);
    }

    private static void RunJunctionTests(Action<bool, string> check, string sandbox)
    {
        var target = Directory.CreateDirectory(Path.Combine(sandbox, "junc-target")).FullName;
        var payload = Path.Combine(target, "data.txt");
        File.WriteAllText(payload, "junction-payload");
        var junction = Path.Combine(sandbox, "junc-link");

        NtfsJunction.Create(junction, target);
        check(Directory.Exists(junction) && SafetyGuard.IsReparsePoint(junction), "免管理员成功创建真实 NTFS 目录联接");
        check(NtfsJunction.TryReadTarget(junction, out var resolved) &&
            resolved.Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase),
            "NtfsJunction.TryReadTarget 正确解析联接目标路径");
        check(File.ReadAllText(Path.Combine(junction, "data.txt")) == "junction-payload",
            "通过新建 NTFS 目录联接可正常读取目标文件内容");

        NtfsJunction.Remove(junction);
        check(!Directory.Exists(junction) && File.ReadAllText(payload) == "junction-payload",
            "NtfsJunction.Remove 仅拆除联接壳且完整保留目标目录数据");

        var realDir = Directory.CreateDirectory(Path.Combine(sandbox, "real-dir-protect")).FullName;
        File.WriteAllText(Path.Combine(realDir, "keep.txt"), "must-stay");
        bool refusedRealDir = false;
        try { NtfsJunction.Remove(realDir); }
        catch (InvalidOperationException) { refusedRealDir = true; }
        check(refusedRealDir && File.Exists(Path.Combine(realDir, "keep.txt")),
            "NtfsJunction.Remove 拒绝删除非联接普通目录");
    }

    private static void RunSafetyMigrateTests(Action<bool, string> check, string sandbox)
    {
        var destParent = Directory.CreateDirectory(Path.Combine(sandbox, "dest-parent")).FullName;
        var sourceDir = Directory.CreateDirectory(Path.Combine(sandbox, "migratable-dir")).FullName;

        check(!SafetyGuard.CanMigrate(Environment.GetFolderPath(Environment.SpecialFolder.Windows), destParent, true).Allowed,
            "SafetyGuard.CanMigrate 禁止外迁 Windows 目录");
        check(!SafetyGuard.CanMigrate(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), destParent, true).Allowed,
            "SafetyGuard.CanMigrate 禁止外迁 Program Files 目录");
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        check(!SafetyGuard.CanMigrateSource(Path.Combine(localApp, "Programs")).Allowed,
            "SafetyGuard.CanMigrateSource 禁止外迁 AppData\\Local\\Programs");
        check(!SafetyGuard.CanMigrateSource(Path.Combine(localApp, "Packages")).Allowed,
            "SafetyGuard.CanMigrateSource 禁止外迁 AppData\\Local\\Packages");

        var fakeFile = Path.Combine(sandbox, "not-a-dir.txt");
        File.WriteAllText(fakeFile, "x");
        check(!SafetyGuard.CanMigrate(fakeFile, destParent, true).Allowed,
            "SafetyGuard.CanMigrate 拒绝单个文件外迁");

        var junction = Path.Combine(Environment.CurrentDirectory, ".test-data", "link-root", "junction");
        check(!SafetyGuard.CanMigrate(junction, destParent, true).Allowed,
            "SafetyGuard.CanMigrate 拒绝外迁已是目录联接的路径");

        check(!SafetyGuard.CanMigrate(sourceDir, destParent, allowSameVolumeForTest: false).Allowed,
            "SafetyGuard.CanMigrate 在生产模式拒绝同盘外迁");

        var nestedDest = Directory.CreateDirectory(Path.Combine(sourceDir, "inside")).FullName;
        check(!SafetyGuard.CanMigrate(sourceDir, nestedDest, allowSameVolumeForTest: true).Allowed,
            "SafetyGuard.CanMigrate 拒绝目标目录位于源目录内部");

        check(SafetyGuard.CanMigrate(sourceDir, destParent, allowSameVolumeForTest: true).Allowed,
            "SafetyGuard.CanMigrate 允许合规的普通测试子目录");
    }

    private static void RunMigrationHappyAndRestoreTests(Action<bool, string> check, string sandbox)
    {
        var source = Directory.CreateDirectory(Path.Combine(sandbox, "app-data-src")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(source, "子目录", "deep")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "empty-sub"));
        var file1 = Path.Combine(source, "配置.json");
        var file2 = Path.Combine(nested, "readonly.dat");
        File.WriteAllText(file1, "{\"ok\":true}");
        File.WriteAllBytes(file2, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        File.SetAttributes(file2, FileAttributes.ReadOnly);

        var hash1 = SHA256.HashData(File.ReadAllBytes(file1));
        var hash2 = SHA256.HashData(File.ReadAllBytes(file2));

        var destParent = Directory.CreateDirectory(Path.Combine(sandbox, "guard-links")).FullName;
        var recovery = new RecoveryStore(Path.Combine(sandbox, "mig-recovery"));
        var svc = new FolderMigrationService();

        var outcome = svc.Migrate(
            source,
            destParent,
            "测试应用数据",
            [],
            recovery,
            allowSameVolumeForTest: true,
            targetFolderName: "custom-app-folder");

        var expectedTarget = Path.Combine(destParent, "custom-app-folder");
        check(outcome.Record.TargetPath.Equals(expectedTarget, StringComparison.OrdinalIgnoreCase),
            "外迁支持自定义目标文件夹名称（如 wps-addons）");
        check(NtfsJunction.TryReadTarget(source, out var linked) &&
            linked.Equals(expectedTarget, StringComparison.OrdinalIgnoreCase),
            "6 阶段事务外迁后原路径变为指向目标的 NTFS 联接");
        check(SHA256.HashData(File.ReadAllBytes(file1)).SequenceEqual(hash1) &&
            SHA256.HashData(File.ReadAllBytes(file2)).SequenceEqual(hash2) &&
            Directory.Exists(Path.Combine(source, "empty-sub")),
            "外迁后通过联接访问所有文件哈希及空目录完整一致");
        check(!Directory.EnumerateDirectories(sandbox, "*.diskassistant-bak-*").Any() &&
            !Directory.EnumerateDirectories(destParent, "*.staging-*").Any(),
            "外迁完成后不残留备份或 staging 临时目录");
        check(recovery.ListMigrations().Count == 1, "外迁后持久化保存恢复清单");

        // Now one-click restore back to original location
        svc.Restore(outcome.Record, recovery, allowSameVolumeForTest: true);
        check(Directory.Exists(source) && !SafetyGuard.IsReparsePoint(source),
            "一键迁回后原路径恢复为真实普通目录而非联接");
        check(SHA256.HashData(File.ReadAllBytes(file1)).SequenceEqual(hash1) &&
            SHA256.HashData(File.ReadAllBytes(file2)).SequenceEqual(hash2),
            "一键迁回后所有文件内容与 SHA-256 哈希完整一致");
        check(!Directory.Exists(expectedTarget) && recovery.ListMigrations().Count == 0,
            "迁回完成后清理目标盘副本与恢复清单");

        File.SetAttributes(file2, FileAttributes.Normal);
    }

    private static void RunMigrationRollbackAndGuardTests(Action<bool, string> check, string sandbox)
    {
        var source = Directory.CreateDirectory(Path.Combine(sandbox, "locked-src")).FullName;
        var lockedFile = Path.Combine(source, "in-use.db");
        var intactFile = Path.Combine(source, "keep.txt");
        File.WriteAllText(lockedFile, "locked-content");
        File.WriteAllText(intactFile, "keep-content");

        var destParent = Directory.CreateDirectory(Path.Combine(sandbox, "locked-dest")).FullName;
        var recovery = new RecoveryStore(Path.Combine(sandbox, "locked-recovery"));
        var svc = new FolderMigrationService();

        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            bool failedOnLock = false;
            try { svc.Migrate(source, destParent, "锁定测试", [], recovery, allowSameVolumeForTest: true); }
            catch (IOException) { failedOnLock = true; }
            check(failedOnLock, "文件被独占锁定时安全中止外迁并报错");
        }
        check(Directory.Exists(source) && !SafetyGuard.IsReparsePoint(source) &&
            File.ReadAllText(intactFile) == "keep-content" &&
            File.ReadAllText(lockedFile) == "locked-content",
            "文件锁定失败后源目录及全部文件完好回滚且未变联接");
        check(!Directory.EnumerateDirectories(destParent).Any() && recovery.ListMigrations().Count == 0,
            "失败回滚后不残留目标副本或恢复记录");

        // Refuse nested reparse point inside source
        var nestedOuter = Directory.CreateDirectory(Path.Combine(sandbox, "nested-junc-outer")).FullName;
        var nestedRealTarget = Directory.CreateDirectory(Path.Combine(sandbox, "nested-junc-target")).FullName;
        NtfsJunction.Create(Path.Combine(nestedOuter, "inner-link"), nestedRealTarget);
        bool refusedNested = false;
        try { svc.Migrate(nestedOuter, destParent, "嵌套联接", [], recovery, allowSameVolumeForTest: true); }
        catch (InvalidOperationException) { refusedNested = true; }
        check(refusedNested && !SafetyGuard.IsReparsePoint(nestedOuter),
            "拒绝外迁内部已包含目录联接的目录");
        NtfsJunction.Remove(Path.Combine(nestedOuter, "inner-link"));

        // Refuse overwriting existing non-empty destination
        var nonEmptySrc = Directory.CreateDirectory(Path.Combine(sandbox, "existing-dest-src")).FullName;
        File.WriteAllText(Path.Combine(nonEmptySrc, "a.txt"), "src");
        var existingTarget = Directory.CreateDirectory(Path.Combine(destParent, "existing-dest-src")).FullName;
        File.WriteAllText(Path.Combine(existingTarget, "existing.txt"), "do-not-overwrite");
        bool refusedOverwrite = false;
        try { svc.Migrate(nonEmptySrc, destParent, "防覆盖", [], recovery, allowSameVolumeForTest: true); }
        catch (IOException) { refusedOverwrite = true; }
        check(refusedOverwrite && File.ReadAllText(Path.Combine(existingTarget, "existing.txt")) == "do-not-overwrite",
            "目标位置已存在非空目录时拒绝覆盖");
    }

    private static void RunJunctionScanAndIndexV3Tests(Action<bool, string> check, string sandbox)
    {
        var scanRoot = Directory.CreateDirectory(Path.Combine(sandbox, "scan-with-junction")).FullName;
        var outsideTarget = Directory.CreateDirectory(Path.Combine(sandbox, "outside-target")).FullName;
        File.WriteAllBytes(Path.Combine(outsideTarget, "big.bin"), new byte[4096]);
        var localFile = Path.Combine(scanRoot, "local.txt");
        File.WriteAllText(localFile, "12345");
        var junctionPath = Path.Combine(scanRoot, "migrated-app");
        NtfsJunction.Create(junctionPath, outsideTarget);

        var result = TreeScanner.Scan(scanRoot, CancellationToken.None);
        var juncNode = result.Root.Children.SingleOrDefault(n => n.Name == "migrated-app");
        check(juncNode != null && juncNode.LinkTarget != null &&
            juncNode.LinkTarget.Equals(outsideTarget, StringComparison.OrdinalIgnoreCase),
            "TreeScanner 保留目录联接为可见节点并记录真实 LinkTarget");
        check(juncNode?.Bytes == 0 && juncNode.Kind == "目录联接" && juncNode.Verdict == "已外迁联接",
            "已外迁目录联接显示 0 字节且不重复统计目标盘占用");
        check(result.Root.Bytes == 5 && result.Root.Skipped == 0 && result.Root.AllocatedBytes != null,
            "有效目录联接不触发 Skipped 不完整标记且父目录分配统计保持完整");

        var dbPath = Path.Combine(sandbox, "v3-index.sqlite3");
        var store = new ScanIndexStore(dbPath);
        store.Save(result, null, CancellationToken.None);
        var loaded = store.Load(scanRoot);
        var loadedJunc = loaded?.Result.Root.Children.SingleOrDefault(n => n.Name == "migrated-app");
        check(loaded != null && loadedJunc?.LinkTarget != null &&
            loadedJunc.LinkTarget.Equals(outsideTarget, StringComparison.OrdinalIgnoreCase) &&
            loaded.Result.Root.Skipped == 0,
            "ScanIndexStore v3 完整保存与恢复目录联接节点与 LinkTarget");

        // Also verify FromNative handles directory junctions cleanly
        var nativeSnapshot = new NtfsSnapshot(scanRoot, "test-vol", 1, 10,
        [
            new(5, 5, ".", FileAttributes.Directory, 0, 0),
            new(20, 5, "local.txt", FileAttributes.Archive, 5, 4096),
            new(21, 5, "migrated-app", FileAttributes.Directory | FileAttributes.ReparsePoint, 0, 0)
        ]);
        var nativeTree = DiskScanService.FromNative(nativeSnapshot, [], CancellationToken.None);
        var nativeJunc = nativeTree.Root.Children.SingleOrDefault(n => n.Name == "migrated-app");
        check(nativeJunc?.LinkTarget != null && nativeTree.Root.Skipped == 0 && nativeTree.Root.Bytes == 5,
            "NTFS MFT 扫描路径同样保留目录联接节点且不误报 Skipped");

        NtfsJunction.Remove(junctionPath);
    }
}
