using DiskAssistant.Core;

namespace DiskAssistant.Tests;

internal static class M1GuardTests
{
    public static void Run(Action<bool, string> check, string sandbox)
    {
        RunSafetyGuardTests(check, sandbox);
        RunEnvGuardTests(check, sandbox);
        RunPerFileCacheTests(check, sandbox);
        RunAppSettingsAndIndexTests(check, sandbox);
        RunRecycleBinTests(check, sandbox);
    }

    private static void RunSafetyGuardTests(Action<bool, string> check, string sandbox)
    {
        check(!SafetyGuard.CanRecycle(null).Allowed, "SafetyGuard 拒绝空路径");
        check(!SafetyGuard.CanRecycle("relative.txt").Allowed, "SafetyGuard 拒绝相对路径");
        check(!SafetyGuard.CanRecycle(@"\\server\share\file.txt").Allowed, "SafetyGuard 拒绝网络 UNC 路径");
        check(!SafetyGuard.CanRecycle(@"C:\").Allowed, "SafetyGuard 禁止删除磁盘根目录");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).Allowed, "SafetyGuard 禁止删除 Windows 目录");
        check(!SafetyGuard.CanRecycle(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe")).Allowed, "SafetyGuard 禁止删除系统目录内文件");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)).Allowed, "SafetyGuard 禁止删除 Program Files");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)).Allowed, "SafetyGuard 禁止删除 Program Files (x86)");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Allowed, "SafetyGuard 禁止删除用户根目录");
        var appDataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData");
        check(!SafetyGuard.CanRecycle(appDataRoot).Allowed, "SafetyGuard 禁止删除 AppData 根目录");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).Allowed, "SafetyGuard 禁止删除 LocalAppData 根目录");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)).Allowed, "SafetyGuard 禁止删除 Roaming AppData 根目录");
        check(!SafetyGuard.CanRecycle(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)).Allowed, "SafetyGuard 禁止删除 ProgramData 根目录");
        if (Directory.Exists(OperationLog.DataDirectory))
            check(!SafetyGuard.CanRecycle(OperationLog.DataDirectory).Allowed, "SafetyGuard 禁止删除工具自身数据目录");

        var junction = Path.Combine(Environment.CurrentDirectory, ".test-data", "link-root", "junction");
        check(!SafetyGuard.CanRecycle(junction).Allowed, "SafetyGuard 拒绝直接回收目录联接");
        check(!SafetyGuard.CanRecycle(Path.Combine(junction, "precious.txt")).Allowed, "SafetyGuard 拒绝回收目录联接内部文件");

        var normalDir = Directory.CreateDirectory(Path.Combine(sandbox, "recyclable-dir")).FullName;
        var normalFile = Path.Combine(normalDir, "sample.txt");
        File.WriteAllText(normalFile, "safe to recycle");
        check(SafetyGuard.CanRecycle(normalFile).Allowed, "SafetyGuard 允许普通用户文件移入回收站");
        check(SafetyGuard.CanRecycle(normalDir).Allowed, "SafetyGuard 允许普通用户子目录移入回收站");
    }

    private static void RunEnvGuardTests(Action<bool, string> check, string sandbox)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OLLAMA_MODELS"] = @"F:\OllamaModels",
            ["PIP_CACHE_DIR"] = @"C:\Users\DemoUser\AppData\Local\pip\Cache"
        };
        var guardRoot = Path.Combine(sandbox, "DiskGuard");
        var recovery = new RecoveryStore(Path.Combine(sandbox, "recovery"));
        var service = new EnvGuardService(
            name => env.TryGetValue(name, out var value) ? value : null,
            (name, value) => { if (value == null) env.Remove(name); else env[name] = value; },
            @"C:\");

        var items = service.InspectAll(guardRoot);
        check(items.Count == 11, "EnvGuardService 内置 11 条 Windows 实效环境变量规则");
        check(!items.Any(i => i.VariableName == "XDG_CACHE_HOME"), "EnvGuardService 不包含 Windows 下不生效的 XDG_CACHE_HOME");

        var ollama = items.Single(i => i.VariableName == "OLLAMA_MODELS");
        check(ollama.Status == EnvGuardStatus.AlreadyOnOtherDrive && !ollama.CanSelect && !ollama.IsSelected,
            "已外置的非系统盘环境变量保留原配置且禁止覆写");

        var pip = items.Single(i => i.VariableName == "PIP_CACHE_DIR");
        check(pip.Status == EnvGuardStatus.PointsToSystemDrive && pip.CanSelect && pip.IsSelected,
            "指向 C 盘的环境变量识别为待外置");

        var hf = items.Single(i => i.VariableName == "HF_HOME");
        check(hf.Status == EnvGuardStatus.Unset && hf.CanSelect && hf.IsSelected,
            "未设置的环境变量识别为默认落 C 盘");

        var result = service.Apply([ollama, pip, hf], guardRoot, recovery);
        check(result.Applied == 2 && result.Skipped == 0, "EnvGuardService 应用选中规则且跳过已外置项");
        check(env["OLLAMA_MODELS"] == @"F:\OllamaModels", "EnvGuardService 未覆盖用户已外置的 OLLAMA_MODELS");
        check(env["PIP_CACHE_DIR"] == Path.Combine(guardRoot, "env", "pip-cache") && Directory.Exists(env["PIP_CACHE_DIR"]!),
            "EnvGuardService 写入新路径并创建目标目录");
        check(env["HF_HOME"] == Path.Combine(guardRoot, "env", "huggingface"), "EnvGuardService 正确外置原未设置变量");

        var backups = recovery.ListEnvBackups();
        check(backups.Count == 2, "EnvGuardService 保存两条环境变量备份记录");
        foreach (var backup in backups)
            service.Rollback(backup, recovery);

        check(env["PIP_CACHE_DIR"] == @"C:\Users\DemoUser\AppData\Local\pip\Cache", "回滚恢复原指向 C 盘的环境变量值");
        check(!env.ContainsKey("HF_HOME"), "回滚删除原未设置的新增环境变量");
        check(recovery.ListEnvBackups().Count == 0, "回滚后清理对应恢复记录");

        bool rejectedSystemDrive = false;
        try { service.Apply([hf], @"C:\DiskGuard", recovery); }
        catch (InvalidOperationException) { rejectedSystemDrive = true; }
        check(rejectedSystemDrive, "EnvGuardService 拒绝将外置总目录设在系统盘");
    }

    private static void RunPerFileCacheTests(Action<bool, string> check, string sandbox)
    {
        var cacheRoot = Directory.CreateDirectory(Path.Combine(sandbox, "per-file-cache")).FullName;
        var nestedDir = Directory.CreateDirectory(Path.Combine(cacheRoot, "sub")).FullName;
        var lockedFile = Path.Combine(cacheRoot, "locked.bin");
        var unlockedFile = Path.Combine(cacheRoot, "unlocked.bin");
        var nestedFile = Path.Combine(nestedDir, "nested.bin");
        File.WriteAllText(lockedFile, "busy");
        File.WriteAllText(unlockedFile, "free1");
        File.WriteAllText(nestedFile, "free2");

        var rule = new CacheRule("per-file", "单文件跳过测试", cacheRoot, "explorer", "test") { SkipWholeRuleIfRunning = false };
        var service = new CacheService();
        using (var lockHandle = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var scanned = service.Scan(rule, CancellationToken.None);
            check(scanned.Files.Count == 2 && !scanned.Files.Any(f => f.Path == lockedFile) && scanned.Files.Any(f => f.Path == nestedFile),
                "单文件被占用时不中断同目录及子目录缓存扫描");
            var cleaned = service.Clean([scanned], CancellationToken.None);
            check(cleaned.Deleted == 2 && File.Exists(lockedFile) && !File.Exists(unlockedFile) && !File.Exists(nestedFile),
                "SkipWholeRuleIfRunning=false 时清理未占用文件并保留占用文件");
        }
        check(CacheService.Discover().ToArray().SequenceEqual(CacheService.Discover().ToArray()),
            "更新 SkipWholeRuleIfRunning 后 CacheService.Discover 仍保持记录相等性");
    }

    private static void RunAppSettingsAndIndexTests(Action<bool, string> check, string sandbox)
    {
        var settingsFile = Path.Combine(sandbox, "settings.json");
        var customDir = Path.Combine(sandbox, "custom-index-dir");
        var settings = new DiskAssistantSettings(Path.Combine(sandbox, "GuardRoot"), customDir, "Dark");
        AppSettings.Save(settings, settingsFile);
        var loaded = AppSettings.Load(settingsFile);
        check(loaded.GuardRoot == settings.GuardRoot && loaded.CustomIndexDirectory == customDir && loaded.Theme == "Dark", "AppSettings 持久化与主题读取正确");

        var legacySettingsFile = Path.Combine(sandbox, "legacy-settings.json");
        File.WriteAllText(legacySettingsFile, "{\"GuardRoot\":\"E:\\\\DiskGuard\"}");
        var legacyLoaded = AppSettings.Load(legacySettingsFile);
        check(legacyLoaded.Theme == "Light", "旧版缺失 Theme 字段的 settings.json 默认回退 Light");
        check(AppSettings.ResolveIndexPath(settingsFile) == Path.Combine(Path.GetFullPath(customDir), "scan-index.sqlite3"),
            "AppSettings 正确解析自定义索引路径");

        var sampleRoot = Directory.CreateDirectory(Path.Combine(sandbox, "index-sample")).FullName;
        File.WriteAllText(Path.Combine(sampleRoot, "data.txt"), "hello index");
        var scan = TreeScanner.Scan(sampleRoot, CancellationToken.None);

        var sourceDb = Path.Combine(sandbox, "old-index", "scan-index.sqlite3");
        new ScanIndexStore(sourceDb).Save(scan, null, CancellationToken.None);
        check(ScanIndexStore.GetIndexSizeBytes(sourceDb) > 0, "旧索引写入后可读取字节大小");

        var relocatedDb = ScanIndexStore.RelocateIndex(sourceDb, customDir);
        check(!File.Exists(sourceDb) && File.Exists(relocatedDb), "RelocateIndex 将索引迁到新目录并删除原文件");
        var restored = new ScanIndexStore(() => AppSettings.ResolveIndexPath(settingsFile)).Load(sampleRoot);
        check(restored != null && restored.Result.Root.Bytes == 11, "迁出后的扫描索引可正常加载恢复");

        check(ScanIndexStore.ClearIndex(relocatedDb) && !File.Exists(relocatedDb) && ScanIndexStore.GetIndexSizeBytes(relocatedDb) == 0,
            "ClearIndex 清空索引文件成功");
    }

    private static void RunRecycleBinTests(Action<bool, string> check, string sandbox)
    {
        bool refusedSystem = false;
        try { RecycleBinService.MoveToRecycleBin(Environment.GetFolderPath(Environment.SpecialFolder.Windows)); }
        catch (InvalidOperationException) { refusedSystem = true; }
        check(refusedSystem, "RecycleBinService 拒绝将系统目录移入回收站");

        var junction = Path.Combine(Environment.CurrentDirectory, ".test-data", "link-root", "junction");
        bool refusedJunction = false;
        try { RecycleBinService.MoveToRecycleBin(junction); }
        catch (InvalidOperationException) { refusedJunction = true; }
        check(refusedJunction, "RecycleBinService 拒绝将目录联接移入回收站");

        var sample = Path.Combine(sandbox, "com-binding-check.txt");
        File.WriteAllText(sample, "com-check");
        RecycleBinService.VerifyComBinding(sample);
        check(File.Exists(sample), "IFileOperation COM 绑定与 STA 排队验证通过且不触碰真实回收站");
    }
}
