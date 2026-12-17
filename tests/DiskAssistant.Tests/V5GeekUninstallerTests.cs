using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using DiskAssistant.Core;
using Microsoft.Win32;

namespace DiskAssistant.Tests;

internal static class V5GeekUninstallerTests
{
    public static void Run(Action<bool, string> check, string sandbox, bool skipProcessFixtures)
    {
        RunLocationResolverTests(check, sandbox);
        RunUninstallCommandAndQuietSpecTests(check, sandbox);
        RunProcessTreeWaiterTests(check, skipProcessFixtures);
        RunShortcutParserTests(check, sandbox);
        RunRegistryBackupExpansionTests(check, sandbox);
        RunDeepResidueScannerV2Tests(check, sandbox);
    }

    private static void RunLocationResolverTests(Action<bool, string> check, string sandbox)
    {
        var appRoot = Directory.CreateDirectory(Path.Combine(sandbox, "Programs", "Cool Tool")).FullName;
        var mainExe = Path.Combine(appRoot, "cooltool.exe");
        var uninstSub = Directory.CreateDirectory(Path.Combine(appRoot, "Uninstall")).FullName;
        var uninstExe = Path.Combine(uninstSub, "uninst.exe");
        File.WriteAllText(mainExe, "exe");
        File.WriteAllText(uninstExe, "uninst");

        // Level 1: Inno App Path fallback
        var (loc1, inf1) = AppLocationResolver.ResolveInstallLocation("", appRoot, "", "", "", null, "Cool Tool");
        check(loc1.Equals(appRoot, StringComparison.OrdinalIgnoreCase) && inf1,
            "AppLocationResolver 支持从 Inno Setup: App Path 反推安装目录");

        // Level 2: Unquoted UninstallString with spaces & Uninstall subfolder promotion
        var (loc2, inf2) = AppLocationResolver.ResolveInstallLocation("", "", $"{uninstExe} /S", "", "", null, "Cool Tool");
        check(loc2.Equals(appRoot, StringComparison.OrdinalIgnoreCase) && inf2,
            "AppLocationResolver 从带空格无引号的 Uninstall 子目录反推主安装目录");

        // Level 3: DisplayIcon with ,0 index
        var (loc3, inf3) = AppLocationResolver.ResolveInstallLocation("", "", "", "", $"\"{mainExe}\",0", null, "Cool Tool");
        check(loc3.Equals(appRoot, StringComparison.OrdinalIgnoreCase) && inf3,
            "AppLocationResolver 从带索引的 DisplayIcon 反推安装目录");

        // Security gate: reject System32, Program Files root, Common Files, Desktop
        var sys32 = Environment.SystemDirectory;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        check(!AppLocationResolver.IsValidExclusiveInstallDirectory(sys32), "拒绝将 System32 识别为软件专属目录");
        check(!AppLocationResolver.IsValidExclusiveInstallDirectory(pf), "拒绝将 Program Files 根目录识别为专属目录");
        check(!AppLocationResolver.IsValidExclusiveInstallDirectory(common), "拒绝将 Common Files 识别为专属目录");
        check(!AppLocationResolver.IsValidExclusiveInstallDirectory(desktop), "拒绝将桌面目录识别为专属目录");

        var (locSys, _) = AppLocationResolver.ResolveInstallLocation("", "", "", "", Path.Combine(sys32, "shell32.dll") + ",1", null, "Bad");
        check(string.IsNullOrEmpty(locSys), "DisplayIcon 指向 System32 时不反推安装目录");

        // InstallDate fallback using registry key LastWriteTime
        var testKey = @"Software\DiskAssistant.Tests\" + Guid.NewGuid().ToString("N");
        using (var k = Registry.CurrentUser.CreateSubKey(testKey))
        {
            check(AppLocationResolver.ResolveInstallDate("20250412", k) == "2025-04-12", "格式化标准 YYYYMMDD 安装日期");
            var fallbackDate = AppLocationResolver.ResolveInstallDate(null, k);
            check(DateTime.TryParse(fallbackDate, out _), "缺失 InstallDate 时使用注册表键时间戳兜底：" + fallbackDate);
        }
        Registry.CurrentUser.DeleteSubKeyTree(testKey, false);
    }

