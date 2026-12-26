using DiskAssistant.Core;
using Microsoft.Win32;
using System.Text.Json;

if (args.Length == 3 && args[0] == "--compare-scans")
{
    ScanBenchmarks.Run(args[1], args[2]);
    return 0;
}

if (args.Length >= 2 && args[0] == "--scan-benchmark")
{
    var benchmark = TreeScanner.Scan(args[1], CancellationToken.None);
    Console.WriteLine($"Files={benchmark.Root.FileCount} Bytes={benchmark.Root.Bytes} Skipped={benchmark.Root.Skipped} Seconds={benchmark.Elapsed.TotalSeconds:F3}");
    return 0;
}

if (args.Length == 3 && args[0] == "--assessment-report")
{
    using var reportCancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var scan = TreeScanner.Scan(args[1], reportCancellation.Token, applications: AppInventory.Read());
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[2]))!);
    File.WriteAllText(args[2], InspectionReport.Create(scan, CancellationToken.None));
    Console.WriteLine($"Report saved. Files={scan.Root.FileCount}, Skipped={scan.Root.Skipped}, Canceled={scan.Canceled}");
    return 0;
}

if (args.Length == 3 && args[0] == "--uninstall-fixture")
{
    var prefix = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskAssistantTest_";
    if (!args[1].StartsWith(prefix, StringComparison.Ordinal) || args[1][prefix.Length..].Contains('\\')) return 9;
    var code = int.Parse(args[2]);
    if (code is 0 or 3010) Registry.CurrentUser.DeleteSubKeyTree(args[1], false);
    return code;
}

if (args.Length == 2 && args[0] == "--spawn-child-fixture")
{
    var exe = Path.ChangeExtension(System.Reflection.Assembly.GetExecutingAssembly().Location, ".exe");
    var childPsi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
    childPsi.ArgumentList.Add("--child-worker-fixture");
    childPsi.ArgumentList.Add(args[1]);
    System.Diagnostics.Process.Start(childPsi);
    return 0;
}

if (args.Length == 2 && args[0] == "--child-worker-fixture")
{
    Thread.Sleep(350);
    File.WriteAllText(args[1], "child-finished");
    return 0;
}

var sandbox = Path.Combine(Environment.CurrentDirectory, ".test-data", "runs", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
var root = Directory.CreateDirectory(Path.Combine(sandbox, "Cache")).FullName;
var good = Path.Combine(root, "page.bin");
File.WriteAllText(good, "cached content");
var personal = Path.Combine(sandbox, "precious.txt");
File.WriteAllText(personal, "personal content");
int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL " + name);
    passed++;
    Console.WriteLine("PASS " + name);
}
Check(!PathGuard.IsAllowedFile(personal, root), "拒绝允许目录外的个人文件");
Check(!PathGuard.IsAllowedFile(root, root), "拒绝删除缓存根目录");
Check(!PathGuard.IsAllowedFile(Path.Combine(root, "..", "precious.txt"), root), "拒绝父目录跳转");
Check(!PathGuard.IsAllowedFile("relative.txt", root), "拒绝相对路径");
Check(!PathGuard.IsAllowedFile(good, Path.GetPathRoot(root)!), "拒绝以整盘作为允许范围");
Check(PathGuard.IsAllowedFile(good, root), "允许精确缓存目录内的普通文件");
Check(!PathGuard.IsAllowedFile(Path.Combine(root + "-other", "a.bin"), root), "目录名前缀不能越过边界");
var cache = new CacheService();
var rule = new CacheRule("test", "测试缓存", root, "DiskAssistant-no-process", "测试");
var plan = cache.Scan(rule, CancellationToken.None);
Check(plan.Files.Count == 1, "扫描只列出缓存目标");
File.AppendAllText(good, "changed after scan");
var changed = cache.Clean([plan], CancellationToken.None);
Check(changed.Deleted == 0 && changed.Skipped == 1 && File.Exists(good), "检查后变化的文件必须保留");
var fresh = cache.Scan(rule, CancellationToken.None);
var cleaned = cache.Clean([fresh], CancellationToken.None);
Check(cleaned.Deleted == 1 && !File.Exists(good), "独占句柄执行精确文件删除");
Check(File.ReadAllText(personal) == "personal content", "缓存清理保持个人数据不变");
Check(Directory.Exists(root), "清理保留缓存根目录");
Check(cache.Clean([fresh], CancellationToken.None).Deleted == 0, "重复执行不会删除新的目标");
var canceled = new CancellationToken(true);
Check(cache.Clean([fresh], canceled).Deleted == 0, "取消后停止清理");
File.WriteAllText(good, "lock test");
var lockedPlan = cache.Scan(rule, CancellationToken.None);
Check(cache.Clean([lockedPlan with { ScannedUtc = DateTime.UtcNow.AddMinutes(-11) }], CancellationToken.None).Skipped == 1, "过期清理计划停止执行");
var replacement = good + ".replacement";
File.WriteAllText(replacement, File.ReadAllText(good));
File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(good));
File.Move(replacement, good, true);
Check(cache.Clean([lockedPlan], CancellationToken.None).Skipped == 1, "相同大小和时间的替换文件必须保留");
lockedPlan = cache.Scan(rule, CancellationToken.None);
using (var locked = new FileStream(good, FileMode.Open, FileAccess.Read, FileShare.None))
    Check(cache.Clean([lockedPlan], CancellationToken.None).Skipped == 1, "被占用文件保留并报告");
