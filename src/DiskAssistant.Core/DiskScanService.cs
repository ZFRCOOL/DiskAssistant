using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace DiskAssistant.Core;

public sealed class DiskScanService(ScanIndexStore store)
{
    private TreeScanResult? currentResult;
    private string? currentVolumeIdentity;

    public void ClearLast()
    {
        currentResult = null;
        currentVolumeIdentity = null;
    }

    public TreeScanResult? Restore(IReadOnlyList<InstalledApp>? applications = null, CancellationToken token = default)
    {
        var loaded = store.Load(applications: applications, token: token, includeNative: false);
        if (loaded == null)
        {
            ClearLast();
            return null;
        }
        currentResult = loaded.Result;
        currentVolumeIdentity = loaded.VolumeIdentity;
        return currentResult;
    }

    public TreeScanResult? RestorePreview(IReadOnlyList<InstalledApp>? applications = null)
    {
        var loaded = store.LoadPreview(applications: applications);
        return loaded?.Result;
    }

    public TreeScanResult? TryLoadPreview(string root, IReadOnlyList<InstalledApp>? applications = null)
    {
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(root));
        var currentIdentity = driveRoot != null ? DirectoryEntries.VolumeIdentity(driveRoot) : null;
        if (currentResult != null &&
            ScanIndexStore.SameRoot(currentResult.Root.Path, root) &&
            (currentIdentity == null || currentVolumeIdentity == currentIdentity))
        {
            return currentResult;
        }
        return store.LoadPreview(root, applications)?.Result;
    }

    public TreeScanResult? TryLoadCached(string root, IReadOnlyList<InstalledApp>? applications = null, CancellationToken token = default)
    {
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(root));
        var currentIdentity = driveRoot != null ? DirectoryEntries.VolumeIdentity(driveRoot) : null;
        if (currentResult != null &&
            ScanIndexStore.SameRoot(currentResult.Root.Path, root) &&
            (currentIdentity == null || currentVolumeIdentity == currentIdentity))
        {
            return currentResult;
        }

        // Release previous drive tree before loading the next drive to keep RAM single-drive bounded.
        currentResult = null;
        currentVolumeIdentity = null;

        var loaded = store.Load(root, applications, token, includeNative: false);
        if (loaded == null) return null;
        currentResult = loaded.Result;
        currentVolumeIdentity = loaded.VolumeIdentity;
        return currentResult;
    }

    public void PersistUpdatedResult(TreeScanResult updated, CancellationToken token = default)
    {
        if (updated.Canceled) return;
        try
        {
            currentResult = updated;
            currentVolumeIdentity = ScanIndexStore.GetVolumeIdentity(updated.Root.Path);
            store.UpdateNodesOnly(updated, token);
        }
        catch (Exception error) when (error is OperationCanceledException or SqliteException or IOException or UnauthorizedAccessException) { }
    }

    public TreeScanResult Scan(string path, CancellationToken token, IProgress<ScanProgress>? progress = null,
        IReadOnlyList<InstalledApp>? applications = null, bool forceFull = false)
    {
        var clock = Stopwatch.StartNew();
        var root = Path.GetFullPath(path);
        var prevTree = currentResult != null && ScanIndexStore.SameRoot(currentResult.Root.Path, root) ? currentResult : null;
        NtfsSnapshot? native = null;
        var reason = "";
        TreeScanResult result;
        try
        {
            progress?.Report(new(0, 0, "正在准备扫描索引…"));
            var previous = store.Load(root, applications, token, includeNative: true);
            prevTree ??= previous?.Result;
            var prevNative = previous?.Native;
            previous = null;

            if (!forceFull && prevNative != null &&
                NtfsScanner.TryRefresh(prevNative, token, progress, out native, out reason))
            {
                prevNative = null;
                result = FromNative(native!, applications, token) with { Method = "NTFS USN 增量更新" };
            }
            else
            {
                prevNative = null;
                // Release old tree reference before constructing the new full tree so memory does not double.
                currentResult = null;
                prevTree = null;
                if (ScanIndexStore.SameRoot(root, Path.GetPathRoot(root)!) &&
                    NtfsScanner.TryScan(root, token, progress, out native, out reason))
                    result = FromNative(native!, applications, token) with { Method = "NTFS MFT 快速扫描" };
                else
                    result = TreeScanner.Scan(root, token, progress, applications) with { Note = reason };
            }
        }
        catch (OperationCanceledException)
        {
            return prevTree != null ? prevTree with { Canceled = true, Note = "更新已停止，保留上次扫描结果", Elapsed = clock.Elapsed } :
                new(new ScanNode(root, true, null, applications ?? []), true, clock.Elapsed) { Note = "扫描已停止" };
        }
        catch (InvalidDataException error)
        {
            native = null;
            result = TreeScanner.Scan(root, token, progress, applications) with { Note = "NTFS 索引验证失败，已使用目录扫描。" + error.Message };
        }
        result = result with { Elapsed = clock.Elapsed, ScannedUtc = DateTimeOffset.UtcNow };
        if (result.Canceled) return result;
        try
        {
            progress?.Report(new(result.Root.FileCount, result.Root.Bytes, "正在保存扫描索引…"));
            store.Save(result, native, token);
            native = null;
            currentResult = result;
            currentVolumeIdentity = ScanIndexStore.GetVolumeIdentity(root);
        }
        catch (OperationCanceledException) { result = result with { Note = result.Note + " 索引保存已停止，上次保存结果仍可恢复。" }; }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        { result = result with { Note = result.Note + " 扫描已完成，索引保存失败。" }; }
        return result with { Elapsed = clock.Elapsed };
    }

    internal static TreeScanResult FromNative(NtfsSnapshot snapshot, IReadOnlyList<InstalledApp>? applications, CancellationToken token)
    {
        var rootRecord = snapshot.Records.FirstOrDefault(r => (r.Id & 0x0000ffffffffffffUL) == 5 && (r.Attributes & FileAttributes.Directory) != 0)
            ?? throw new InvalidDataException("NTFS 根目录记录缺失");
        var directoryRecords = new Dictionary<ulong, NtfsRecord>();
        foreach (var record in snapshot.Records.Where(r => (r.Attributes & FileAttributes.Directory) != 0))
            if (!directoryRecords.TryAdd(record.Id, record)) throw new InvalidDataException("NTFS 目录身份重复");
        var connected = new HashSet<ulong> { rootRecord.Id };
        var emptyUnlinked = 0;
        foreach (var record in snapshot.Records)
        {
            token.ThrowIfCancellationRequested();
            if (record.Id == rootRecord.Id || connected.Contains(record.ParentId)) continue;
            var chain = new HashSet<ulong>();
            var parent = record.ParentId;
            while (!connected.Contains(parent))
            {
                if (!chain.Add(parent) || !directoryRecords.TryGetValue(parent, out var directory))
                {
                    if ((record.Attributes & FileAttributes.Directory) == 0 && record.Bytes == 0 && record.AllocatedBytes == 0)
                    {
                        emptyUnlinked++;
                        chain.Clear();
                        break;
                    }
                    throw new InvalidDataException("NTFS 目录关系不完整，需要重新扫描");
                }
                parent = directory.ParentId;
            }
            connected.UnionWith(chain);
        }
        var root = new ScanNode(snapshot.VolumeRoot, true, null, applications ?? [])
            { OwnAllocatedBytes = rootRecord.AllocatedBytes, Skipped = emptyUnlinked };
        var children = snapshot.Records.Where(r => r.Id != rootRecord.Id).ToLookup(r => r.ParentId);
        var pending = new Stack<(ScanNode Node, ulong Id)>();
        pending.Push((root, rootRecord.Id));
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            foreach (var record in children[item.Id])
            {
                token.ThrowIfCancellationRequested();
                if ((record.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var linkPath = Path.Combine(item.Node.Path, record.Name);
                    if ((record.Attributes & FileAttributes.Directory) != 0 && NtfsJunction.TryReadTarget(linkPath, out var linkTarget))
                    {
                        item.Node.Add(new ScanNode(linkPath, true, item.Node, applications ?? [])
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
                        item.Node.Skipped++;
                    }
                    continue;
                }
                bool directory = (record.Attributes & FileAttributes.Directory) != 0;
                var node = new ScanNode(Path.Combine(item.Node.Path, record.Name), directory, item.Node, applications ?? [])
                {
                    Bytes = directory ? 0 : record.Bytes,
                    FileCount = directory ? 0 : 1,
                    AllocatedBytes = record.AllocatedBytes,
                    OwnFileAllocatedBytes = directory ? null : record.AllocatedBytes,
                    OwnAllocatedBytes = directory ? record.AllocatedBytes : 0,
                    FileIdLow = directory ? 0UL : record.Id
                };
                item.Node.Add(node);
                if (directory) pending.Push((node, record.Id));
            }
        }
        TreeScanner.Aggregate(root);
        return new(root, false, TimeSpan.Zero)
        {
            AllocationScope = "文件与目录的数据流",
            Method = "NTFS MFT 快速扫描",
            Note = "结果为扫描期间的观察值，持续写入中的文件可能继续变化。" +
                (emptyUnlinked > 0 ? $" 已跳过 {emptyUnlinked} 个零逻辑大小、零分配空间的孤立文件入口。" : "") +
                (snapshot.JournalId == 0 ? " 此卷未启用 USN 日志，下次将执行完整扫描。" : "")
        };
    }
}