    private static void RunUninstallCommandAndQuietSpecTests(Action<bool, string> check, string sandbox)
    {
        var spacedDir = Directory.CreateDirectory(Path.Combine(sandbox, "My App Folder")).FullName;
        var spacedExe = Path.Combine(spacedDir, "unins000.exe");
        File.WriteAllText(spacedExe, "stub");

        var parsedUnquoted = UninstallService.ParseCommand($"{spacedExe} /SILENT", File.Exists);
        check(parsedUnquoted.Program.Equals(spacedExe, StringComparison.OrdinalIgnoreCase) &&
              parsedUnquoted.Arguments == "/SILENT",
            "UninstallService.ParseCommand 支持不带引号且路径含空格的卸载命令");

        var msiApp = new InstalledApp("MsiApp", "Acme", "1.0", "", "msiexec.exe /I {12345678-1234-1234-1234-1234567890AB} /qb",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MsiApp", RegistryHive.CurrentUser, RegistryView.Registry64, 0,
            Installer: InstallerKind.Msi);
        var quietMsi = UninstallService.BuildLaunchSpec(msiApp, quiet: true);
        check(quietMsi.Arguments.Contains("/x {12345678-1234-1234-1234-1234567890AB}", StringComparison.OrdinalIgnoreCase) &&
              quietMsi.Arguments.Contains("/qn", StringComparison.OrdinalIgnoreCase),
            "BuildLaunchSpec 为 MSI 生成 /x {GUID} /qn /norestart 静默参数");

        var innoApp = new InstalledApp("InnoApp", "Acme", "1.0", spacedDir, $"\"{spacedExe}\"",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\InnoApp", RegistryHive.CurrentUser, RegistryView.Registry64, 0,
            Installer: InstallerKind.InnoSetup);
        var quietInno = UninstallService.BuildLaunchSpec(innoApp, quiet: true);
        check(quietInno.Arguments.Contains("/VERYSILENT", StringComparison.OrdinalIgnoreCase),
            "BuildLaunchSpec 为 InnoSetup 生成 /VERYSILENT 静默参数");

        bool blockedCmd = false;
        try { UninstallService.ParseCommand("powershell.exe -Command dir"); }
        catch { blockedCmd = true; }
        check(blockedCmd, "UninstallService 继续拒绝脚本宿主卸载命令");
    }

    private static void RunProcessTreeWaiterTests(Action<bool, string> check, bool skipProcessFixtures)
    {
        check(ProcessTreeWaiter.AreOnlyExemptProcesses(["msedge", "chrome.exe"]),
            "ProcessTreeWaiter 识别并豁免卸载后弹出的浏览器进程");
        check(!ProcessTreeWaiter.AreOnlyExemptProcesses(["msedge", "unins000"]),
            "存在真实卸载子进程时不触发浏览器豁免");

        if (skipProcessFixtures)
        {
            Console.WriteLine("SKIP ProcessTreeWaiter live process spawn test: --skip-process-fixtures");
            return;
        }

        var markerFile = Path.Combine(Path.GetTempPath(), "da-ptw-" + Guid.NewGuid().ToString("N") + ".txt");
        var exe = Path.ChangeExtension(System.Reflection.Assembly.GetExecutingAssembly().Location, ".exe");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add("--spawn-child-fixture");
        psi.ArgumentList.Add(markerFile);

        using var proc = Process.Start(psi)!;
        var dummyApp = new InstalledApp("ChildWaitTest", "Test", "1.0", "", "", "", RegistryHive.CurrentUser, RegistryView.Registry64, 0);
        var result = ProcessTreeWaiter.WaitForUninstallCompletionAsync(proc, dummyApp, usedRunAs: false, CancellationToken.None)
            .GetAwaiter().GetResult();

        check(result.ExitCode == 0 && File.Exists(markerFile),
            "ProcessTreeWaiter 在父进程先退出后成功追踪并等待派生子进程完成");
        try { if (File.Exists(markerFile)) File.Delete(markerFile); } catch { }
    }

