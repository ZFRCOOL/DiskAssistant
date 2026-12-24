using System.ComponentModel;
using System.Security.Cryptography;

namespace DiskAssistant.Core;

public enum DiskFilterKind
{
    Folders,
    Videos,
    Installers,
    AiModels,
    RecentLarge,
    Duplicates
}

public record DuplicateProgress(int ProcessedFiles, int TotalCandidateFiles, string Stage);

public record DuplicateGroup(int GroupNumber, string Sha256, long FileSize, IReadOnlyList<ScanNode> Files)
{
    public long ReclaimableBytes => Math.Max(0, (Files.Count - 1L) * FileSize);
}

public sealed class DiskListItem : INotifyPropertyChanged
{
    private bool isExpanded;
    private int themeVersion;

    public DiskListItem(
        ScanNode node,
        string displayTitle,
        string subtitle,
        string badgeText,
        string badgeKind,
        int duplicateGroupId = 0,
        bool isPrimaryDuplicate = false)
    {
        Node = node;
        DisplayTitle = displayTitle;
        Subtitle = subtitle;
        BadgeText = badgeText;
        BadgeKind = badgeKind;
        DuplicateGroupId = duplicateGroupId;
        IsPrimaryDuplicate = isPrimaryDuplicate;
    }

    public ScanNode Node { get; }
    public string DisplayTitle { get; }
    public string Subtitle { get; }
    public string BadgeText { get; }
    public string BadgeKind { get; }
    public int DuplicateGroupId { get; }
    public bool IsPrimaryDuplicate { get; }

    public int Depth { get; init; }
    public int FamilyIndex { get; init; } = -1;
    public int SiblingIndex { get; init; }
    public bool CanExpand { get; init; }
    public bool IsTreeMode { get; init; }
    public bool IsOverflowPlaceholder { get; init; }
    public ScanNode? OverflowParent { get; init; }
    public int HiddenCount { get; init; }
    public long HiddenBytes { get; init; }
    public string RootPercentText { get; init; } = "";

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (isExpanded == value) return;
            isExpanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }

    public int ThemeVersion
    {
        get => themeVersion;
        private set
        {
            if (themeVersion == value) return;
            themeVersion = value;
            PropertyChanged?.Invoke(this, new(nameof(ThemeVersion)));
        }
    }

    public void NotifyThemeChanged() => ThemeVersion++;

    public string SizeText => IsOverflowPlaceholder ? Format.Bytes(HiddenBytes) : Node.SizeText;
    public long Bytes => IsOverflowPlaceholder ? HiddenBytes : Node.Bytes;
    public double Percent => IsOverflowPlaceholder ? 0 : Node.Percent;
    public string PercentText => IsOverflowPlaceholder ? "" : Node.PercentText;
    public string Path => Node.Path;
    public string DuplicateGroupLabel => DuplicateGroupId > 0 ? $"第 {DuplicateGroupId} 组" : "";

    public event PropertyChangedEventHandler? PropertyChanged;
}

