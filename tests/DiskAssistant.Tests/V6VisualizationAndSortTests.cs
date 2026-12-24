using DiskAssistant.Core;

namespace DiskAssistant.Tests;

internal static class V6VisualizationAndSortTests
{
    private sealed record FakeAppRow(string Name, long Bytes, bool IsMeasuring, string SortDate = "", string Version = "");

    public static void Run(Action<bool, string> check, string sandbox)
    {
        TestColorModel(check);
        TestTreeFlattener(check, sandbox);
        TestAppSortHelper(check);
    }

    private static void TestColorModel(Action<bool, string> check)
    {
        foreach (var isDark in new[] { false, true })
        {
            var mode = isDark ? "暗夜" : "浅色";
            var firstCycle = Enumerable.Range(0, 12)
                .Select(i => ChartColorModel.GetFamilyColor(i, depthRing: 0, siblingIndex: 0, isDarkTheme: isDark))
                .ToArray();

            check(firstCycle.Distinct().Count() == 12, $"{mode}模式前 12 个顶层目录颜色互不相同");
            check(firstCycle.All(c => ChartColorModel.RgbToHsl(c).S >= 0.45), $"{mode}模式顶层色相饱和度显著高于冷灰");

            var secondCycle = Enumerable.Range(12, 12)
                .Select(i => ChartColorModel.GetFamilyColor(i, depthRing: 0, siblingIndex: 0, isDarkTheme: isDark))
                .ToArray();
            check(Enumerable.Range(0, 12).All(i => firstCycle[i] != secondCycle[i]), $"{mode}模式第 13~24 项不退化为与首轮相同的颜色");

            var parentColor = ChartColorModel.GetFamilyColor(0, depthRing: 0, siblingIndex: 0, isDarkTheme: isDark);
            var parentHue = ChartColorModel.RgbToHsl(parentColor).H;

            var ring1Siblings = Enumerable.Range(0, 4)
                .Select(s => ChartColorModel.GetFamilyColor(0, depthRing: 1, siblingIndex: s, isDarkTheme: isDark))
                .ToArray();
            var ring2Siblings = Enumerable.Range(0, 4)
                .Select(s => ChartColorModel.GetFamilyColor(0, depthRing: 2, siblingIndex: s, isDarkTheme: isDark))
                .ToArray();

            check(ring1Siblings.Concat(ring2Siblings).All(c =>
                ChartColorModel.HueDistanceDegrees(parentHue, ChartColorModel.RgbToHsl(c).H) <= 20.0),
                $"{mode}模式同父子级与孙级保持相近色相归属");
            check(ring1Siblings[0] != ring1Siblings[1] && ring1Siblings[1] != ring1Siblings[2],
                $"{mode}模式同目录相邻兄弟节点颜色明显区分");
            check(ring1Siblings[0] != ring2Siblings[0],
                $"{mode}模式同目录不同层级具有明度区分");

            var aggOuter = ChartColorModel.GetFamilyColor(-1, depthRing: 0, siblingIndex: 0, isDarkTheme: isDark, isAggregate: true);
            check(ChartColorModel.RgbToHsl(aggOuter).S < 0.30, $"{mode}模式顶层聚合项返回柔和中性灰");
            var aggInner = ChartColorModel.GetFamilyColor(2, depthRing: 1, siblingIndex: 5, isDarkTheme: isDark, isAggregate: true);
            check(ChartColorModel.RgbToHsl(aggInner).S < ChartColorModel.RgbToHsl(ChartColorModel.GetFamilyColor(2, 0, 0, isDark)).S,
                $"{mode}模式子级聚合项低于主色饱和度");
            check(ChartColorModel.BoostForFocus(parentColor, isDark) != parentColor,
                $"{mode}模式聚焦提亮色与原色可区分");
        }
    }