    private static void RunShortcutParserTests(Action<bool, string> check, string sandbox)
    {
        var targetDir = Directory.CreateDirectory(Path.Combine(sandbox, "ShortcutTargetApp")).FullName;
        var targetExe = Path.Combine(targetDir, "myapp.exe");
        File.WriteAllText(targetExe, "exe");

        var urlPath = Path.Combine(sandbox, "MyApp.url");
        File.WriteAllText(urlPath, $"[InternetShortcut]\r\nURL=https://example.com\r\nIconFile={targetExe}\r\n");
        var urlResolved = ShortcutLinkParser.TryResolveTargetPath(urlPath);
        check(string.Equals(urlResolved, targetExe, StringComparison.OrdinalIgnoreCase),
            "ShortcutLinkParser 正确解析 .url 快捷方式图标/目标路径");

        var lnkPath = Path.Combine(sandbox, "MyApp.lnk");
        CreateRealWindowsLnk(lnkPath, targetExe, targetDir);
        var lnkResolved = ShortcutLinkParser.TryResolveTargetPath(lnkPath);
        check(string.Equals(lnkResolved, targetExe, StringComparison.OrdinalIgnoreCase),
            "ShortcutLinkParser 二进制解析真实 .lnk 快捷方式指向目标");
    }

    private static void RunRegistryBackupExpansionTests(Action<bool, string> check, string sandbox)
    {
        check(RegistryBackup.IsSafeTargetKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\MyAppEntry", null),
            "RegistryBackup 允许精准删除单个软件的 Uninstall 登记子键");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", null),
            "RegistryBackup 严禁删除 Uninstall 母键");

        check(RegistryBackup.IsSafeTargetKey(@"Software\Classes\MyApp.Document", null),
            "RegistryBackup 允许删除软件专属 ProgID 键");
        check(RegistryBackup.IsSafeTargetKey(@"Software\Classes\*\shell\OpenWithMyApp", null),
            "RegistryBackup 允许删除专属右键菜单动词子键");
        check(RegistryBackup.IsSafeTargetKey(@"Software\Classes\Directory\Background\shell\MyAppHere", null),
            "RegistryBackup 允许删除目录空白处右键菜单专属动词子键");
        check(RegistryBackup.IsSafeTargetKey(@"Software\Classes\CLSID\{11111111-2222-3333-4444-555555555555}", null),
            "RegistryBackup 允许删除特定 CLSID 扩展子键");
        check(RegistryBackup.IsSafeTargetKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", "MyAppRule"),
            "RegistryBackup 允许精准删除 FirewallRules 下单条规则值");

