namespace DiskAssistant.Core;

public static class LargeUsageAnalyzer
{
    public static IReadOnlyList<ScanNode> FindLargest(ScanNode root, int limit = 20)
    {
        if (limit < 1) return [];
        var candidates = root.Children.Where(n => n.Bytes > 0).ToList();
        // Expand broad containers to meaningful items while keeping the result disjoint.
        for (var step = 0; step < 100; step++)
        {
            var container = candidates.Where(n => n.IsDirectory && n.Children.Count > 0 && IsContainer(n))
                .OrderByDescending(n => n.Bytes).FirstOrDefault();
            if (container == null || candidates.Count + container.Children.Count > 10000) break;
            candidates.Remove(container);
            candidates.AddRange(container.Children.Where(n => n.Bytes > 0));
        }
        return candidates.OrderByDescending(n => n.Bytes).Take(limit).ToArray();
    }

    private static bool IsContainer(ScanNode node)
    {
        var names = new[] { "Users", "AppData", "Local", "Roaming", "Program Files", "Program Files (x86)", "ProgramData" };
        if (names.Contains(node.Name, StringComparer.OrdinalIgnoreCase)) return true;
        if (node.Parent?.Name.Equals("Users", StringComparison.OrdinalIgnoreCase) == true) return true;
        var purpose = FileAnalyzer.Analyze(node.Path, true).Purpose;
        return purpose == "普通文件夹，内部用途需继续查看" && node.Composition?.Describe(node.FileCount).Purpose == "内容用途尚需确认的文件夹";
    }
}
