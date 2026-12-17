using System.Globalization;

namespace DiskAssistant.Core;

public sealed class ScanNode
{
    private readonly string nameOrPath;
    private readonly List<ScanNode>? children;
    private readonly IReadOnlyList<InstalledApp> applications;
    private FileAssessment? assessment;
    private int skipped;
    private long allocatedBytes = -1;
    private long ownAllocatedBytes;
    private long ownFileAllocatedBytes = -1;
    private long lastWriteUtcTicks;
    private byte flags;

    internal ScanNode(string path, bool directory, ScanNode? parent, IReadOnlyList<InstalledApp> applications)
    {
        if (directory) flags |= 1;
        nameOrPath = (directory || parent == null) ? path : System.IO.Path.GetFileName(path);
        Parent = parent;
        this.applications = applications;
        if (directory) children = [];
    }

    public string Path => (IsDirectory || Parent == null) ? nameOrPath : System.IO.Path.Combine(Parent.Path, nameOrPath);
    public string Name => (IsDirectory || Parent == null)
        ? (System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(nameOrPath)) is { Length: > 0 } name ? name : nameOrPath)
        : nameOrPath;
    public bool IsDirectory => (flags & 1) != 0;
    public string? LinkTarget { get; internal set; }
    public string Kind => LinkTarget != null ? "目录联接" : (IsDirectory ? "文件夹" : "文件");
    public ScanNode? Parent { get; }
    public long Bytes { get; internal set; }
    public long? AllocatedBytes
    {
        get => allocatedBytes < 0 ? null : allocatedBytes;
        internal set => allocatedBytes = value ?? -1;
    }
    internal long? OwnAllocatedBytes
    {
        get => ownAllocatedBytes < 0 ? null : ownAllocatedBytes;
        set => ownAllocatedBytes = value ?? -1;
    }
    internal long? OwnFileAllocatedBytes
    {
        get => ownFileAllocatedBytes < 0 ? null : ownFileAllocatedBytes;
        set => ownFileAllocatedBytes = value ?? -1;
    }
    internal ulong FileIdHigh { get; set; }
    internal ulong FileIdLow { get; set; }
    public string? FileIdentity
    {
        get => (FileIdHigh != 0 || FileIdLow != 0) ? $"{FileIdHigh:X16}{FileIdLow:X16}" : null;
        internal set => ParseIdentity(value, out var hi, out var lo, this);
    }
    internal static void ParseIdentity(string? value, out ulong hi, out ulong lo, ScanNode? target = null)
    {
        hi = 0; lo = 0;
        if (!string.IsNullOrEmpty(value))
        {
            if (value.Length == 32 &&
                ulong.TryParse(value.AsSpan(0, 16), NumberStyles.HexNumber, null, out var parsedHi) &&
                ulong.TryParse(value.AsSpan(16, 16), NumberStyles.HexNumber, null, out var parsedLo))
            {
                hi = parsedHi;
                lo = parsedLo;
            }
            else if (ulong.TryParse(value, NumberStyles.HexNumber, null, out var single))
            {
                lo = single;
            }
        }
        if (target != null)
        {
            target.FileIdHigh = hi;
            target.FileIdLow = lo;
        }
    }
    public bool SharedAllocation
    {
        get => (flags & 2) != 0;
        internal set => flags = value ? (byte)(flags | 2) : (byte)(flags & ~2);
    }
    public DateTimeOffset? LastWriteUtc
    {
        get => lastWriteUtcTicks == 0 ? null : new DateTimeOffset(lastWriteUtcTicks, TimeSpan.Zero);
        internal set => lastWriteUtcTicks = value?.UtcTicks ?? 0;
    }
    public string AllocatedSizeText => AllocatedBytes is { } value ? Format.Bytes(value) + (SharedAllocation ? "（共享）" : "") : "未完整读取";
    public long FileCount { get; internal set; }
    internal int OwnSkipped { get; set; }
    public int Skipped
    {
        get => skipped;
        internal set { skipped = value; OwnSkipped = value; }
    }
    internal void SetTotalSkipped(int value) => skipped = value;
    public FolderComposition? Composition { get; internal set; }
    public IReadOnlyList<ScanNode> Children => children ?? (IReadOnlyList<ScanNode>)Array.Empty<ScanNode>();
    public IEnumerable<ScanNode> Directories => Children.Where(n => n.IsDirectory).OrderByDescending(n => n.Bytes);
    public string SizeText => Format.Bytes(Bytes);
    public double Percent => Parent?.Bytes > 0 ? Bytes * 100d / Parent.Bytes : 100;
    public string PercentText => Percent.ToString("F1") + "%";
    public FileAssessment Assessment
    {
        get
        {
            if (assessment != null) return assessment;
            if (LinkTarget != null)
            {
                return assessment = new(
                    $"已外迁或指向其他位置的目录联接（→ {LinkTarget}）",
                    "已外迁联接",
                    "此入口本身不占当前磁盘空间，实际数据保存在目标位置。直接删除联接会导致原软件找不到数据，如需撤回外迁请在「记录与恢复」操作。",
                    $"NTFS 目录联接指向 {LinkTarget}。",
                    "无需清理；如需迁回原位请前往「还原与工具」。");
            }
            var info = FileAnalyzer.Analyze(Path, IsDirectory, applications,
                IsDirectory ? Children.Where(n => !n.IsDirectory).Select(n => n.Name).ToArray() : null,
                IsDirectory ? Children.Where(n => n.IsDirectory).Select(n => n.Name).ToArray() : null);
            if (Composition != null && Bytes > 0)
                info = info.Purpose == "普通文件夹，内部用途需继续查看" ? Composition.Describe(FileCount) : info with { Evidence = info.Evidence + " 占用构成：" + Composition.Summary + "。" };
            return assessment = info;
        }
    }
    public string Purpose => Assessment.Purpose;
    public string Verdict => Skipped > 0 ? "扫描不完整，需确认" : Assessment.Verdict;
    internal void Add(ScanNode child) => children!.Add(child);
    internal void InvalidateAssessmentChain()
    {
        for (var cursor = this; cursor != null; cursor = cursor.Parent)
            cursor.assessment = null;
    }

    public bool RemoveChildAndRecalculate(ScanNode target)
    {
        if (target.Parent?.children == null) return false;
        var root = this;
        while (root.Parent != null) root = root.Parent;
        var cursor = target;
        while (cursor.Parent != null && !ReferenceEquals(cursor.Parent, root))
            cursor = cursor.Parent;
        if (!ReferenceEquals(cursor.Parent, root) && !ReferenceEquals(target.Parent, root))
            return false;

        if (!target.Parent.children.Remove(target)) return false;
        target.Parent.InvalidateAssessmentChain();
        TreeScanner.Aggregate(root);
        return true;
    }

    public bool ConvertToLinkAndRecalculate(ScanNode target, string linkTarget)
    {
        if (!target.IsDirectory) return false;
        var root = this;
        while (root.Parent != null) root = root.Parent;
        var cursor = target;
        while (cursor != null && !ReferenceEquals(cursor, root))
            cursor = cursor.Parent;
        if (cursor == null) return false;

        target.children?.Clear();
        target.LinkTarget = linkTarget;
        target.Bytes = 0;
        target.FileCount = 0;
        target.AllocatedBytes = 0;
        target.OwnAllocatedBytes = 0;
        target.OwnFileAllocatedBytes = 0;
        target.Skipped = 0;
        target.Composition = null;
        target.InvalidateAssessmentChain();
        TreeScanner.Aggregate(root);
        return true;
    }

    public IEnumerable<ScanNode> Descendants()
    {
        var pending = new Stack<ScanNode>(); pending.Push(this);
        while (pending.TryPop(out var item))
        {
            yield return item;
            foreach (var child in item.Children) pending.Push(child);
        }
    }
}

