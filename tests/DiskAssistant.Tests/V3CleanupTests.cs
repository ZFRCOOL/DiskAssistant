using System.Runtime.InteropServices;
using DiskAssistant.Core;

namespace DiskAssistant.Tests;

internal static class V3CleanupTests
{
    public static void Run(Action<bool, string> check, string sandbox)
    {
        RunSafetyAndAnalyzerTests(check);
        RunDirectoryIndexTests(check, sandbox);
        RunInPlaceTreeRecalculationTests(check, sandbox);
        RunCategoryAndDuplicateTests(check, sandbox);
        RunHogScannerAndSnapshotTests(check, sandbox);
        RunEnvDetectorTests(check, sandbox);
    }

    private static void RunSafetyAndAnalyzerTests(Action<bool, string> check)
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        check(!SafetyGuard.CanMigrateSource(Path.Combine(roamingApp, "Microsoft")).Allowed,
            "SafetyGuard.CanMigrateSource 禁止整目录搬家 Roaming\\Microsoft");
        check(!SafetyGuard.CanMigrateSource(Path.Combine(localApp, "Microsoft")).Allowed,
            "SafetyGuard.CanMigrateSource 禁止整目录搬家 Local\\Microsoft");
        check(!SafetyGuard.CanMigrateSource(Path.Combine(localApp, "Temp")).Allowed,
            "SafetyGuard.CanMigrateSource 禁止整目录搬家 Local\\Temp");