var result = DiskScan.Scan(sandbox, CancellationToken.None);
Check(result.FileCount == 2 && result.TotalBytes == new FileInfo(good).Length + new FileInfo(personal).Length, "磁盘扫描逻辑大小正确");
Check(DiskScan.Explain("F:\\models\\model.gguf").Contains("模型"), "识别模型用途及影响");
void Throws(Action action, string name)
{
    bool refused = false;
    try { action(); } catch { refused = true; }
    Check(refused, name);
}
Throws(() => UninstallService.ParseCommand("cmd.exe /c echo unsafe"), "拒绝脚本宿主卸载命令");
Throws(() => UninstallService.ParseCommand("relative.exe /uninstall"), "拒绝不确定的卸载程序路径");
Throws(() => UninstallService.ParseCommand("\"unterminated.exe"), "拒绝无闭合引号的卸载命令");
var parsed = UninstallService.ParseCommand("msiexec.exe /I {00000000-0000-0000-0000-000000000000}");
Check(Path.IsPathFullyQualified(parsed.Program), "MSI 程序解析到系统绝对路径");
var junctionRoot = Path.Combine(Environment.CurrentDirectory, ".test-data", "link-root");
var junction = Path.Combine(junctionRoot, "junction");
File.WriteAllText(Path.Combine(Environment.CurrentDirectory, ".test-data", "link-target", "precious.txt"), "preserve");
Check(Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0, "受控目录联接夹具存在");
Check(!PathGuard.IsAllowedFile(Path.Combine(junction, "precious.txt"), junctionRoot), "拒绝通过目录联接删除个人文件");
Check(cache.Scan(new CacheRule("junction", "test", junctionRoot, "DiskAssistant-no-process", ""), CancellationToken.None).Files.Count == 0, "扫描跳过嵌套目录联接");
foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
{
    var keyPath = @"Software\DiskAssistant.Tests\" + Guid.NewGuid().ToString("N");
    using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
    using (var key = hive.CreateSubKey(keyPath))
    {
        key.SetValue("", "default", RegistryValueKind.String);
        key.SetValue("expand", "%TEMP%", RegistryValueKind.ExpandString);
        key.SetValue("dword", -123, RegistryValueKind.DWord);
        key.SetValue("qword", long.MaxValue, RegistryValueKind.QWord);
        key.SetValue("binary", new byte[] { 0, 1, 255 }, RegistryValueKind.Binary);
        key.SetValue("multi", new[] { "中文", "second" }, RegistryValueKind.MultiString);
        using var nested = key.CreateSubKey("nested"); nested.SetValue("hello", "world");
    }
    RegistryBackupRecord snapshot;
    using (var key = hive.OpenSubKey(keyPath)!) snapshot = new("fixture", view, keyPath, RegistryBackup.Capture(key, "").ToArray());
    Throws(() => RegistryBackup.RestoreInto(hive, snapshot), "已存在的注册表配置阻止恢复 " + view);
    RegistryBackup.RemoveTreeTransactional(hive, snapshot);
    using (var removed = hive.OpenSubKey(keyPath)) Check(removed == null, "事务方式删除受控注册表树 " + view);
    RegistryBackup.RestoreInto(hive, snapshot);
    using (var key = hive.OpenSubKey(keyPath)!) Check(JsonSerializer.Serialize(RegistryBackup.Capture(key, "").ToArray()) == JsonSerializer.Serialize(snapshot.Nodes), "注册表嵌套键和全部常见值类型完整恢复 " + view);
    using (var changedKey = hive.OpenSubKey(keyPath, true)!) changedKey.SetValue("new-data", "must survive");
    Throws(() => RegistryBackup.RemoveTreeTransactional(hive, snapshot), "注册表变更时事务删除停止 " + view);
    using (var changedKey = hive.OpenSubKey(keyPath)!) Check((string?)changedKey.GetValue("new-data") == "must survive", "事务失败保持新增设置 " + view);
    hive.DeleteSubKeyTree(keyPath);
    var bad = snapshot with { Nodes = [new("..\\outside", [])] };
    Throws(() => RegistryBackup.RestoreInto(hive, bad), "拒绝备份路径跳转 " + view);
}
foreach (var exitCode in new[] { 0, 1602, 5, 3010 })
{
    if (args.Contains("--skip-process-fixtures")) { Console.WriteLine("SKIP 4 legacy process-launch fixtures: restricted child shell execution"); break; }
    var keyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskAssistantTest_" + Guid.NewGuid().ToString("N");
    var executable = Path.ChangeExtension(System.Reflection.Assembly.GetExecutingAssembly().Location, ".exe");
    var command = $"\"{executable}\" --uninstall-fixture \"{keyPath}\" {exitCode}";
    using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
    {
        key.SetValue("DisplayName", "DiskAssistant isolated uninstall fixture");
        key.SetValue("UninstallString", command);
    }
    var app = AppInventory.Read().First(a => a.RegistryPath.Equals(keyPath, StringComparison.OrdinalIgnoreCase));
    var outcome = await UninstallService.RunAsync(app);
    Check(outcome.Verified == (exitCode == 0) && outcome.RestartRequired == (exitCode == 3010), "隔离卸载程序终态复核 " + exitCode);
    Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
}
var fullTreeFolder = Directory.CreateDirectory(Path.Combine(sandbox, "full-tree")).FullName;
var nestedFolder = Directory.CreateDirectory(Path.Combine(fullTreeFolder, "nested")).FullName;
Directory.CreateDirectory(Path.Combine(fullTreeFolder, "empty"));
for (var index = 0; index < 151; index++) File.WriteAllBytes(Path.Combine(nestedFolder, $"file-{index}.bin"), new byte[10]);
File.WriteAllBytes(Path.Combine(fullTreeFolder, "model.gguf"), new byte[50]);
var fullTree = TreeScanner.Scan(fullTreeFolder, CancellationToken.None);
Check(fullTree.Root.FileCount == 152, "全量树保留超过 100 个文件");
Check(DiskScan.Scan(fullTreeFolder, CancellationToken.None).Files.Count == 152, "旧扫描入口也保留完整文件记录");
Check(Format.Bytes(512) == "512 B", "小文件显示真实字节大小");
Check(FileAnalyzer.Analyze(@"F:\project", true, contents: ["package.json"]).Purpose.Contains("Node.js"), "从扫描到的项目清单识别目录用途");
Check(fullTree.Root.Descendants().Count(n => !n.IsDirectory) == 152, "全量索引可搜索每个文件");
Check(fullTree.Root.Bytes == 1560 && fullTree.Root.Children.Single(n => n.Name == "nested").Bytes == 1510, "目录逐层汇总大小正确");
Check(fullTree.Root.Children.Any(n => n.Name == "empty" && n.Bytes == 0), "保留空文件夹");
Check(fullTree.Root.Children.Single(n => n.Name == "nested").Percent > 96, "文件夹占比按上级大小计算");
Check(TreeScanner.Scan(fullTreeFolder, new CancellationToken(true)).Canceled, "取消扫描明确标记部分结果");
var junctionScan = TreeScanner.Scan(junctionRoot, CancellationToken.None);
var junctionNode = junctionScan.Root.Children.SingleOrDefault(n => n.Name == "junction");
Check(junctionNode != null && junctionNode.Bytes == 0 && junctionNode.LinkTarget != null && junctionScan.Root.Skipped == 0, "目录树不递归联接并显示外迁目标");
Check(FileAnalyzer.Analyze(@"F:\AI\models\model.gguf", false).Verdict == "按需删除", "其他盘模型识别用途及影响");
Check(FileAnalyzer.Analyze(@"D:\projects\demo\node_modules", true).Verdict == "建议保留", "其他盘依赖目录识别");
Check(FileAnalyzer.Analyze(@"E:\cache\precious.jpg", false).Verdict == "由你决定保留", "缓存名称不能覆盖个人文件用途");
Check(FileAnalyzer.Analyze(@"F:\unknown\mystery.bin", false).Verdict == "暂时保留", "未知文件不会推断可删除");
Check(FileAnalyzer.Analyze(@"D:\downloads\installer.exe", false).Verdict == "需确认用途", "EXE 不被一概当成可删除安装包");
Check(FileAnalyzer.Analyze(@"D:\backup\old.msi", true).Verdict == "暂时保留", "安装包名称的目录不能当成安装包文件");
Check(FileAnalyzer.Analyze(@"D:\backup\history.log", true).Verdict == "暂时保留", "日志名称的目录不能推断可删除");
var demoApp = new InstalledApp("Demo", "Example", "1", @"F:\Tools\Demo", "", "", RegistryHive.CurrentUser, RegistryView.Registry64, 0);
Check(FileAnalyzer.Analyze(@"F:\Tools\Demo\data.bin", false, [demoApp]).Verdict == "建议卸载软件", "匹配其他盘已安装软件归属");
Check(FileAnalyzer.Analyze(@"F:\Tools\Demo-other\data.bin", false, [demoApp]).Verdict == "暂时保留", "软件归属不能跨越目录边界");
var workspaceTree = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, ".test-data", "disk-tree")).FullName;
File.WriteAllText(Path.Combine(workspaceTree, "fixture.txt"), "other-volume");
Check(TreeScanner.Scan(workspaceTree, CancellationToken.None).Root.Bytes == 12, "工作区所在盘符可扫描并正确汇总");
var weights = new long[] { 500, 250, 125, 80, 40, 5, 0 };
var map = TreemapLayout.Arrange(weights, 800, 400);
Check(map.Count == 6, "矩形图忽略零大小项目");
Check(Math.Abs(map.Sum(r => r.Width * r.Height) - 320000) < 0.001, "矩形图面积完整覆盖容器");
Check(map.All(r => r.X >= 0 && r.Y >= 0 && r.X + r.Width <= 800.001 && r.Y + r.Height <= 400.001), "矩形均在容器内");
Check(map.All(r => Math.Abs(r.Width * r.Height / 320000 - weights[r.Index] / 1000d) < 0.000001), "矩形面积与字节大小成比例");
bool overlaps = false;
for (var i = 0; i < map.Count; i++)
for (var j = i + 1; j < map.Count; j++)
    if (Math.Min(map[i].X + map[i].Width, map[j].X + map[j].Width) - Math.Max(map[i].X, map[j].X) > 0.00001 && Math.Min(map[i].Y + map[i].Height, map[j].Y + map[j].Height) - Math.Max(map[i].Y, map[j].Y) > 0.00001) overlaps = true;