public record ScanProgress(long Files, long Bytes, string CurrentPath);
public record TreeScanResult(ScanNode Root, bool Canceled, TimeSpan Elapsed)
{
    public string Method { get; init; } = "目录批量扫描";
    public DateTimeOffset ScannedUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool FromCache { get; init; }
    public string Note { get; init; } = "";
    public string AllocationScope { get; init; } = "默认数据流";
}

public static class TreeScanner
{
    public static TreeScanResult Scan(string path, CancellationToken token, IProgress<ScanProgress>? progress = null, IReadOnlyList<InstalledApp>? applications = null)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("扫描位置不可用，请重新选择磁盘或文件夹。");
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("该位置为链接，请选择其实际所在目录。");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var reportClock = System.Diagnostics.Stopwatch.StartNew();
        var root = new ScanNode(full, true, null, applications ?? []);
        var pending = new Stack<ScanNode>(); pending.Push(root);
        long count = 0, bytes = 0;
        bool canceled = false;
        while (pending.TryPop(out var directory))
        {
            if (token.IsCancellationRequested) { canceled = true; break; }
            try
            {
                // Recheck each directory before traversal, including junctions discovered during the scan.
                if ((File.GetAttributes(directory.Path) & FileAttributes.ReparsePoint) != 0) { directory.Skipped++; continue; }
                foreach (var info in DirectoryEntries.Read(directory.Path, token))
                {
                    if (token.IsCancellationRequested) { canceled = true; break; }
                    try
                    {
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            if ((info.Attributes & FileAttributes.Directory) != 0 && NtfsJunction.TryReadTarget(info.Path, out var linkTarget))
                            {
                                directory.Add(new ScanNode(info.Path, true, directory, applications ?? [])
                                {
                                    LinkTarget = linkTarget,
                                    Bytes = 0,
                                    FileCount = 0,
                                    AllocatedBytes = 0,
                                    OwnAllocatedBytes = 0
                                });
                            }
                            else
                            {
                                directory.Skipped++;
                            }
                            continue;
                        }
                        var isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
                        var child = new ScanNode(info.Path, isDirectory, directory, applications ?? []) { LastWriteUtc = info.LastWriteUtc };
                        if (isDirectory) pending.Push(child);
                        else
                        {
                            child.Bytes = info.Bytes; child.FileCount = 1;
                            child.AllocatedBytes = info.AllocatedBytes;
                            child.OwnFileAllocatedBytes = info.AllocatedBytes;
                            child.FileIdHigh = info.FileIdHigh;
                            child.FileIdLow = info.FileIdLow;
                            count++; bytes += child.Bytes;
                        }
                        directory.Add(child);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { directory.Skipped++; }
                    if (reportClock.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new(count, bytes, directory.Path)); reportClock.Restart();
                    }
                }
            }
            catch (OperationCanceledException) { canceled = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { directory.Skipped++; }
            if (canceled) break;
        }
        Aggregate(root);
        if (canceled) root.AllocatedBytes = null;
        progress?.Report(new(count, bytes, full));
        return new(root, canceled, clock.Elapsed);
    }

    internal static void Aggregate(ScanNode root)
    {
        var directories = new List<ScanNode>();
        var identities = new HashSet<(ulong High, ulong Low)>();
        var pending = new Stack<ScanNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (node.IsDirectory)
            {
                directories.Add(node);
                // Stable name ordering makes allocation attribution deterministic for hard links without allocating paths.
                foreach (var child in node.Children.OrderByDescending(n => n.Name, StringComparer.Ordinal)) pending.Push(child);
            }
            else if (node.FileIdHigh != 0 || node.FileIdLow != 0)
            {
                node.SharedAllocation = false;
                if (node.OwnFileAllocatedBytes.HasValue)
                    node.AllocatedBytes = node.OwnFileAllocatedBytes;
                if (!identities.Add((node.FileIdHigh, node.FileIdLow)))
                {
                    node.SharedAllocation = true;
                    node.AllocatedBytes = 0;
                }
            }
        }
        for (var i = directories.Count - 1; i >= 0; i--)
        {
            var directory = directories[i];
            directory.Bytes = directory.Children.Sum(n => n.Bytes);
            directory.FileCount = directory.Children.Sum(n => n.FileCount);
            directory.SetTotalSkipped(directory.OwnSkipped + directory.Children.Sum(n => n.Skipped));
            directory.AllocatedBytes = directory.Skipped == 0 && directory.OwnAllocatedBytes.HasValue && directory.Children.All(n => n.AllocatedBytes.HasValue)
                ? checked(directory.OwnAllocatedBytes.Value + directory.Children.Sum(n => n.AllocatedBytes!.Value)) : null;
            directory.Composition = new FolderComposition();
            foreach (var child in directory.Children)
            {
                if (child.Composition != null) directory.Composition.Add(child.Composition);
                else if (!child.IsDirectory) directory.Composition.AddFile(child.Name, child.Bytes);
            }
        }
    }
}