        check(FileAnalyzer.Analyze(Path.Combine(localApp, "Google", "GoogleUpdater", "crx_cache", "a.crx"), false).Verdict == "可清理缓存",
            "识别 GoogleUpdater\\crx_cache 为可清理缓存");
        check(FileAnalyzer.Analyze(Path.Combine(localApp, "electron", "Cache", "v.zip"), false).Verdict == "可清理缓存",
            "识别 electron\\Cache 为可清理缓存");
        check(FileAnalyzer.Analyze(Path.Combine(roamingApp, "openscreen", "GPUCache", "data_0"), false).Verdict == "可清理缓存",
            "识别 Openscreen GPUCache 为可清理缓存");
        check(FileAnalyzer.Analyze(Path.Combine(roamingApp, "openscreen", "recordings", "demo.mp4"), false).Purpose.Contains("Openscreen"),
            "识别 Openscreen 录屏原片数据与内核缓存区分处理");
        check(FileAnalyzer.Analyze(Path.Combine(roamingApp, "Recordly", "recordings", "a.mp4"), false).Purpose.Contains("Recordly"),
            "识别 Recordly 录屏数据");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        check(FileAnalyzer.Analyze(Path.Combine(profile, "AppData", "ACLOS", "aclos-highlight", "kill.mp4"), false).Purpose.Contains("ACLOS"),
            "识别 ACLOS 游戏高光录屏");
    }

    private static void RunDirectoryIndexTests(Action<bool, string> check, string sandbox)
    {
        check(Path.GetFileName(AppSettings.ResolveIndexPathForRootInDirectory(sandbox, @"C:\")) == "scan-index-C.sqlite3",
            "按盘符生成独立索引文件名 scan-index-C.sqlite3");
        check(Path.GetFileName(AppSettings.ResolveIndexPathForRootInDirectory(sandbox, @"E:\")) == "scan-index-E.sqlite3",
            "按盘符生成独立索引文件名 scan-index-E.sqlite3");

        var idxDir = Directory.CreateDirectory(Path.Combine(sandbox, "multi-idx")).FullName;
        var targetDir = Directory.CreateDirectory(Path.Combine(sandbox, "multi-idx-relocated")).FullName;
        var sampleFolder = Directory.CreateDirectory(Path.Combine(sandbox, "idx-folder-a")).FullName;
        File.WriteAllText(Path.Combine(sampleFolder, "hello.txt"), "abcde");

        var scan = TreeScanner.Scan(sampleFolder, CancellationToken.None);
        var dirStore = ScanIndexStore.ForDirectory(() => idxDir);
        dirStore.Save(scan, null, CancellationToken.None);

        var savedDb = AppSettings.ResolveIndexPathForRootInDirectory(idxDir, sampleFolder);
        check(File.Exists(savedDb) && ScanIndexStore.GetAllIndexSizeBytes(idxDir) > 0,
            "目录级 ScanIndexStore 保存对应索引文件并正确统计总占用");

        var service = new DiskScanService(dirStore);
        var cached = service.TryLoadCached(sampleFolder);
        check(cached != null && cached.Root.Bytes == 5,
            "DiskScanService.TryLoadCached 秒级恢复已扫描目录缓存");

        // Verify legacy single-file fallback in directory mode
        var legacyFolder = Directory.CreateDirectory(Path.Combine(sandbox, "idx-legacy")).FullName;
        File.WriteAllText(Path.Combine(legacyFolder, "old.txt"), "1234567");
        var legacyScan = TreeScanner.Scan(legacyFolder, CancellationToken.None);
        var legacyIdxDir = Directory.CreateDirectory(Path.Combine(sandbox, "legacy-idx-dir")).FullName;
        new ScanIndexStore(Path.Combine(legacyIdxDir, "scan-index.sqlite3")).Save(legacyScan, null);
        var legacyCompatStore = ScanIndexStore.ForDirectory(() => legacyIdxDir);
        var compatLoaded = legacyCompatStore.Load(legacyFolder);
        check(compatLoaded != null && compatLoaded.Result.Root.Bytes == 7,
            "目录模式兼容读取旧版 scan-index.sqlite3 缓存文件");

        ScanIndexStore.RelocateAllIndexes(idxDir, targetDir);
        check(ScanIndexStore.GetAllIndexSizeBytes(idxDir) == 0 && ScanIndexStore.GetAllIndexSizeBytes(targetDir) > 0,
            "RelocateAllIndexes 完整迁出全部索引文件且原目录零残留");
        check(ScanIndexStore.ClearAllIndexes(targetDir) >= 1 && ScanIndexStore.GetAllIndexSizeBytes(targetDir) == 0,
            "ClearAllIndexes 清空目录内全部索引文件");
    }

    private static void RunInPlaceTreeRecalculationTests(Action<bool, string> check, string sandbox)
    {
        var treeDir = Directory.CreateDirectory(Path.Combine(sandbox, "inplace-tree")).FullName;
        var subDir = Directory.CreateDirectory(Path.Combine(treeDir, "migratable-sub")).FullName;
        var outerDir = Directory.CreateDirectory(Path.Combine(sandbox, "inplace-outer")).FullName;
        File.WriteAllBytes(Path.Combine(subDir, "sub.bin"), new byte[4096]);
        var aFile = Path.Combine(treeDir, "a.bin");
        var zFile = Path.Combine(treeDir, "z-link.bin");
        File.WriteAllBytes(aFile, new byte[8192]);
        check(CreateHardLink(zFile, aFile, IntPtr.Zero), "创建原地重算硬链接夹具");

        var scan = TreeScanner.Scan(treeDir, CancellationToken.None);
        scan.Root.Skipped = 3;
        TreeScanner.Aggregate(scan.Root);
        TreeScanner.Aggregate(scan.Root);
        check(scan.Root.Skipped == 3, "TreeScanner.Aggregate 幂等重复调用不翻倍 Skipped");

        var nodeA = scan.Root.Children.Single(n => n.Name == "a.bin");
        var nodeZ = scan.Root.Children.Single(n => n.Name == "z-link.bin");
        check(nodeZ.SharedAllocation && nodeZ.AllocatedBytes == 0, "初始聚合时 z-link.bin 标记为共享分配");

        File.Delete(aFile);
        check(scan.Root.RemoveChildAndRecalculate(nodeA), "原地移除已删文件节点成功");
        check(scan.Root.FileCount == 2 && scan.Root.Bytes == 12288 && !nodeZ.SharedAllocation && nodeZ.AllocatedBytes > 0,
            "原地移除主硬链接后字节数精准扣减且剩余硬链接接管实际分配空间");

        var subNode = scan.Root.Children.Single(n => n.Name == "migratable-sub");
        check(scan.Root.ConvertToLinkAndRecalculate(subNode, outerDir), "原地转换目录节点为联接成功");
        check(subNode.LinkTarget == outerDir && subNode.Bytes == 0 && subNode.FileCount == 0 && scan.Root.Bytes == 8192 && scan.Root.FileCount == 1,
            "原地转为联接后文件夹清零且父目录体积精准重算");
    }

    private static void RunCategoryAndDuplicateTests(Action<bool, string> check, string sandbox)
    {
        var catDir = Directory.CreateDirectory(Path.Combine(sandbox, "cat-root")).FullName;
        var video = Path.Combine(catDir, "record.mp4");
        var installer = Path.Combine(catDir, "setup.exe");
        var model = Path.Combine(catDir, "weights.gguf");
        var oldBig = Path.Combine(catDir, "old.dat");

        File.WriteAllBytes(video, new byte[2048]);
        File.WriteAllBytes(installer, new byte[2048]);
        File.WriteAllBytes(model, new byte[4096]);
        File.WriteAllBytes(oldBig, new byte[4096]);
        File.SetLastWriteTimeUtc(oldBig, DateTime.UtcNow.AddDays(-60));

        // Real duplicate pair (512 KB)
        var dupPayload = new byte[512 * 1024];
        Random.Shared.NextBytes(dupPayload);
        var dup1 = Path.Combine(catDir, "dup-keep.bin");
        var subDupDir = Directory.CreateDirectory(Path.Combine(catDir, "nested")).FullName;
        var dup2 = Path.Combine(subDupDir, "dup-copy.bin");
        File.WriteAllBytes(dup1, dupPayload);
        File.WriteAllBytes(dup2, dupPayload);

        // False duplicate pair: identical head/mid/tail 64KB chunks, differs at 96KB (caught by Stage 3 full SHA-256)
        var fakeBase = new byte[512 * 1024];
        Array.Fill(fakeBase, (byte)0x5A);
        var fake1Payload = (byte[])fakeBase.Clone();
        var fake2Payload = (byte[])fakeBase.Clone();
        fake1Payload[96 * 1024] = 0x11;
        fake2Payload[96 * 1024] = 0x22;
        File.WriteAllBytes(Path.Combine(catDir, "fake-1.bin"), fake1Payload);
        File.WriteAllBytes(Path.Combine(catDir, "fake-2.bin"), fake2Payload);

        // Hardlink pair must NOT be reported as reclaimable duplicates
        var hlOriginal = Path.Combine(catDir, "hl-orig.bin");
        var hlCopy = Path.Combine(catDir, "hl-link.bin");
        File.WriteAllBytes(hlOriginal, new byte[128 * 1024]);
        CreateHardLink(hlCopy, hlOriginal, IntPtr.Zero);

        var tree = TreeScanner.Scan(catDir, CancellationToken.None);
        var videos = DiskCategoryAnalyzer.Filter(tree.Root, DiskFilterKind.Videos, CancellationToken.None);
        check(videos.Count == 1 && videos[0].Node.Path == video, "视频录屏筛选准确命中 .mp4");

        var installers = DiskCategoryAnalyzer.Filter(tree.Root, DiskFilterKind.Installers, CancellationToken.None, minInstallerBytes: 1024);
        check(installers.Count == 1 && installers[0].Node.Path == installer, "安装包筛选按大小门槛命中 .exe");

        var models = DiskCategoryAnalyzer.Filter(tree.Root, DiskFilterKind.AiModels, CancellationToken.None, minModelBytes: 1024);
        check(models.Count == 1 && models[0].Node.Path == model, "AI 模型筛选准确命中 .gguf");

        var recent = DiskCategoryAnalyzer.Filter(tree.Root, DiskFilterKind.RecentLarge, CancellationToken.None, recentDays: 30, minRecentBytes: 3000);
        check(recent.Any(r => r.Node.Path == model) && !recent.Any(r => r.Node.Path == oldBig),
            "近期大文件筛选保留近 30 天大文件并排除 60 天前文件");

        var groups = DiskCategoryAnalyzer.FindDuplicates(tree.Root, CancellationToken.None, minBytes: 64 * 1024);
        check(groups.Count == 1 && groups[0].Files.Count == 2 &&
              groups[0].Files[0].Path == dup1 && groups[0].Files[1].Path == dup2,
            "重复大文件精确分组并排除同首尾不同中间字节伪重复与硬链接");

        var flat = DiskCategoryAnalyzer.FlattenDuplicates(groups);
        check(flat.Count == 2 && flat[0].IsPrimaryDuplicate && !flat[1].IsPrimaryDuplicate,
            "重复大文件展开列表标记浅层路径为建议保留、另一份为重复副本");

        check(DiskCategoryAnalyzer.CountRemainingDiskCopies(groups[0], dup2) == 1,
            "删除副本前检测到磁盘仍存 1 份原件");
        File.Delete(dup1);
        check(DiskCategoryAnalyzer.CountRemainingDiskCopies(groups[0], dup2) == 0,
            "只剩最后 1 份时实时检出剩余 0 份以触发安全拦截");
    }

    private static void RunHogScannerAndSnapshotTests(Action<bool, string> check, string sandbox)
    {
        var simRoot = Directory.CreateDirectory(Path.Combine(sandbox, "sim-appdata")).FullName;
        var msDir = Directory.CreateDirectory(Path.Combine(simRoot, "Microsoft")).FullName;
        File.WriteAllBytes(Path.Combine(msDir, "sys.dat"), new byte[8192]);

        var vendorDir = Directory.CreateDirectory(Path.Combine(simRoot, "Tencent", "BigRecorder")).FullName;
        File.WriteAllBytes(Path.Combine(vendorDir, "clip.mp4"), new byte[4096]);

        var unknownHog = Directory.CreateDirectory(Path.Combine(simRoot, "CustomScreenCap")).FullName;
        File.WriteAllBytes(Path.Combine(unknownHog, "raw.mp4"), new byte[4096]);

        var knownAlready = Directory.CreateDirectory(Path.Combine(simRoot, "KnownRecorder")).FullName;
        File.WriteAllBytes(Path.Combine(knownAlready, "a.mp4"), new byte[4096]);
        var knownItems = new[]
        {
            new FolderGuardItem(new("known-rec", "录屏", "Known", knownAlready, @"links\Known", [], ""), FolderGuardStatus.OnSystemDrive, @"F:\DiskGuard\links\Known")
        };

        var snapPath = Path.Combine(sandbox, "hog-snap.json");
        var snapStore = new HogSnapshotStore(snapPath);
        var discovered = CDriveHogScanner.DiscoverAutoHogs(
            @"F:\DiskGuard",
            knownItems,
            snapStore,
            CancellationToken.None,
            minUnknownBytes: 1024,
            customRoots: [simRoot],
            skipSafetyCheckForTest: true);

        check(!discovered.Any(d => d.SourcePath.Equals(msDir, StringComparison.OrdinalIgnoreCase)),
            "自动发现排除 Microsoft 受保护容器目录");
        check(!discovered.Any(d => d.SourcePath.Equals(knownAlready, StringComparison.OrdinalIgnoreCase)),
            "自动发现不与已知清单重复列出相同路径");
        check(discovered.Any(d => d.SourcePath.Equals(vendorDir, StringComparison.OrdinalIgnoreCase)) &&
              discovered.Any(d => d.SourcePath.Equals(unknownHog, StringComparison.OrdinalIgnoreCase)),
            "自动发现下钻 Tencent 多软件目录并检出未知录屏大户");

        // Test 24h growth baseline logic
        var t0 = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var map = new Dictionary<string, HogSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        var trackDir = Path.Combine(sandbox, "tracked-hog");
        check(HogSnapshotStore.Observe(map, trackDir, 100_000_000, t0) == 0, "首次观测基准涨势为 0");
        check(HogSnapshotStore.Observe(map, trackDir, 160_000_000, t0.AddHours(2)) == 60_000_000,
            "2 小时后检测到涨势 +60MB");
        check(HogSnapshotStore.Observe(map, trackDir, 160_000_000, t0.AddHours(3)) == 60_000_000,
            "24 小时内重复刷新仍保留涨势提示而不被清零");
        check(HogSnapshotStore.Observe(map, trackDir, 200_000_000, t0.AddHours(25)) == 100_000_000,
            "超过 24 小时后报告相对旧基准累计涨幅并滚动推进基准");
        check(HogSnapshotStore.Observe(map, trackDir, 200_000_000, t0.AddHours(26)) == 40_000_000,
            "新基准窗口内反映相对前次记录的增量");
    }

    private static void RunEnvDetectorTests(Action<bool, string> check, string sandbox)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var service = new EnvGuardService(
            name => env.TryGetValue(name, out var v) ? v : null,
            (name, v) => { if (v == null) env.Remove(name); else env[name] = v; },
            @"C:\",
            rule => rule.Id == "pip-cache");

        var items = service.InspectAll(Path.Combine(sandbox, "Guard"));
        check(items.Single(i => i.Rule.Id == "pip-cache").IsDetectedLocally,
            "toolDetector 返回 true 时标为本机已检测工具");
        check(!items.Single(i => i.Rule.Id == "cargo-home").IsDetectedLocally,
            "toolDetector 返回 false 且未设置变量时标为未检测到");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string target, IntPtr security);
}