Check(!overlaps, "矩形之间不会相互覆盖");
Check(TreemapLayout.Arrange([], 100, 100).Count == 0 && TreemapLayout.Arrange([1], 0, 100).Count == 0, "空结果和零尺寸安全处理");
Check(TreemapLayout.Arrange([long.MaxValue, 1, 1], 100, 100).All(r => double.IsFinite(r.Width) && double.IsFinite(r.Height)), "极端大小差异不产生无效坐标");
var compositionFolder = Directory.CreateDirectory(Path.Combine(sandbox, "models-folder")).FullName;
File.WriteAllBytes(Path.Combine(compositionFolder, "model.gguf"), new byte[9000]);
File.WriteAllBytes(Path.Combine(compositionFolder, "notes.txt"), new byte[1000]);
var compositionTree = TreeScanner.Scan(compositionFolder, CancellationToken.None);
Check(compositionTree.Root.Purpose.Contains("AI 模型"), "通过占用构成识别模型为主的文件夹");
Check(compositionTree.Root.Assessment.Evidence.Contains("90%"), "目录构成按实际字节计算比例");
Check(compositionTree.Root.Assessment.Impact.Contains("其他内容"), "模型为主目录的说明涵盖混合内容");
Check(FileAnalyzer.Analyze(@"F:\ComfyUI", true, contents: ["main.py", "nodes.py", "requirements.txt"]).Purpose.Contains("ComfyUI"), "识别 ComfyUI 结构并说明模型工作流影响");
Check(FileAnalyzer.Analyze(@"F:\env", true, contents: [], directoryNames: ["conda-meta"]).Purpose.Contains("Conda"), "识别自定义目录名的 Conda 环境");
var focusItems = LargeUsageAnalyzer.FindLargest(fullTree.Root, 20);
Check(focusItems.Count <= 20 && focusItems.Zip(focusItems.Skip(1)).All(pair => pair.First.Bytes >= pair.Second.Bytes), "重点占用数量受限且按大小排序");
Check(focusItems.All(a => focusItems.All(b => a == b || !b.Path.StartsWith(a.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))), "重点占用不会同时列父目录和其子项");
Check(FileAnalyzer.Analyze(@"C:\hiberfil.sys", false).Purpose.Contains("休眠"), "解释较大休眠文件的具体用途");
var selectedScope = Directory.CreateDirectory(Path.Combine(sandbox, "selected-cleanup")).FullName;
var verifiedCache = Directory.CreateDirectory(Path.Combine(selectedScope, "known-cache")).FullName;
var cacheTarget = Path.Combine(verifiedCache, "cached.bin"); File.WriteAllText(cacheTarget, "rebuildable");
var personalTarget = Path.Combine(selectedScope, "personal.txt"); File.WriteAllText(personalTarget, "must remain");
var cleanupRule = new CacheRule("fixture", "known cache", verifiedCache, "DiskAssistant-no-process", "test cache");
var scopedCleanup = new ScanCleanupService(() => [cleanupRule]);
var selectionRoot = TreeScanner.Scan(selectedScope, CancellationToken.None).Root;
var selectedPlan = scopedCleanup.Prepare(selectionRoot, CancellationToken.None);
Check(selectedPlan.Files == 1 && selectedPlan.Candidates.SelectMany(c => c.Files).All(f => f.Path == cacheTarget), "分析页计划仅包含目录内已验证缓存");
var selectedResult = scopedCleanup.Execute(selectedPlan, CancellationToken.None);
Check(selectedResult.Deleted == 1 && !File.Exists(cacheTarget) && File.ReadAllText(personalTarget) == "must remain", "分析页清理实际删除缓存且保留个人文件");
Check(scopedCleanup.Prepare(selectionRoot.Children.Single(n => n.Path == personalTarget), CancellationToken.None).Files == 0, "未知个人文件不会进入清理计划");
File.WriteAllText(cacheTarget, "cache again");
var scopedSnapshot = scopedCleanup.Prepare(TreeScanner.Scan(selectedScope, CancellationToken.None).Root, CancellationToken.None);
var escaped = scopedSnapshot with { Target = Path.Combine(selectedScope, "different-scope") };
Throws(() => scopedCleanup.Execute(escaped, CancellationToken.None), "清理计划目标变化时拒绝越界");
var modelPath = Path.Combine(selectedScope, "standalone.gguf");
using (var writer = new BinaryWriter(File.Create(modelPath)))
{
    void GgufString(string value) { var data = System.Text.Encoding.UTF8.GetBytes(value); writer.Write((ulong)data.Length); writer.Write(data); }
    writer.Write("GGUF"u8.ToArray()); writer.Write((uint)3); writer.Write((ulong)1); writer.Write((ulong)1);
    GgufString("general.architecture"); writer.Write((uint)8); GgufString("llama");
    GgufString("test.weight"); writer.Write((uint)1); writer.Write((ulong)1); writer.Write((uint)0); writer.Write((ulong)0);
    while (writer.BaseStream.Position % 32 != 0) writer.Write((byte)0);
    writer.Write(1f);
}
Check(ScanCleanupService.ValidateModel(modelPath), "独立 GGUF 文件内容验证");
var modelNode = TreeScanner.Scan(selectedScope, CancellationToken.None).Root.Children.Single(n => n.Path == modelPath);
var modelService = new ScanCleanupService(() => []);
var modelPlan = modelService.Prepare(modelNode, CancellationToken.None);
Check(modelPlan.Model && modelPlan.Candidates.All(c => c.Files.All(f => f.Path == modelPath)), "独立模型计划只包含用户选中的文件");
if (modelPlan.Files > 0)
{
    var modelResult = modelService.Execute(modelPlan, CancellationToken.None);
    Check(modelResult.Deleted == 1 && !File.Exists(modelPath), "独立模型确认后可以实际删除");
}
else Check(File.Exists(modelPath), "模型进程运行时保留模型文件");
File.WriteAllText(modelPath, "this is not a valid model file");
Check(!ScanCleanupService.ValidateModel(modelPath), "伪装模型文件不能通过格式检查");
Check(!ScanCleanupService.IsStandaloneModel(@"F:\huggingface\hub\snapshots\file.safetensors"), "共享模型仓库不作为独立文件处理");
File.WriteAllBytes(modelPath, new byte[] { 71, 71, 85, 70, 3, 0, 0, 0 }.Concat(new byte[16]).ToArray());
Check(!ScanCleanupService.ValidateModel(modelPath), "只有GGUF文件头的空壳不能开放删除");
var safePath = Path.Combine(selectedScope, "weight.safetensors");
void WriteSafe(string json, int bytes)
{
    using var writer = new BinaryWriter(File.Create(safePath));
    var header = System.Text.Encoding.UTF8.GetBytes(json); writer.Write((ulong)header.Length); writer.Write(header); writer.Write(new byte[bytes]);
}
WriteSafe("{\"weight\":{\"dtype\":\"F32\",\"shape\":[1],\"data_offsets\":[0,4]}}", 4);
Check(ScanCleanupService.ValidateModel(safePath), "完整safetensors张量范围验证");
WriteSafe("{\"weight\":{\"dtype\":\"F32\",\"shape\":[1],\"data_offsets\":[0,400]}}", 4);
Check(!ScanCleanupService.ValidateModel(safePath), "越界safetensors数据不能开放删除");
WriteSafe("{\"weight\":{\"dtype\":\"F32\",\"shape\":[10],\"data_offsets\":[0,4]}}", 4);
Check(!ScanCleanupService.ValidateModel(safePath), "张量shape与数据长度不符时拒绝");
var inspectionRoot = Directory.CreateDirectory(Path.Combine(sandbox, "inspection")).FullName;
var inspectionModel = Path.Combine(inspectionRoot, "unused.safetensors");
File.WriteAllText(inspectionModel, "invalid model");
File.WriteAllText(Path.Combine(inspectionRoot, "workflow.json"), "{\"model\":\"unused.safetensors\"}");
File.WriteAllText(Path.Combine(inspectionRoot, "package.json"), "{\"name\":\"sample-project\"}");
var inspectionTree = TreeScanner.Scan(inspectionRoot, CancellationToken.None);
var inspectionNode = inspectionTree.Root.Children.Single(n => n.Path == inspectionModel);
var inspectionHash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(inspectionModel));
var inspection = FileInspector.Inspect(inspectionNode, CancellationToken.None);
Check(inspection.Evidence.Contains("未通过") && inspection.Evidence.Contains("workflow.json"), "深入检查报告格式失败和具体配置引用");
Check(inspection.Recommendation?.Contains("保留") == true && inspection.Uncertainty.Contains("20 个"), "引用线索产生保留建议并说明检查范围");
Check(inspection.Evidence.Contains("package.json"), "深入检查记录附近项目归属线索");
Check(inspectionHash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(inspectionModel))), "深入检查保持模型内容不变");
Throws(() => FileInspector.Inspect(inspectionNode, new CancellationToken(true)), "深入检查响应取消");
File.Delete(Path.Combine(inspectionRoot, "workflow.json"));
var oversizedConfig = Path.Combine(inspectionRoot, "large.json");
File.WriteAllText(oversizedConfig, new string(' ', 256 * 1024) + "unused.safetensors");
inspection = FileInspector.Inspect(TreeScanner.Scan(inspectionRoot, CancellationToken.None).Root.Children.Single(n => n.Path == inspectionModel), CancellationToken.None);
Check(!inspection.Evidence.Contains("同名文本引用"), "深入检查跳过超过读取上限的配置");
AiExplanationTests.Run(Check, inspectionNode, inspection).GetAwaiter().GetResult();
var inspectionReport = InspectionReport.Create(inspectionTree, CancellationToken.None);
Check(inspectionReport.Contains(inspectionModel) && inspectionReport.Contains("仍需确认"), "评估报告包含真实扫描项目与待确认信息");
File.Copy(typeof(FileInspector).Assembly.Location, Path.Combine(inspectionRoot, "nearby.exe"));
inspection = FileInspector.Inspect(TreeScanner.Scan(inspectionRoot, CancellationToken.None).Root.Children.Single(n => n.Path == inspectionModel), CancellationToken.None);
Check(inspection.Evidence.Contains("nearby.exe") && inspection.Uncertainty.Contains("依赖关系仍需核实"), "附近程序产品信息作为归属线索并保留不确定性");
var gameRoot = Directory.CreateDirectory(Path.Combine(sandbox, "SteamLibrary", "steamapps", "common", "ExampleGame")).FullName;
var gameData = Directory.CreateDirectory(Path.Combine(gameRoot, "Content", "Paks")).FullName;
File.WriteAllText(Path.Combine(gameRoot, "ExampleGame.exe"), "fixture");
File.WriteAllText(Path.Combine(gameData, "large.pak"), "game resources");
var gameScan = TreeScanner.Scan(gameRoot, CancellationToken.None);
var gameFile = gameScan.Root.Descendants().Single(n => n.Name == "large.pak");
using var gameEvidence = JsonDocument.Parse(AiExplanationService.BuildEvidence(gameFile, FileInspector.Inspect(gameFile, CancellationToken.None), false));
var ancestorEvidence = gameEvidence.RootElement.GetProperty("DirectoryContext");
Check(ancestorEvidence[0].GetProperty("Name").GetString() == "Paks" && ancestorEvidence[2].GetProperty("Name").GetString() == "ExampleGame", "AI 证据按由近到远提供上级目录名称");
Check(ancestorEvidence[2].GetProperty("NearbyEntries").ToString().Contains("ExampleGame.exe"), "AI 证据提供上级游戏目录的程序线索");
Check(ancestorEvidence.ToString().Contains("SteamLibrary") && ancestorEvidence.ToString().Contains("false"), "扫描根目录以上仍提供路径线索并标记未读取目录内容");
var videoRoot = Directory.CreateDirectory(Path.Combine(sandbox, "视频", "录屏")).FullName;
File.WriteAllText(Path.Combine(videoRoot, "session.mp4"), "video fixture");
var videoFile = TreeScanner.Scan(videoRoot, CancellationToken.None).Root.Children.Single();
var videoEvidence = AiExplanationService.BuildEvidence(videoFile, FileInspector.Inspect(videoFile, CancellationToken.None), false);
Check(videoEvidence.Contains("录屏") && videoEvidence.Contains("视频") && videoEvidence.Contains("DirectoryContext"), "视频文件的上级目录语义进入 AI 证据");
FastScanTests.Run(Check, sandbox);
NtfsScannerTests.Run(Check);
DiskAssistant.Tests.M1GuardTests.Run(Check, sandbox);
DiskAssistant.Tests.M2MigrationTests.Run(Check, sandbox);
DiskAssistant.Tests.V3CleanupTests.Run(Check, sandbox);
DiskAssistant.Tests.V4MemoryAndUninstallTests.Run(Check, sandbox);
DiskAssistant.Tests.V5GeekUninstallerTests.Run(Check, sandbox, args.Contains("--skip-process-fixtures"));
DiskAssistant.Tests.DiskPathLocatorTests.Run(Check, sandbox);
DiskAssistant.Tests.PendingResidueStoreTests.Run(Check, sandbox);
DiskAssistant.Tests.V6VisualizationAndSortTests.Run(Check, sandbox);
Check(CacheService.Discover().ToArray().SequenceEqual(CacheService.Discover().ToArray()), "缓存规则发现多次调用保持记录一致");
var agedDir = Directory.CreateDirectory(Path.Combine(sandbox, "aged-temp")).FullName;
var freshTmp = Path.Combine(agedDir, "fresh.tmp");
var oldTmp = Path.Combine(agedDir, "old.tmp");
File.WriteAllText(freshTmp, "fresh");
File.WriteAllText(oldTmp, "old");
File.SetLastWriteTimeUtc(oldTmp, DateTime.UtcNow.AddDays(-2));
var agedRule = new CacheRule("aged-temp", "临时文件", agedDir, "DiskAssistant-no-process", "test", "*", 1);
var agedPlan = cache.Scan(agedRule, CancellationToken.None);
Check(agedPlan.Files.Count == 1 && agedPlan.Files[0].Path == oldTmp, "按天数过滤只选中过期临时文件");
var agedClean = cache.Clean([agedPlan], CancellationToken.None);
Check(agedClean.Deleted == 1 && !File.Exists(oldTmp) && File.Exists(freshTmp), "过期临时文件清理保留 24 小时内新建文件");
var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var commonApp = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
var sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
Check(FileAnalyzer.Analyze(Path.Combine(localApp, "NVIDIA", "DXCache", "shader.nvph"), false).Verdict == "可清理缓存", "识别 NVIDIA DXCache 为可清理缓存");
Check(FileAnalyzer.Analyze(Path.Combine(commonApp, "NVIDIA Corporation", "NVIDIA App", "UpdateFramework", "ota-artifacts", "grd", "driver.exe"), false).Verdict == "可清理缓存", "识别 NVIDIA OTA 更新残留为可清理缓存");
Check(FileAnalyzer.Analyze(Path.Combine(localApp, "JianyingPro", "User Data", "Cache", "preview.dat"), false).Verdict == "可清理缓存", "识别剪映 Cache 为可清理缓存");
Check(FileAnalyzer.Analyze(Path.Combine(localApp, "npm-cache", "pkg.tgz"), false).Verdict == "可清理缓存", "识别 npm-cache 为可清理缓存");
Check(FileAnalyzer.Analyze(Path.Combine(sysDrive, "Autodesk", "WI", "setup.cab"), false).Verdict == "可清理缓存", "识别 Autodesk\\WI 为可清理缓存");
Check(FileAnalyzer.Analyze(Path.Combine(localApp, "Temp", "old.tmp"), false).Verdict == "可清理缓存", "识别用户 Temp 为可清理缓存");
Check(FileAnalyzer.Analyze(@"C:\Users\DemoUser\Documents\WeChat Files\wxid_demo\FileStorage\a.zip", false).Purpose.Contains("微信"), "识别微信聊天数据目录");
Check(FileAnalyzer.Analyze(@"C:\Users\DemoUser\.espressif\tools", true).Purpose.Contains("嵌入式"), "识别嵌入式开发环境目录");
Check(FileAnalyzer.Analyze(@"C:\Users\DemoUser\AppData\Local\ms-playwright\chromium", true).Purpose.Contains("Playwright"), "识别 Playwright 浏览器内核目录");
Check(FileAnalyzer.Analyze(@"C:\Users\DemoUser\.cache\modelscope\hub\models\demo\model.pt", false).Purpose.Contains("AI 模型") && !ScanCleanupService.IsStandaloneModel(@"C:\Users\DemoUser\.cache\modelscope\hub\models\demo\model.pt"), "识别 ModelScope 模型并排除独立模型直接删除");
Check(FileAnalyzer.Analyze(@"C:\Users\DemoUser\.cache\codex-runtimes\v1", true).Purpose.Contains("Codex"), "识别 Codex Runtimes 缓存");
Check(FileAnalyzer.Analyze(Path.Combine(localApp, "JetBrains", "PyCharm2025.2", "caches", "a.dat"), false).Purpose.Contains("JetBrains"), "识别 JetBrains IDE 缓存");
Check(FileAnalyzer.Analyze(@"E:\cache\precious.jpg", false).Verdict == "由你决定保留", "扩展规则后仍保护缓存目录内的个人媒体文件");
var keepSandbox = args.Contains("--keep-sandbox");
if (!keepSandbox)
{
    DeleteDirectorySafely(sandbox);
    Console.WriteLine($"{passed} checks passed; sandbox cleaned.");
}
else
{
    Console.WriteLine($"{passed} checks passed; test data retained at {sandbox}");
}
return 0;

static void DeleteDirectorySafely(string rootPath)
{
    try
    {
        if (!Directory.Exists(rootPath)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(rootPath, "*", SearchOption.AllDirectories)
            .OrderByDescending(p => p.Length))
        {
            try
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    if ((attrs & FileAttributes.Directory) != 0) Directory.Delete(entry, false);
                    else File.Delete(entry);
                }
            }
            catch { }
        }
        Directory.Delete(rootPath, recursive: true);
    }
    catch { }
}


