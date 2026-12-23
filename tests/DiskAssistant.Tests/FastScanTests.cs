using DiskAssistant.Core;

internal static class FastScanTests
{
    internal static void Run(Action<bool, string> check, string sandbox)
    {
        check(typeof(ScanNode).GetProperty("AllocatedBytes") != null, "扫描结果保留独立的已分配空间统计");
        var folder = Directory.CreateDirectory(Path.Combine(sandbox, "allocation")).FullName;
        var original = Path.Combine(folder, "a.bin");
        File.WriteAllBytes(original, new byte[8192]);
        var link = Path.Combine(folder, "z-link.bin");
        check(CreateHardLink(link, original, IntPtr.Zero), "创建真实硬链接夹具");
        var tree = TreeScanner.Scan(folder, CancellationToken.None);
        check(tree.Root.Bytes == 16384 && tree.Root.FileCount == 2, "硬链接各路径保留逻辑大小和文件数");
        check(tree.Root.AllocatedBytes == tree.Root.Children.First(n => n.Name == "a.bin").AllocatedBytes && tree.Root.AllocatedBytes > 0,
            "硬链接占用按文件身份只统计一次");
        check(tree.Root.Children.Single(n => n.Name == "z-link.bin").SharedAllocation, "共享占用条目标注硬链接");
        var sparse = Path.Combine(folder, "sparse.bin");
        using (var stream = new FileStream(sparse, FileMode.Create, FileAccess.ReadWrite))
        {
            check(DeviceIoControl(stream.SafeFileHandle, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero), "创建真实稀疏文件夹具");
            stream.SetLength(64 * 1024 * 1024);
        }
        tree = TreeScanner.Scan(folder, CancellationToken.None);
        var sparseNode = tree.Root.Children.Single(n => n.Name == "sparse.bin");
        check(sparseNode.Bytes == 64 * 1024 * 1024 && sparseNode.AllocatedBytes == 0, "稀疏文件区分逻辑大小与真实分配空间");
        check(TreeScanner.Scan(folder, new CancellationToken(true)).Canceled, "优化后的扫描保留取消入口行为");
        check(typeof(ScanNode).Assembly.GetType("DiskAssistant.Core.ScanIndexStore") != null, "提供跨进程扫描索引存储");
        var database = Path.Combine(sandbox, "scan-index.sqlite3");
        var store = new ScanIndexStore(database);
        check(store.Load() == null, "首次启动无索引时可正常扫描");
        store.Save(tree, null);
        var restored = new ScanIndexStore(database).Load(folder);
        check(restored?.Result.FromCache == true && restored.Result.Root.Bytes == tree.Root.Bytes &&
            restored.Result.Root.AllocatedBytes == tree.Root.AllocatedBytes, "新存储实例恢复大小与硬链接分配统计");
        check(restored?.Result.Root.Descendants().Select(n => n.Path).Order().SequenceEqual(tree.Root.Descendants().Select(n => n.Path).Order()) == true,
            "重启恢复保留完整目录关系和所有路径");
        check(store.Load(sandbox) == null, "其他扫描根目录不能误用旧索引");
        store.Save(tree with { Canceled = true }, null);
        check(store.Load(folder)?.Result.ScannedUtc == tree.ScannedUtc, "中断扫描保留上次完成的索引");
        try { store.Save(tree with { ScannedUtc = DateTimeOffset.UtcNow.AddHours(1) }, null, new CancellationToken(true)); }
        catch (OperationCanceledException) { }
        check(store.Load(folder)?.Result.ScannedUtc == tree.ScannedUtc, "保存中断事务回滚且检查点保持一致");
        var service = new DiskScanService(store);
        File.WriteAllText(Path.Combine(folder, "new.txt"), "new file");
        File.Delete(sparse);
        File.Move(link, Path.Combine(folder, "renamed.bin"));
        var updated = service.Scan(folder, CancellationToken.None);
        check(updated.Root.FileCount == 3 && updated.Root.Bytes == 16392 &&
            updated.Root.Children.Any(n => n.Name == "renamed.bin") && updated.Root.Children.All(n => n.Name != "sparse.bin"),
            "刷新正确处理新增删除和重命名");
        var corrupt = Path.Combine(sandbox, "corrupt.sqlite3");
        File.WriteAllText(corrupt, "broken database");
        var brokenStore = new ScanIndexStore(corrupt);
        check(brokenStore.Load() == null, "损坏索引可恢复为正常扫描");
        brokenStore.Save(updated, null);
        check(brokenStore.Load()?.Result.Root.FileCount == 3, "扫描后自动重建损坏索引");
        var partial = new ScanNode(folder, true, null, []) { Skipped = 2 };
        TreeScanner.Aggregate(partial);
        store.Save(new(partial, false, TimeSpan.Zero), null);
        check(store.Load()?.Result.Root.Skipped == 2 && store.Load()?.Result.Root.AllocatedBytes == null, "保存和恢复明确保留跳过项目与未知占用");
        var native = new NtfsSnapshot(folder, "test-volume", 10, 42,
        [
            new(5, 5, ".", FileAttributes.Directory, 0, 0),
            new(20, 5, "folder", FileAttributes.Directory, 0, 4096),
            new(30, 20, "a", 0, 100, 8192),
            new(30, 5, "z", 0, 100, 8192)
        ]);
        var nativeTree = DiskScanService.FromNative(native, [], CancellationToken.None);
        check(nativeTree.Root.Bytes == 200 && nativeTree.Root.AllocatedBytes == 12288,
            "MFT 目录流分配与文件硬链接去重共同汇总");
        store.Save(nativeTree, native);
        var nativeRestored = store.Load(folder);
        check(nativeRestored?.Native?.JournalId == 10 && nativeRestored.Native.NextUsn == 42 && nativeRestored.Native.Records.Count == 4 &&
            nativeRestored.Result.Root.AllocatedBytes == 12288, "原子恢复目录流占用与原始 MFT 索引和 USN 检查点");
        bool rejectedOrphan = false;
        try { DiskScanService.FromNative(native with { Records = [native.Records[0], new(40, 99, "orphan", 0, 1000, 4096)] }, [], CancellationToken.None); }
        catch (InvalidDataException) { rejectedOrphan = true; }
        check(rejectedOrphan, "无法连接根目录的 MFT 项目触发回退，不能静默漏算");
        var emptyOrphanTree = DiskScanService.FromNative(native with { Records = [native.Records[0], new(40, 99, "empty-orphan", 0, 0, 0)] }, [], CancellationToken.None);
        check(emptyOrphanTree.Root.Bytes == 0 && emptyOrphanTree.Root.Skipped == 1,
            "已确认零逻辑零分配的孤立文件明确计入跳过项");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE snapshot SET volume='path:F:\\'";
            command.ExecuteNonQuery();
        }
        check(store.Load(folder) == null, "卷身份不匹配时拒绝旧索引");
        store.Save(nativeTree, native);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE nodes SET parent=999 WHERE ordinal=1";
            command.ExecuteNonQuery();
        }
        check(store.Load(folder) == null, "损坏的索引目录关系被拒绝并允许重新扫描");
        var caseLinks = native with { Records = [native.Records[0], new(30, 5, "A", 0, 100, 8192), new(30, 5, "a", 0, 100, 8192)] };
        var caseTree = DiskScanService.FromNative(caseLinks, [], CancellationToken.None);
        store.Save(caseTree, caseLinks);
        check(store.Load(folder)?.Result.Root.AllocatedBytes == 8192, "区分大小写的硬链接在恢复后保持唯一分配空间");

        // 切盘性能优化专项测试：IsDirectChildPath / AggregateFromCache / 懒计算 Composition / IsCleanableCachePath
        check(ScanIndexStore.IsDirectChildPath(@"C:\Users".AsSpan(), @"C:\".AsSpan(), out var childName) && childName.SequenceEqual("Users"),
            "IsDirectChildPath 正确匹配盘符根直接子目录");
        check(ScanIndexStore.IsDirectChildPath(@"F:\Games\DCS\bin".AsSpan(), @"F:\Games\DCS".AsSpan(), out var nestedName) && nestedName.SequenceEqual("bin"),
            "IsDirectChildPath 正确匹配多级直接子项");
        check(!ScanIndexStore.IsDirectChildPath(@"F:\Games\DCS\bin\app.exe".AsSpan(), @"F:\Games\DCS".AsSpan(), out _),
            "IsDirectChildPath 拒绝跨级孙路径");
        check(!ScanIndexStore.IsDirectChildPath(@"F:\Games2\DCS".AsSpan(), @"F:\Games".AsSpan(), out _),
            "IsDirectChildPath 拒绝目录名前缀碰撞");
        check(!ScanIndexStore.IsDirectChildPath(@"F:\Games\..".AsSpan(), @"F:\Games".AsSpan(), out _),
            "IsDirectChildPath 拒绝父目录跳转");

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        check(FileAnalyzer.IsCleanableCachePath(Path.Combine(localAppData, "NVIDIA", "DXCache", "shader.nvph")),
            "IsCleanableCachePath 命中已知 NVIDIA DXCache 缓存");
        check(!FileAnalyzer.IsCleanableCachePath(Path.Combine(sandbox, "personal", "notes.txt")),
            "IsCleanableCachePath 排除普通个人文件");

        var compDir = Directory.CreateDirectory(Path.Combine(sandbox, "lazy-comp")).FullName;
        var compSub = Directory.CreateDirectory(Path.Combine(compDir, "sub")).FullName;
        var modelFile = Path.Combine(compSub, "a.gguf");
        var txtFile = Path.Combine(compDir, "b.txt");
        File.WriteAllBytes(modelFile, new byte[8000]);
        File.WriteAllBytes(txtFile, new byte[2000]);
        var compScan = TreeScanner.Scan(compDir, CancellationToken.None);
        var compStore = new ScanIndexStore(Path.Combine(sandbox, "lazy-comp.sqlite3"));
        compStore.Save(compScan, null);
        var compLoaded = compStore.Load(compDir, includeNative: false)!;
        check(compLoaded.Result.Root.Bytes == compScan.Root.Bytes &&
              compLoaded.Result.Root.FileCount == compScan.Root.FileCount &&
              compLoaded.Result.Root.AllocatedBytes == compScan.Root.AllocatedBytes,
            "AggregateFromCache 与 TreeScanner.Aggregate 汇总字节/文件数/分配空间完全一致");
        check(compLoaded.Result.Root.Purpose.Contains("AI 模型") && compLoaded.Result.Root.Assessment.Evidence.Contains("80%"),
            "懒加载 Composition 在首次访问时正确计算目录构成");
        var loadedModelNode = compLoaded.Result.Root.Descendants().Single(n => n.Name == "a.gguf");
        File.Delete(modelFile);
        check(compLoaded.Result.Root.RemoveChildAndRecalculate(loadedModelNode), "删除子文件后触发链式重算");
        check(compLoaded.Result.Root.Bytes == 2000 && !compLoaded.Result.Root.Purpose.Contains("AI 模型"),
            "删除子文件后懒加载 Composition 正确失效并重算");

        // 第二阶段：.preview 轻量 3 层预览快照测试
        var previewDb = Path.Combine(sandbox, "preview-test.sqlite3");
        var previewFile = previewDb + ".preview";
        var previewStore = new ScanIndexStore(previewDb);
        previewStore.Save(compScan, null);
        check(File.Exists(previewFile), "Save 后自动生成 .preview 轻量快照文件");
        var previewLoaded = previewStore.LoadPreview(compDir);
        check(previewLoaded != null && previewLoaded.Result.IsPreview &&
              previewLoaded.Result.Root.Bytes == compScan.Root.Bytes &&
              previewLoaded.Result.Root.FileCount == compScan.Root.FileCount &&
              previewLoaded.Result.Root.Children.Count == compScan.Root.Children.Count,
            "LoadPreview 返回 IsPreview=true 且精确保留总大小、文件数与顶层结构");
        var previewSub = previewLoaded!.Result.Root.Children.Single(n => n.Name == "sub");
        check(previewSub.Purpose.Contains("AI 模型"),
            "LoadPreview 无损还原第 1 层目录 Composition 说明");

        var previewService = new DiskScanService(previewStore);
        var fromService = previewService.TryLoadPreview(compDir);
        check(fromService != null && fromService.IsPreview, "DiskScanService.TryLoadPreview 冷态返回预览结果");
        var fullFromService = previewService.TryLoadCached(compDir, token: CancellationToken.None);
        check(fullFromService != null && !fullFromService.IsPreview, "TryLoadCached 加载完整树后 IsPreview=false");
        var cachedDirect = previewService.TryLoadPreview(compDir);
        check(cachedDirect != null && !cachedDirect.IsPreview, "同卷完整树已在内存时 TryLoadPreview 直接返回完整结果");

        // 模拟底层 sqlite3 被修改，验证预览快照严格失效
        File.SetLastWriteTimeUtc(previewDb, File.GetLastWriteTimeUtc(previewDb).AddSeconds(5));
        check(previewStore.LoadPreview(compDir) == null, "底层 .sqlite3 时间戳变化时拒绝过期 .preview");
        // 清理测试
        check(ScanIndexStore.ClearIndex(previewDb) && !File.Exists(previewFile), "ClearIndex 自动清理对应 .preview 副文件");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string target, IntPtr security);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint control, IntPtr input, int inputSize, IntPtr output, int outputSize, out int bytes, IntPtr overlapped);
}
