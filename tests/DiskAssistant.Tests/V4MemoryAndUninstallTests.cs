using System.Runtime.InteropServices;
using DiskAssistant.Core;
using Microsoft.Win32;

namespace DiskAssistant.Tests;

internal static class V4MemoryAndUninstallTests
{
    public static void Run(Action<bool, string> check, string sandbox)
    {
        RunMemoryCompressionAndIndexCleanupTests(check, sandbox);
        RunRegistrySafetyAndBackupTests(check, sandbox);
        RunUninstallDirectoryAndResidueScannerTests(check, sandbox);
    }

    private static void RunMemoryCompressionAndIndexCleanupTests(Action<bool, string> check, string sandbox)
    {
        var dir = Directory.CreateDirectory(Path.Combine(sandbox, "mem-tree")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(dir, "sub")).FullName;
        var fileA = Path.Combine(sub, "alpha.bin");
        var fileB = Path.Combine(sub, "beta-link.bin");
        File.WriteAllBytes(fileA, new byte[4096]);
        check(CreateHardLink(fileB, fileA, IntPtr.Zero), "V4 测试创建硬链接夹具");

        var scan = TreeScanner.Scan(dir, CancellationToken.None);
        var nodeA = scan.Root.Descendants().Single(n => n.Name == "alpha.bin");
        var nodeB = scan.Root.Descendants().Single(n => n.Name == "beta-link.bin");
        check(nodeA.Path.Equals(fileA, StringComparison.OrdinalIgnoreCase) && nodeA.Name == "alpha.bin",
            "文件节点压缩存储后仍精确还原完整 Path 与短 Name");
        check(nodeA.AllocatedBytes > 0 && nodeB.SharedAllocation && nodeB.AllocatedBytes == 0 && !string.IsNullOrEmpty(nodeA.FileIdentity),
            "值类型 FileId 与拍平字段正确计算硬链接去重和兼容 FileIdentity");

        nodeA.AllocatedBytes = null;
        check(nodeA.AllocatedBytes == null, "AllocatedBytes 支持置空且不混淆为 0");
        nodeA.AllocatedBytes = 0;
        check(nodeA.AllocatedBytes == 0, "AllocatedBytes 支持精确表示 0 字节稀疏文件");

        // Test legacy single-file index auto-cleanup & UpdateNodesOnly preserving native_records
        var idxDir = Directory.CreateDirectory(Path.Combine(sandbox, "mem-idx")).FullName;
        var legacyDb = Path.Combine(idxDir, "scan-index.sqlite3");
        new ScanIndexStore(legacyDb).Save(scan, null);
        check(File.Exists(legacyDb), "写入同目录旧版单文件 scan-index.sqlite3");

        var multiStore = ScanIndexStore.ForDirectory(() => idxDir);
        var fakeNative = new NtfsSnapshot(dir, "vol-v4", 10, 88, [new(5, 5, ".", FileAttributes.Directory, 0, 0)]);
        multiStore.Save(scan, fakeNative);
        check(!File.Exists(legacyDb), "保存目录模式新索引后自动删除同源旧版 scan-index.sqlite3 节省磁盘");

        var loadedNoNative = multiStore.Load(dir, includeNative: false);
        check(loadedNoNative != null && loadedNoNative.Native == null && loadedNoNative.Result.Root.FileCount == 2,
            "includeNative=false 时界面不加载 NtfsSnapshot 原记录进内存");

        File.Delete(fileA);
        scan.Root.RemoveChildAndRecalculate(nodeA);
        var service = new DiskScanService(multiStore);
        service.PersistUpdatedResult(scan);
        var loadedWithNative = multiStore.Load(dir, includeNative: true);
        check(loadedWithNative?.Native?.NextUsn == 88 && loadedWithNative.Result.Root.FileCount == 1,
            "PersistUpdatedResult 原地更新 nodes 后完整保留原有 native_records 供增量刷新");
    }