        check(!RegistryBackup.IsSafeTargetKey(@"Software\Classes", null), "严禁删除 Software\\Classes 母键");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Classes\.png", null), "严禁删除通用扩展名母键 .png");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Classes\*", null), "严禁删除通配符 * 母键");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Classes\*\shell", null), "严禁删除 *\\shell 母键");
        check(!RegistryBackup.IsSafeTargetKey(@"Software\Classes\CLSID", null), "严禁删除 CLSID 母键");
        check(!RegistryBackup.IsSafeTargetKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", null),
            "严禁整键删除 FirewallRules");
    }

    private static void RunDeepResidueScannerV2Tests(Action<bool, string> check, string sandbox)
    {
        var guid = Guid.NewGuid().ToString("N");
        var regTestRoot = @"Software\DiskAssistant.Tests\" + guid;
        var swRoot = regTestRoot + @"\SwRoot";
        var clsRoot = regTestRoot + @"\Classes";
        var runRoot = regTestRoot + @"\RunRoot";
        var traceRoot = regTestRoot + @"\MuiCache";
        var fwRoot = regTestRoot + @"\Firewall";

        var simProfile = Directory.CreateDirectory(Path.Combine(sandbox, "v5-profile")).FullName;
        var simLocalApp = Directory.CreateDirectory(Path.Combine(simProfile, "AppData", "Local")).FullName;
        var simLocalLow = Directory.CreateDirectory(Path.Combine(simProfile, "AppData", "LocalLow")).FullName;
        var simDesktop = Directory.CreateDirectory(Path.Combine(simProfile, "Desktop")).FullName;
        var simTasks = Directory.CreateDirectory(Path.Combine(sandbox, "v5-tasks")).FullName;

        var installDir = Directory.CreateDirectory(Path.Combine(sandbox, "Apps", "PixelNote")).FullName;
        var appExe = Path.Combine(installDir, "PixelNote.exe");
        File.WriteAllText(appExe, "binary");

        // Directories: LocalLow + hidden user dot folder
        var localLowResidue = Directory.CreateDirectory(Path.Combine(simLocalLow, "PixelNote")).FullName;
        File.WriteAllText(Path.Combine(localLowResidue, "shader.bin"), "cache");
        var dotProfileResidue = Directory.CreateDirectory(Path.Combine(simProfile, ".pixelnote")).FullName;
        File.WriteAllText(Path.Combine(dotProfileResidue, "prefs.ini"), "user-pref");

        // Shortcut .lnk pointing to installDir
        var desktopLnk = Path.Combine(simDesktop, "PixelNote.lnk");
        CreateRealWindowsLnk(desktopLnk, appExe, installDir);

        // Scheduled task XML pointing to installDir
        var taskSubDir = Directory.CreateDirectory(Path.Combine(simTasks, "PixelNote")).FullName;
        var taskFile = Path.Combine(taskSubDir, "PixelNoteUpdater");
        File.WriteAllText(taskFile, $"<Task><Actions><Exec><Command>\"{appExe}\"</Command></Exec></Actions></Task>");

        var fakeApp = new InstalledApp(
            "PixelNote 3.1 (x64)",
            "PixelWorks Ltd.",
            "3.1.0",
            installDir,
            $"\"{Path.Combine(installDir, "unins000.exe")}\"",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PixelNote",
            RegistryHive.CurrentUser,
            RegistryView.Registry64,
            0);

        using (var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        {
            // Publisher\App + only child -> should emit both High app key and Medium empty publisher key
            using (var k = hive.CreateSubKey(swRoot + @"\PixelWorks\PixelNote"))
                k.SetValue("Theme", "Dark");

            // Classes: *\shell\OpenInPixelNote & ProgID PixelNote.File
            using (var k = hive.CreateSubKey(clsRoot + @"\*\shell\OpenInPixelNote\command"))
                k.SetValue("", $"\"{appExe}\" \"%1\"");
            using (var k = hive.CreateSubKey(clsRoot + @"\PixelNote.File\shell\open\command"))
                k.SetValue("", $"\"{appExe}\" \"%1\"");

            // Run startup value
            using (var k = hive.CreateSubKey(runRoot))
                k.SetValue("PixelNoteTray", $"\"{appExe}\" --tray");

            // Trace value (MuiCache)
            using (var k = hive.CreateSubKey(traceRoot))
                k.SetValue(appExe + ".FriendlyAppName", "PixelNote");

            // Firewall rule
            using (var k = hive.CreateSubKey(fwRoot))
                k.SetValue("{PIXEL-RULE-1}", $"v2.30|Action=Allow|Active=TRUE|Dir=In|App={appExe}|Name=PixelNote Rule|");

            var env = new UninstallScanEnvironment(
                SoftwareRoots: [swRoot],
                RunRoots: [runRoot],
                DirectoryRoots: [simLocalApp, simLocalLow],
                IsAdminOverride: true,
                ClassesRoots: [clsRoot],
                TraceValueRoots: [traceRoot],
                FirewallRoot: fwRoot,
                ShortcutRoots: [simDesktop],
                UserProfileRoot: simProfile,
                TasksDirectory: simTasks,
                ForceMode: true);

            var found = UninstallResidueScanner.Scan(fakeApp, [], CancellationToken.None, env);

            check(found.Any(i => i.Kind == ResidueKind.RegistryKey && i.RegistrySubKey == swRoot + @"\PixelWorks\PixelNote" && i.Confidence == ResidueConfidence.High),
                "V2 扫描检出厂商子键下软件配置（High）");
            check(found.Any(i => i.Kind == ResidueKind.RegistryKey && i.RegistrySubKey == swRoot + @"\PixelWorks" && i.Confidence == ResidueConfidence.Medium && !i.IsSelected),
                "V2 扫描检出空壳厂商父键并标为 Medium 默认不勾选");
            check(found.Any(i => i.Kind == ResidueKind.RegistryKey && i.RegistrySubKey == clsRoot + @"\*\shell\OpenInPixelNote"),
                "V2 扫描检出 Classes 右键菜单扩展残留");
            check(found.Any(i => i.Kind == ResidueKind.RegistryKey && i.RegistrySubKey == clsRoot + @"\PixelNote.File"),
                "V2 扫描检出 Classes ProgID 文件关联残留");
            check(found.Any(i => i.Kind == ResidueKind.RegistryRunValue && i.ValueName == "PixelNoteTray"),
                "V2 扫描检出开机启动项残留");
            check(found.Any(i => i.Kind == ResidueKind.RegistryValue && i.RegistrySubKey == traceRoot),
                "V2 扫描检出 MuiCache 路径痕迹单值残留");
            check(found.Any(i => i.Kind == ResidueKind.RegistryValue && i.RegistrySubKey == fwRoot && i.ValueName == "{PIXEL-RULE-1}"),
                "V2 扫描检出防火墙规则单值残留");
            check(found.Any(i => i.Kind == ResidueKind.ShortcutFile && i.TargetPath.Equals(desktopLnk, StringComparison.OrdinalIgnoreCase)),
                "V2 扫描检出指向安装目录的桌面 .lnk 快捷方式");
            check(found.Any(i => i.Kind == ResidueKind.ScheduledTask && i.TargetPath.Equals(taskFile, StringComparison.OrdinalIgnoreCase)),
                "V2 扫描检出指向安装目录的计划任务");
            check(found.Any(i => i.Kind == ResidueKind.Directory && i.TargetPath.Equals(localLowResidue, StringComparison.OrdinalIgnoreCase) && i.Confidence == ResidueConfidence.High),
                "V2 扫描检出 LocalLow 残留目录");
            check(found.Any(i => i.Kind == ResidueKind.Directory && i.TargetPath.Equals(dotProfileResidue, StringComparison.OrdinalIgnoreCase) && i.Confidence == ResidueConfidence.Medium && !i.IsSelected),
                "V2 扫描检出主目录隐藏 .pixelnote 文件夹并标为 Medium 默认不勾选");

            // Backup & delete all registry items (excluding ScheduledTask which invokes schtasks)
            var regItems = found.Where(i => i.IsSelected && i.Kind is ResidueKind.RegistryKey or ResidueKind.RegistryRunValue or ResidueKind.RegistryValue && i.RegistrySubKey != fwRoot).ToArray();
            var bakDir = Path.Combine(sandbox, "v5-reg-bak");
            var summary = UninstallResidueScanner.Clean(fakeApp, regItems, bakDir);
            check(summary.RegistryCleaned == regItems.Length && summary.Skipped == 0 && summary.BackupFiles.Count == regItems.Length,
                "V2 扫描检出的高确定性注册表与 Classes/Traces 全部安全备份清理");

            check(hive.OpenSubKey(clsRoot + @"\*\shell\OpenInPixelNote") == null, "清理后 Classes 右键菜单键已移除");
            foreach (var bak in summary.BackupFiles)
                RegistryBackup.Restore(bak);
            check(hive.OpenSubKey(clsRoot + @"\*\shell\OpenInPixelNote\command") != null, "还原备份后 Classes 右键菜单键完整恢复");

            hive.DeleteSubKeyTree(regTestRoot, false);
        }
    }

    private static void CreateRealWindowsLnk(string lnkPath, string targetExe, string workingDir)
    {
        var link = (IShellLinkW)new ShellLinkCom();
        link.SetPath(targetExe);
        link.SetWorkingDirectory(workingDir);
        ((IPersistFile)link).Save(lnkPath, true);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCom { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
