namespace DiskAssistant.Core;

public enum DiskTreeSortField
{
    Bytes,
    Name,
    Verdict
}

public sealed class DiskTreeFlattener
{
    public const int DefaultMaxChildrenPerFolder = 200;

    private readonly HashSet<string> expandedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> fullyExpandedPaths = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> ExpandedPaths => expandedPaths;

    public void Reset()
    {
        expandedPaths.Clear();
        fullyExpandedPaths.Clear();
    }

    public bool IsExpanded(string path) => expandedPaths.Contains(NormalizePath(path));

    public bool ToggleExpand(string path)
    {
        var norm = NormalizePath(path);
        if (!expandedPaths.Add(norm))
        {
            expandedPaths.Remove(norm);
            return false;
        }
        return true;
    }

    public void SetExpanded(string path, bool expanded)
    {
        var norm = NormalizePath(path);
        if (expanded) expandedPaths.Add(norm);
        else expandedPaths.Remove(norm);
    }

    public void ExpandOverflow(string parentPath)
    {
        var norm = NormalizePath(parentPath);
        fullyExpandedPaths.Add(norm);
        expandedPaths.Add(norm);
    }

    public void ExpandToNode(ScanNode root, ScanNode target)
    {
        var rootNorm = NormalizePath(root.Path);
        var current = target;
        while (current.Parent != null)
        {
            var parent = current.Parent;
            var parentNorm = NormalizePath(parent.Path);
            if (!parentNorm.Equals(rootNorm, StringComparison.OrdinalIgnoreCase))
                expandedPaths.Add(parentNorm);

            // 若目标节点在父目录按大小排序超过折叠阈值，自动放开该父目录的 200 项上限
            if (parent.Children.Count > DefaultMaxChildrenPerFolder)
            {
                var ordered = parent.Children.OrderByDescending(c => c.Bytes).ToList();
                var idx = ordered.FindIndex(c => ReferenceEquals(c, current) ||
                                                 NormalizePath(c.Path).Equals(NormalizePath(current.Path), StringComparison.OrdinalIgnoreCase));
                if (idx >= DefaultMaxChildrenPerFolder)
                    fullyExpandedPaths.Add(parentNorm);
            }

            if (parentNorm.Equals(rootNorm, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }

    public IReadOnlyList<DiskListItem> BuildVisibleRows(
        ScanNode root,
        bool isPreviewMode,
        DiskTreeSortField sortField = DiskTreeSortField.Bytes,
        bool descending = true,
        int maxChildrenPerFolder = DefaultMaxChildrenPerFolder)
    {
        var rows = new List<DiskListItem>();
        if (root.Children.Count == 0) return rows;

        // 顶层始终按 Bytes 降序分配稳定的 FamilyIndex，确保即使按名称/建议重排也与左侧图表颜色 1:1 对应
        var familyByNode = new Dictionary<ScanNode, int>(ReferenceEqualityComparer.Instance);
        var bySizeTop = root.Children.OrderByDescending(n => n.Bytes).ToArray();
        for (var i = 0; i < bySizeTop.Length; i++)
        {
            if (bySizeTop[i].Bytes > 0)
                familyByNode[bySizeTop[i]] = i;
        }

        AppendChildren(
            parent: root,
            depth: 0,
            inheritedFamilyIndex: -1,
            familyByNode: familyByNode,
            rootTotalBytes: Math.Max(0, root.Bytes),
            isPreviewMode: isPreviewMode,
            sortField: sortField,
            descending: descending,
            maxChildrenPerFolder: maxChildrenPerFolder,
            rows: rows);

        return rows;
    }

    private void AppendChildren(
        ScanNode parent,
        int depth,
        int inheritedFamilyIndex,
        Dictionary<ScanNode, int> familyByNode,
        long rootTotalBytes,
        bool isPreviewMode,
        DiskTreeSortField sortField,
        bool descending,
        int maxChildrenPerFolder,
        List<DiskListItem> rows)
    {
        var ordered = SortChildren(parent.Children, sortField, descending);
        var parentNorm = NormalizePath(parent.Path);
        var limit = (depth > 0 && maxChildrenPerFolder > 0 && !fullyExpandedPaths.Contains(parentNorm))
            ? maxChildrenPerFolder
            : ordered.Length;
        var visibleCount = Math.Min(ordered.Length, limit);

        for (var i = 0; i < visibleCount; i++)
        {
            var node = ordered[i];
            var familyIndex = depth == 0
                ? (familyByNode.TryGetValue(node, out var idx) ? idx : -1)
                : inheritedFamilyIndex;
            var canExpand = node.IsDirectory && node.LinkTarget == null &&
                            (node.Children.Count > 0 || (isPreviewMode && node.FileCount > 0));
            var isExpanded = canExpand && expandedPaths.Contains(NormalizePath(node.Path));
            var (badgeText, badgeKind) = DiskCategoryAnalyzer.DescribeBadge(node);
            var subtitle = DiskCategoryAnalyzer.BuildSubtitle(node, includeFolderPath: false);
            var rootPct = rootTotalBytes > 0 ? $"{node.Bytes * 100d / rootTotalBytes:F1}%" : "";

            rows.Add(new DiskListItem(node, node.Name, subtitle, badgeText, badgeKind)
            {
                Depth = depth,
                FamilyIndex = familyIndex,
                SiblingIndex = i,
                CanExpand = canExpand,
                IsExpanded = isExpanded,
                IsTreeMode = true,
                RootPercentText = rootPct
            });

            if (isExpanded && node.Children.Count > 0)
            {
                AppendChildren(
                    parent: node,
                    depth: depth + 1,
                    inheritedFamilyIndex: familyIndex,
                    familyByNode: familyByNode,
                    rootTotalBytes: rootTotalBytes,
                    isPreviewMode: isPreviewMode,
                    sortField: sortField,
                    descending: descending,
                    maxChildrenPerFolder: maxChildrenPerFolder,
                    rows: rows);
            }
        }

        if (visibleCount < ordered.Length)
        {
            var hiddenCount = ordered.Length - visibleCount;
            long hiddenBytes = 0;
            for (var i = visibleCount; i < ordered.Length; i++)
                hiddenBytes += Math.Max(0, ordered[i].Bytes);

            rows.Add(new DiskListItem(
                parent,
                $"展开其余 {hiddenCount:N0} 项（共 {Format.Bytes(hiddenBytes)}）…",
                "点击原地加载当前目录下剩余全部子项",
                "",
                "info")
            {
                Depth = depth,
                FamilyIndex = inheritedFamilyIndex,
                SiblingIndex = visibleCount,
                CanExpand = false,
                IsTreeMode = true,
                IsOverflowPlaceholder = true,
                OverflowParent = parent,
                HiddenCount = hiddenCount,
                HiddenBytes = hiddenBytes
            });
        }
    }

    private static ScanNode[] SortChildren(IReadOnlyList<ScanNode> children, DiskTreeSortField field, bool descending)
    {
        if (children.Count <= 1) return children.ToArray();

        IOrderedEnumerable<ScanNode> ordered = field switch
        {
            DiskTreeSortField.Name => descending
                ? children.OrderByDescending(c => c.Name, StringComparer.OrdinalIgnoreCase)
                : children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase),
            DiskTreeSortField.Verdict => descending
                ? children.OrderByDescending(c => DiskCategoryAnalyzer.DescribeBadge(c).BadgeText, StringComparer.OrdinalIgnoreCase)
                : children.OrderBy(c => DiskCategoryAnalyzer.DescribeBadge(c).BadgeText, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? children.OrderByDescending(c => c.Bytes)
                : children.OrderBy(c => c.Bytes)
        };

        return ordered.ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(path);
}