    private static void TestTreeFlattener(Action<bool, string> check, string sandbox)
    {
        var rootDir = Directory.CreateDirectory(Path.Combine(sandbox, "v6-tree")).FullName;
        var bigDir = Directory.CreateDirectory(Path.Combine(rootDir, "BigFolder")).FullName;
        var nestedDir = Directory.CreateDirectory(Path.Combine(bigDir, "Nested")).FullName;
        var deepFile = Path.Combine(nestedDir, "deep-target.bin");
        File.WriteAllBytes(deepFile, new byte[2048]);
        File.WriteAllBytes(Path.Combine(bigDir, "alpha.bin"), new byte[1024]);

        var crowdDir = Directory.CreateDirectory(Path.Combine(rootDir, "Crowded")).FullName;
        for (var i = 0; i < 250; i++)
            File.WriteAllBytes(Path.Combine(crowdDir, $"item-{i:D3}.dat"), new byte[100 + (i % 10)]);

        var smallDir = Directory.CreateDirectory(Path.Combine(rootDir, "ZSmall")).FullName;
        File.WriteAllBytes(Path.Combine(smallDir, "tiny.txt"), new byte[128]);

        var scanned = TreeScanner.Scan(rootDir, CancellationToken.None).Root;
        var flattener = new DiskTreeFlattener();

        // 1. 初始仅顶层可见
        var initial = flattener.BuildVisibleRows(scanned, isPreviewMode: false);
        check(initial.Count == 3 && initial.All(r => r.Depth == 0), "树表初始仅展示顶层目录行");
        var crowdedFamily = initial.Single(r => r.DisplayTitle == "Crowded").FamilyIndex;
        var bigFamily = initial.Single(r => r.DisplayTitle == "BigFolder").FamilyIndex;
        check(crowdedFamily >= 0 && bigFamily >= 0 && crowdedFamily != bigFamily, "树表顶层各目录分配独立 FamilyIndex");

        // 2. 原地展开与收起
        flattener.ToggleExpand(bigDir);
        var expandedBig = flattener.BuildVisibleRows(scanned, isPreviewMode: false);
        check(expandedBig.Count == 5, "展开 BigFolder 后原地插入 2 个子行");
        var nestedRow = expandedBig.Single(r => r.DisplayTitle == "Nested");
        check(nestedRow.Depth == 1 && nestedRow.FamilyIndex == bigFamily && nestedRow.CanExpand, "子目录缩进为 1 且继承父目录 FamilyIndex");
        flattener.ToggleExpand(bigDir);
        check(flattener.BuildVisibleRows(scanned, isPreviewMode: false).Count == 3, "收起 BigFolder 后完整移除子孙行");

        // 3. 超过 200 项大目录自动折叠并支持 ExpandOverflow
        flattener.SetExpanded(crowdDir, true);
        var crowdedRows = flattener.BuildVisibleRows(scanned, isPreviewMode: false);
        var overflowRow = crowdedRows.SingleOrDefault(r => r.IsOverflowPlaceholder);
        check(overflowRow != null && overflowRow.HiddenCount == 50 && overflowRow.Depth == 1, "超 200 子项目录生成剩余 50 项折叠占位行");
        check(crowdedRows.Count(r => !r.IsOverflowPlaceholder && r.Depth == 1) == 200, "超 200 子项目录默认渲染前 200 项");

        flattener.ExpandOverflow(crowdDir);
        var fullCrowdedRows = flattener.BuildVisibleRows(scanned, isPreviewMode: false);
        check(!fullCrowdedRows.Any(r => r.IsOverflowPlaceholder), "调用 ExpandOverflow 后移除占位行");
        check(fullCrowdedRows.Count(r => r.Depth == 1) == 250, "调用 ExpandOverflow 后展示全部 250 项");

        // 4. ExpandToNode 自动打通深层祖先链
        flattener.Reset();
        var deepNode = scanned.Descendants().Single(n => n.Path.Equals(deepFile, StringComparison.OrdinalIgnoreCase));
        flattener.ExpandToNode(scanned, deepNode);
        var revealed = flattener.BuildVisibleRows(scanned, isPreviewMode: false);
        var deepRow = revealed.SingleOrDefault(r => ReferenceEquals(r.Node, deepNode));
        check(deepRow != null && deepRow.Depth == 2 && deepRow.FamilyIndex == bigFamily, "ExpandToNode 自动展开祖先并精确显现第 3 层节点");

        // 5. 按名称排序不打散父子层级，且顶层 FamilyIndex 与按大小排序一致
        var sortedByName = flattener.BuildVisibleRows(scanned, isPreviewMode: false, DiskTreeSortField.Name, descending: false);
        var bigIdx = sortedByName.ToList().FindIndex(r => r.DisplayTitle == "BigFolder");
        var nestedIdx = sortedByName.ToList().FindIndex(r => r.DisplayTitle == "Nested");
        var deepIdx = sortedByName.ToList().FindIndex(r => r.DisplayTitle == "deep-target.bin");
        check(bigIdx >= 0 && nestedIdx > bigIdx && deepIdx > nestedIdx, "按名称重排时仍严格保持父子层级顺序");
        check(sortedByName[bigIdx].FamilyIndex == bigFamily, "按名称重排后目录 FamilyIndex 仍与左图一致");
    }