    private static void RunRegistrySafetyAndBackupTests(Action<bool, string> check, string sandbox)
    {
        check(!RegistryBackup.IsSafeTargetKey("Software", null), "拒绝删除 Software 顶级根键");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Microsoft", null), "拒绝删除 Software\\Microsoft");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Microsoft\Windows\CurrentVersion\Run", null), "拒绝整键删除启动项 Run 键");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Tencent", null), "拒绝整键删除公共厂商根目录 Software\\Tencent");
        check(RegistryBackup.IsSafeTargetKey(@"Software\Microsoft\Windows\CurrentVersion\Run", "DeadAppUpdater"),
            "允许仅删除 Run 键下指定的单条启动项值");
        check(RegistryBackup.IsSafeTargetKey(@"Software\DiskAssistant.Tests\SampleApp", null),
            "允许删除具体软件独立子键");

        var guid = Guid.NewGuid().ToString("N");
        var testBase = @"Software\DiskAssistant.Tests\" + guid;
        var appSubKey = testBase + @"\DeadApp";
        var runSubKey = testBase + @"\Run";
        var bakDir = Path.Combine(sandbox, "reg-backups");

        using (var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        {
            using (var k = hive.CreateSubKey(appSubKey))
            {
                k.SetValue("InstallPath", @"C:\Fake\DeadApp");
                k.SetValue("Flag", 42, RegistryValueKind.DWord);
                using var nested = k.CreateSubKey("Profiles");
                nested.SetValue("Default", "1080p");
            }
            using (var rk = hive.CreateSubKey(runSubKey))
            {
                rk.SetValue("DeadAppHelper", "\"C:\\NonExistent\\DeadApp\\helper.exe\" --tray");
                rk.SetValue("OtherSurvivor", "\"C:\\Windows\\System32\\cmd.exe\"");
            }

            var keyBak = RegistryBackup.BackupAndDeleteKey("DeadApp", RegistryHive.CurrentUser, RegistryView.Registry64, appSubKey, bakDir);
            check(keyBak != null && File.Exists(keyBak) && hive.OpenSubKey(appSubKey) == null,
                "BackupAndDeleteKey 备份并事务删除任意软件配置子键");

            var valBak = RegistryBackup.BackupAndDeleteValue("DeadApp", RegistryHive.CurrentUser, RegistryView.Registry64, runSubKey, "DeadAppHelper", bakDir);
            using (var rkCheck = hive.OpenSubKey(runSubKey)!)
            {
                check(valBak != null && rkCheck.GetValue("DeadAppHelper") == null && (string?)rkCheck.GetValue("OtherSurvivor") == "\"C:\\Windows\\System32\\cmd.exe\"",
                    "BackupAndDeleteValue 精准删除单一启动项值且保留同键其他条目");
            }

            RegistryBackup.Restore(keyBak!);
            using (var restoredKey = hive.OpenSubKey(appSubKey))
            using (var restoredNested = restoredKey?.OpenSubKey("Profiles"))
            {
                check(restoredKey != null && (int?)restoredKey.GetValue("Flag") == 42 && (string?)restoredNested?.GetValue("Default") == "1080p",
                    "任意软件注册表子键支持从备份完整还原");
            }

            RegistryBackup.Restore(valBak!);
            using (var rkRestored = hive.OpenSubKey(runSubKey)!)
            {
                check((string?)rkRestored.GetValue("DeadAppHelper") == "\"C:\\NonExistent\\DeadApp\\helper.exe\" --tray",
                    "单条启动项值支持从备份完整还原");
            }

            hive.DeleteSubKeyTree(testBase, false);
        }
    }

    private static void RunUninstallDirectoryAndResidueScannerTests(Action<bool, string> check, string sandbox)
    {
        var fakeApp = new InstalledApp("FancyScreen 2.4.0 (x64)", "Acme Studio Ltd.", "2.4.0",
            Path.Combine(sandbox, "Apps", "FancyScreen"), "\"C:\\no\\uninstall.exe\"",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FancyScreen", RegistryHive.CurrentUser, RegistryView.Registry64, 0);

        var tokens = UninstallResidueScanner.ExtractAppTokens(fakeApp);
        check(tokens.Contains("FancyScreen", StringComparer.OrdinalIgnoreCase) &&
              !tokens.Contains("App", StringComparer.OrdinalIgnoreCase),
            "ExtractAppTokens 清洗版本号与位数并提取核心特征名");

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        check(!SafetyGuard.CanCleanUninstallDirectory(pf, pf).Allowed, "禁止清理 Program Files 根目录");

        var sharedOther = new InstalledApp("OtherAliveTool", "Someone", "1.0", Path.Combine(sandbox, "Apps", "SharedTool"), "", "", RegistryHive.CurrentUser, RegistryView.Registry64, 0);
        var sharedDir = Directory.CreateDirectory(Path.Combine(sandbox, "Apps", "SharedTool")).FullName;
        check(!SafetyGuard.CanCleanUninstallDirectory(sharedDir, fakeApp.Location, [sharedOther]).Allowed,
            "与仍在使用的软件目录重叠时禁止清理");

        var guid = Guid.NewGuid().ToString("N");
        var regTestRoot = @"Software\DiskAssistant.Tests\" + guid;
        var simAppData = Directory.CreateDirectory(Path.Combine(sandbox, "sim-roaming")).FullName;
        var residueDir = Directory.CreateDirectory(Path.Combine(simAppData, "FancyScreen")).FullName;
        File.WriteAllText(Path.Combine(residueDir, "config.json"), "leftover");
        var aliveDir = Directory.CreateDirectory(Path.Combine(simAppData, "AliveApp")).FullName;
        var aliveApp = new InstalledApp("AliveApp", "Vendor", "1.0", Path.Combine(sandbox, "Apps", "AliveApp"), "", "", RegistryHive.CurrentUser, RegistryView.Registry64, 0);

        using (var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        {
            using (var k1 = hive.CreateSubKey(regTestRoot + @"\SwRoot\FancyScreen"))
                k1.SetValue("LastDir", "C:\\temp");
            using (var kAlive = hive.CreateSubKey(regTestRoot + @"\SwRoot\AliveApp"))
                kAlive.SetValue("Keep", 1);
            using (var kRun = hive.CreateSubKey(regTestRoot + @"\RunRoot"))
                kRun.SetValue("FancyAuto", $"\"{Path.Combine(fakeApp.Location, "FancyScreen.exe")}\"");

            var env = new UninstallScanEnvironment(
                SoftwareRoots: [regTestRoot + @"\SwRoot"],
                RunRoots: [regTestRoot + @"\RunRoot"],
                DirectoryRoots: [simAppData],
                IsAdminOverride: true);

            var found = UninstallResidueScanner.Scan(fakeApp, [aliveApp], CancellationToken.None, env);
            check(found.Any(f => f.Kind == ResidueKind.RegistryKey && f.RegistrySubKey == regTestRoot + @"\SwRoot\FancyScreen"),
                "UninstallResidueScanner 检出软件专属注册表残留键");
            check(found.Any(f => f.Kind == ResidueKind.RegistryRunValue && f.ValueName == "FancyAuto"),
                "UninstallResidueScanner 检出失效开机启动项残留");
            check(found.Any(f => f.Kind == ResidueKind.Directory && f.TargetPath.Equals(residueDir, StringComparison.OrdinalIgnoreCase)),
                "UninstallResidueScanner 检出 AppData 残留文件夹");
            check(!found.Any(f => f.TargetPath.Contains("AliveApp", StringComparison.OrdinalIgnoreCase)),
                "UninstallResidueScanner 不触碰其他仍在安装软件的目录或键");

            var bakDir = Path.Combine(sandbox, "scanner-bak");
            var summary = UninstallResidueScanner.Clean(fakeApp, found.Where(f => f.Kind != ResidueKind.Directory), bakDir);
            check(summary.RegistryCleaned == 2 && summary.BackupFiles.Count == 2 && summary.Skipped == 0,
                "UninstallResidueScanner.Clean 安全备份并清理注册表键与启动项值");

            hive.DeleteSubKeyTree(regTestRoot, false);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string target, IntPtr security);
}