public static class DiskCategoryAnalyzer
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".flv", ".ts", ".webm", ".wmv", ".m4v", ".rec", ".braw"
    };

    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".zip", ".rar", ".7z", ".iso", ".tar", ".gz", ".vsix", ".cab"
    };

    private static readonly HashSet<string> ModelExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gguf", ".safetensors", ".ckpt", ".pt", ".pth", ".onnx"
    };

    public static IReadOnlyList<DiskListItem> ToListItems(IEnumerable<ScanNode> nodes, bool includeFolderPath = false)
    {
        var items = new List<DiskListItem>();
        var list = nodes as IList<ScanNode> ?? nodes.ToList();
        var totalBytes = list.Sum(n => Math.Max(0, n.Bytes));
        for (var i = 0; i < list.Count; i++)
        {
            var node = list[i];
            var verdict = node.Verdict;
            var (badgeText, badgeKind) = SimplifyBadge(node, verdict);
            var subtitle = BuildSubtitle(node, includeFolderPath);
            var rootPct = totalBytes > 0 ? $"{node.Bytes * 100d / totalBytes:F1}%" : "";
            items.Add(new DiskListItem(node, node.Name, subtitle, badgeText, badgeKind)
            {
                Depth = 0,
                FamilyIndex = node.Bytes > 0 ? i : -1,
                SiblingIndex = 0,
                CanExpand = false,
                IsTreeMode = false,
                RootPercentText = rootPct
            });
        }
        return items;
    }

    internal static (string BadgeText, string BadgeKind) DescribeBadge(ScanNode node) =>
        SimplifyBadge(node, node.Verdict);

    internal static string BuildSubtitle(ScanNode node, bool includeFolderPath = false)
    {
        if (includeFolderPath)
            return $"{ShortParent(node.Path)}  ·  {node.Purpose}";
        if (node.LinkTarget != null)
            return $"已无感搬至 {node.LinkTarget}";
        if (node.IsDirectory && node.Children.Count > 0)
            return $"共 {node.Children.Count:N0} 项  ·  {node.Purpose}";
        return node.Purpose;
    }

    public static IReadOnlyList<DiskListItem> Filter(
        ScanNode root,
        DiskFilterKind kind,
        CancellationToken token,
        int recentDays = 30,
        long minRecentBytes = 50L * 1024 * 1024,
        long minInstallerBytes = 20L * 1024 * 1024,
        long minModelBytes = 50L * 1024 * 1024)
    {
        if (kind == DiskFilterKind.Folders)
            return ToListItems(root.Children.OrderByDescending(n => n.Bytes));

        var matches = new List<ScanNode>();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-recentDays);
        foreach (var node in root.Descendants())
        {
            token.ThrowIfCancellationRequested();
            if (node.IsDirectory || node.LinkTarget != null || node.Bytes <= 0) continue;
            var ext = Path.GetExtension(node.Name);

            var hit = kind switch
            {
                DiskFilterKind.Videos => VideoExtensions.Contains(ext),
                DiskFilterKind.Installers => node.Bytes >= minInstallerBytes && InstallerExtensions.Contains(ext),
                DiskFilterKind.AiModels => node.Bytes >= minModelBytes &&
                    (ModelExtensions.Contains(ext) || node.Assessment.Purpose == "AI 模型权重或模型下载数据"),
                DiskFilterKind.RecentLarge => IsRecentLarge(node, cutoff, minRecentBytes),
                _ => false
            };
            if (hit) matches.Add(node);
        }

        return ToListItems(matches.OrderByDescending(n => n.Bytes), includeFolderPath: true);
    }

    public static IReadOnlyList<DuplicateGroup> FindDuplicates(
        ScanNode root,
        CancellationToken token,
        IProgress<DuplicateProgress>? progress = null,
        long minBytes = 50L * 1024 * 1024)
    {
        var sizeGroups = root.Descendants()
            .Where(n => !n.IsDirectory && n.Bytes >= minBytes && !n.SharedAllocation && n.LinkTarget == null)
            .GroupBy(n => n.Bytes)
            .Where(g => g.Count() >= 2)
            .OrderByDescending(g => g.Key * (g.Count() - 1L))
            .ToArray();

        var totalFiles = sizeGroups.Sum(g => g.Count());
        if (totalFiles == 0)
        {
            progress?.Report(new(0, 0, "未发现相同大小的候选大文件"));
            return [];
        }

        var processed = 0;
        var quickBuckets = new List<IReadOnlyList<ScanNode>>();
        foreach (var sizeGroup in sizeGroups)
        {
            token.ThrowIfCancellationRequested();
            var quickMap = new Dictionary<string, List<ScanNode>>(StringComparer.Ordinal);
            foreach (var node in sizeGroup)
            {
                token.ThrowIfCancellationRequested();
                processed++;
                progress?.Report(new(processed, totalFiles, $"正在抽样比对 {node.Name}…"));
                var sig = TryComputeQuickSignature(node.Path, sizeGroup.Key);
                if (sig == null) continue;
                if (!quickMap.TryGetValue(sig, out var list))
                {
                    list = [];
                    quickMap[sig] = list;
                }
                list.Add(node);
            }
            foreach (var bucket in quickMap.Values.Where(l => l.Count >= 2))
                quickBuckets.Add(bucket);
        }

        var fullVerifyTotal = quickBuckets.Sum(b => b.Count);
        var verifiedProcessed = 0;
        var results = new List<DuplicateGroup>();
        foreach (var bucket in quickBuckets)
        {
            var shaGroups = new Dictionary<string, List<ScanNode>>(StringComparer.Ordinal);
            long size = 0;
            foreach (var node in bucket)
            {
                token.ThrowIfCancellationRequested();
                verifiedProcessed++;
                progress?.Report(new(verifiedProcessed, Math.Max(1, fullVerifyTotal), $"正在精确校验 SHA-256：{node.Name}…"));
                var sha = TryComputeFullSha256(node.Path, token);
                if (sha == null) continue;
                size = node.Bytes;
                if (!shaGroups.TryGetValue(sha, out var list))
                {
                    list = [];
                    shaGroups[sha] = list;
                }
                list.Add(node);
            }
            foreach (var kvp in shaGroups.Where(kv => kv.Value.Count >= 2))
            {
                var ordered = kvp.Value
                    .OrderBy(n => PathDepth(n.Path))
                    .ThenBy(n => n.LastWriteUtc ?? DateTimeOffset.MaxValue)
                    .ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                results.Add(new(0, kvp.Key, size, ordered));
            }
        }

        var sorted = results.OrderByDescending(g => g.ReclaimableBytes).ToArray();
        var numbered = new List<DuplicateGroup>(sorted.Length);
        for (var i = 0; i < sorted.Length; i++)
            numbered.Add(sorted[i] with { GroupNumber = i + 1 });
        return numbered;
    }

    public static IReadOnlyList<DiskListItem> FlattenDuplicates(IReadOnlyList<DuplicateGroup> groups)
    {
        var items = new List<DiskListItem>();
        foreach (var group in groups)
        {
            for (var i = 0; i < group.Files.Count; i++)
            {
                var file = group.Files[i];
                var isPrimary = i == 0;
                var badge = isPrimary ? $"第 {group.GroupNumber} 组 · 建议保留" : $"第 {group.GroupNumber} 组 · 重复副本";
                var kind = isPrimary ? "safe" : "warn";
                var subtitle = $"{ShortParent(file.Path)}  ·  同内容共 {group.Files.Count} 份（可省 {Format.Bytes(group.ReclaimableBytes)}）";
                items.Add(new(file, file.Name, subtitle, badge, kind, group.GroupNumber, isPrimary));
            }
        }
        return items;
    }

    public static int CountRemainingDiskCopies(DuplicateGroup group, string excludingPath)
    {
        var fullExcluded = Path.GetFullPath(excludingPath);
        int remaining = 0;
        foreach (var file in group.Files)
        {
            if (Path.GetFullPath(file.Path).Equals(fullExcluded, StringComparison.OrdinalIgnoreCase))
                continue;
            if (File.Exists(file.Path))
                remaining++;
        }
        return remaining;
    }

    private static bool IsRecentLarge(ScanNode node, DateTimeOffset cutoff, long minBytes)
    {
        if (node.Bytes < minBytes) return false;
        var writeTime = node.LastWriteUtc;
        if (writeTime == null)
        {
            try
            {
                if (!File.Exists(node.Path)) return false;
                writeTime = new DateTimeOffset(File.GetLastWriteTimeUtc(node.Path), TimeSpan.Zero);
                node.LastWriteUtc = writeTime;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        return writeTime >= cutoff;
    }

    private static string? TryComputeQuickSignature(string path, long expectedSize)
    {
        const int chunk = 64 * 1024;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, chunk);
            if (stream.Length != expectedSize) return null;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> lenBytes = stackalloc byte[8];
            BitConverter.TryWriteBytes(lenBytes, stream.Length);
            hasher.AppendData(lenBytes);

            var buffer = new byte[chunk];
            if (stream.Length <= chunk * 3L)
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    hasher.AppendData(buffer.AsSpan(0, read));
            }
            else
            {
                ReadSlice(stream, 0, buffer, chunk, hasher);
                ReadSlice(stream, (stream.Length - chunk) / 2, buffer, chunk, hasher);
                ReadSlice(stream, stream.Length - chunk, buffer, chunk, hasher);
            }
            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ReadSlice(FileStream stream, long offset, byte[] buffer, int count, IncrementalHash hasher)
    {
        stream.Position = offset;
        int total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read == 0) break;
            total += read;
        }
        hasher.AppendData(buffer.AsSpan(0, total));
    }

    private static string? TryComputeFullSha256(string path, CancellationToken token)
    {
        const int bufferSize = 1024 * 1024;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[bufferSize];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hasher.AppendData(buffer.AsSpan(0, read));
            }
            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int PathDepth(string path) =>
        path.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);

    private static string ShortParent(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? path;
        return dir.Length <= 42 ? dir : "…" + dir[^40..];
    }

    private static (string Text, string Kind) SimplifyBadge(ScanNode node, string verdict)
    {
        if (node.LinkTarget != null || verdict == "已外迁联接")
            return ("已无感搬走", "safe");
        return verdict switch
        {
            "可清理缓存" or "关闭 IDE 后可清理" => ("可安全清理", "safe"),
            "确认不需要的内容后可删除" => ("按需可删", "warn"),
            "按需清理或搬家" => ("可清或搬家", "warn"),
            "建议通过微信迁移或清理" => ("建议迁移", "warn"),
            "不用该工具时再处理" => ("按需处理", "warn"),
            "不再使用环境时可移除" => ("按需可删", "warn"),
            "按需删除" or "确认后可删除" or "需确认用途" or "需确认内容" => (verdict, "warn"),
            "通过系统设置处理" => ("系统管理", "danger"),
            "建议保留" or "建议卸载软件" => (verdict, "danger"),
            _ => (verdict, "info")
        };
    }
}