    private static void TestAppSortHelper(Action<bool, string> check)
    {
        const long mb = 1024L * 1024;
        const long gb = 1024L * mb;

        var initial = new[]
        {
            new FakeAppRow("UnknownApp", 0, IsMeasuring: false),
            new FakeAppRow("MidApp", 200 * mb, IsMeasuring: false),
            new FakeAppRow("PendingBig", 0, IsMeasuring: true),
            new FakeAppRow("BigApp", 5 * gb, IsMeasuring: false),
            new FakeAppRow("SmallApp", 50 * mb, IsMeasuring: false),
            new FakeAppRow("PendingMid", 0, IsMeasuring: true),
            new FakeAppRow("PendingFail", 0, IsMeasuring: true)
        };

        var desc1 = AppSortHelper.Sort(initial, AppSortField.Size, true, r => r.Bytes, r => r.IsMeasuring, r => r.Name, r => r.SortDate, r => r.Version);
        var names1 = desc1.Select(r => r.Name).ToArray();
        check(names1[0] == "BigApp" && names1[1] == "MidApp" && names1[2] == "SmallApp" && names1[^1] == "UnknownApp",
            "卸载页按大小降序初始顺序为已知正体积递减、测算中次之、未提供沉底");

        // 模拟后台异步测算回填完成后重排
        var finished = new[]
        {
            new FakeAppRow("UnknownApp", 0, IsMeasuring: false),
            new FakeAppRow("MidApp", 200 * mb, IsMeasuring: false),
            new FakeAppRow("PendingBig", 12 * gb, IsMeasuring: false),
            new FakeAppRow("BigApp", 5 * gb, IsMeasuring: false),
            new FakeAppRow("SmallApp", 50 * mb, IsMeasuring: false),
            new FakeAppRow("PendingMid", 800 * mb, IsMeasuring: false),
            new FakeAppRow("PendingFail", 0, IsMeasuring: false)
        };

        var desc2 = AppSortHelper.Sort(finished, AppSortField.Size, true, r => r.Bytes, r => r.IsMeasuring, r => r.Name, r => r.SortDate, r => r.Version);
        var expectedDesc = new[] { "PendingBig", "BigApp", "PendingMid", "MidApp", "SmallApp", "PendingFail", "UnknownApp" };
        check(desc2.Select(r => r.Name).SequenceEqual(expectedDesc),
            "后台测算回填完成后按大小降序严格单调递减且零值沉底");

        var asc = AppSortHelper.Sort(finished, AppSortField.Size, false, r => r.Bytes, r => r.IsMeasuring, r => r.Name, r => r.SortDate, r => r.Version);
        var expectedAsc = new[] { "SmallApp", "MidApp", "PendingMid", "BigApp", "PendingBig", "PendingFail", "UnknownApp" };
        check(asc.Select(r => r.Name).SequenceEqual(expectedAsc),
            "按大小升序时正体积从小到大排列且未提供项依然沉底");

        var dated = new[]
        {
            new FakeAppRow("NoDate", 10 * mb, false, SortDate: ""),
            new FakeAppRow("Older", 10 * mb, false, SortDate: "20240101"),
            new FakeAppRow("Newer", 10 * mb, false, SortDate: "20261201")
        };
        var byDate = AppSortHelper.Sort(dated, AppSortField.InstallDate, true, r => r.Bytes, r => r.IsMeasuring, r => r.Name, r => r.SortDate, r => r.Version);
        check(byDate.Select(r => r.Name).SequenceEqual(["Newer", "Older", "NoDate"]),
            "按安装日期降序时新日期在前且空日期沉底");
    }
}
