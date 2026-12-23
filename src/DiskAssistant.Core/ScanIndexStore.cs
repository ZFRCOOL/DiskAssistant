using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DiskAssistant.Core;

public record SavedScan(TreeScanResult Result, NtfsSnapshot? Native, string VolumeIdentity);

public sealed class ScanIndexStore(Func<string> pathResolver)
{
    private readonly bool multiDriveDirectoryMode;

    private ScanIndexStore(Func<string> directoryResolver, bool multiDriveDirectoryMode) : this(directoryResolver)
    {
        this.multiDriveDirectoryMode = multiDriveDirectoryMode;
    }

    public static ScanIndexStore ForDirectory(Func<string> directoryResolver) => new(directoryResolver, true);

    public ScanIndexStore(string databasePath) : this(() => databasePath) { }
    public string CurrentPath => pathResolver();
    public static string DefaultPath => AppSettings.ResolveIndexPath();

    private static readonly string[] SidecarSuffixes = ["-wal", "-shm", "-journal", ".preview"];
    private const int PreviewFormatVersion = 1;
    private const int PreviewMagic = 0x56504144; // "DAPV"
    private const int PreviewMaxLevel2PerTop = 16;
    private const int PreviewMaxLevel3PerLevel2 = 10;

    public static long GetIndexSizeBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return 0;
        var total = new FileInfo(path).Length;
        foreach (var suffix in SidecarSuffixes)
        {
            var sidecar = path + suffix;
            if (File.Exists(sidecar)) total += new FileInfo(sidecar).Length;
        }
        return total;
    }

    public static long GetAllIndexSizeBytes(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
        long total = 0;
        foreach (var db in Directory.EnumerateFiles(directory, "scan-index*.sqlite3"))
            total += GetIndexSizeBytes(db);
        return total;
    }

    public static bool ClearIndex(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        SqliteConnection.ClearAllPools();
        var existed = false;
        if (File.Exists(path))
        {
            File.Delete(path);
            existed = true;
        }
        foreach (var suffix in SidecarSuffixes)
        {
            var candidate = path + suffix;
            if (File.Exists(candidate))
                File.Delete(candidate);
        }
        return existed;
    }

    public static int ClearAllIndexes(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
        SqliteConnection.ClearAllPools();
        int removed = 0;
        foreach (var db in Directory.GetFiles(directory, "scan-index*.sqlite3"))
        {
            if (ClearIndex(db)) removed++;
        }
        return removed;
    }

    public static string RelocateIndex(string sourcePath, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Path.IsPathFullyQualified(targetDirectory))
            throw new ArgumentException("目标目录必须是有效的绝对路径。", nameof(targetDirectory));
        var normalizedTargetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        Directory.CreateDirectory(normalizedTargetDir);
        var destPath = Path.Combine(normalizedTargetDir, Path.GetFileName(sourcePath));
        var normalizedSource = Path.GetFullPath(sourcePath);
        if (normalizedSource.Equals(destPath, StringComparison.OrdinalIgnoreCase))
            return destPath;
        SqliteConnection.ClearAllPools();
        if (File.Exists(normalizedSource))
        {
            var tempDest = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.Copy(normalizedSource, tempDest, true);
            if (new FileInfo(tempDest).Length != new FileInfo(normalizedSource).Length)
            {
                File.Delete(tempDest);
                throw new IOException("索引文件复制校验失败，已保留原索引。");
            }
            File.Move(tempDest, destPath, true);
            ClearIndex(normalizedSource);
        }
        return destPath;
    }

    public static string RelocateAllIndexes(string sourceDirectory, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Path.IsPathFullyQualified(targetDirectory))
            throw new ArgumentException("目标目录必须是有效的绝对路径。", nameof(targetDirectory));
        var normalizedTargetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        Directory.CreateDirectory(normalizedTargetDir);
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            return normalizedTargetDir;
        var normalizedSourceDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        if (normalizedSourceDir.Equals(normalizedTargetDir, StringComparison.OrdinalIgnoreCase))
            return normalizedTargetDir;
        SqliteConnection.ClearAllPools();
        foreach (var db in Directory.GetFiles(normalizedSourceDir, "scan-index*.sqlite3"))
            RelocateIndex(db, normalizedTargetDir);
        return normalizedTargetDir;
    }

    public SavedScan? LoadPreview(string? root = null, IReadOnlyList<InstalledApp>? applications = null)
    {
        if (!multiDriveDirectoryMode)
            return LoadPreviewFromFile(CurrentPath, root, applications);

        var dir = CurrentPath;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

        if (!string.IsNullOrWhiteSpace(root))
        {
            var specific = AppSettings.ResolveIndexPathForRootInDirectory(dir, root);
            var loaded = LoadPreviewFromFile(specific, root, applications);
            if (loaded != null) return loaded;

            var legacy = Path.Combine(dir, "scan-index.sqlite3");
            if (!legacy.Equals(specific, StringComparison.OrdinalIgnoreCase))
                return LoadPreviewFromFile(legacy, root, applications);
            return null;
        }

        foreach (var candidate in Directory.GetFiles(dir, "scan-index*.sqlite3")
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var loaded = LoadPreviewFromFile(candidate, null, applications);
            if (loaded != null) return loaded;
        }
        return null;
    }

    public SavedScan? Load(string? root = null, IReadOnlyList<InstalledApp>? applications = null, CancellationToken token = default, bool includeNative = true)
    {
        if (!multiDriveDirectoryMode)
            return LoadFromFile(CurrentPath, root, applications, token, includeNative);

        var dir = CurrentPath;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

        if (!string.IsNullOrWhiteSpace(root))
        {
            var specific = AppSettings.ResolveIndexPathForRootInDirectory(dir, root);
            var loaded = LoadFromFile(specific, root, applications, token, includeNative);
            if (loaded != null) return loaded;

            var legacy = Path.Combine(dir, "scan-index.sqlite3");
            if (!legacy.Equals(specific, StringComparison.OrdinalIgnoreCase))
                return LoadFromFile(legacy, root, applications, token, includeNative);
            return null;
        }

        foreach (var candidate in Directory.GetFiles(dir, "scan-index*.sqlite3")
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var loaded = LoadFromFile(candidate, null, applications, token, includeNative);
            if (loaded != null) return loaded;
        }
        return null;
    }

    private static SavedScan? LoadFromFile(string databasePath, string? root, IReadOnlyList<InstalledApp>? applications, CancellationToken token, bool includeNative = true)
    {
        if (!File.Exists(databasePath)) return null;
        try
        {
            using var connection = Open(databasePath, SqliteOpenMode.ReadOnly);
            ApplyReadPragmas(connection);
            using var transaction = connection.BeginTransaction();
            using var header = connection.CreateCommand();
            header.Transaction = transaction;
            header.CommandText = "SELECT root,volume,scanned,method,scope,native_volume,journal,usn,version FROM snapshot WHERE version IN (3, 4)";
            using var reader = header.ExecuteReader();
            if (!reader.Read()) return null;
            var savedRoot = reader.GetString(0);
            if (root != null && !SameRoot(savedRoot, root)) return null;
            if (!Directory.Exists(savedRoot)) return null;
            var identity = reader.GetString(1);
            if (identity != GetVolumeIdentity(savedRoot)) return null;
            var scanned = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
            var method = reader.GetString(3);
            var scope = reader.GetString(4);
            var nativeVolume = reader.IsDBNull(5) ? null : reader.GetString(5);
            var journal = ulong.Parse(reader.GetString(6), CultureInfo.InvariantCulture);
            var usn = reader.GetInt64(7);
            var version = reader.GetInt32(8);
            reader.Close();

            var capacity = 0;
            using (var countCmd = connection.CreateCommand())
            {
                countCmd.Transaction = transaction;
                countCmd.CommandText = "SELECT COALESCE(MAX(ordinal) + 1, 0) FROM nodes";
                capacity = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (capacity < 0) capacity = 0;
            }

            var appsList = applications ?? [];
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = version >= 4
                ? "SELECT parent,path,directory,bytes,allocated,identity,shared,skipped,own_allocated,link_target,last_write FROM nodes ORDER BY ordinal"
                : "SELECT parent,path,directory,bytes,allocated,identity,shared,skipped,own_allocated,link_target FROM nodes ORDER BY ordinal";
            using var rows = command.ExecuteReader();
            var nodes = new List<ScanNode>(capacity);
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var parentIndex = rows.GetInt32(0);
                var path = rows.GetString(1);
                ReadOnlySpan<char> fileNameSpan = default;
                ScanNode? parent = null;
                if (nodes.Count == 0)
                {
                    if (parentIndex != -1 || !SameRoot(path, savedRoot))
                        throw new InvalidDataException("保存的目录关系无效");
                }
                else
                {
                    if (parentIndex < 0 || parentIndex >= nodes.Count)
                        throw new InvalidDataException("保存的目录关系无效");
                    parent = nodes[parentIndex];
                    if (!parent.IsDirectory)
                        throw new InvalidDataException("保存的目录关系无效");
                    if (!IsDirectChildPath(path.AsSpan(), parent.Path.AsSpan(), out fileNameSpan))
                    {
                        if (!SameRoot(Path.GetDirectoryName(path) ?? "", parent.Path))
                            throw new InvalidDataException("保存的目录关系无效");
                    }
                }

                var isDirectory = rows.GetBoolean(2);
                var bytes = rows.GetInt64(3);
                var alloc = rows.IsDBNull(4) ? (long?)null : rows.GetInt64(4);
                var isShared = rows.GetBoolean(6);
                var ownSkipped = rows.GetInt32(7);
                if (bytes < 0 || alloc < 0 || ownSkipped < 0)
                    throw new InvalidDataException("保存的大小无效");

                ulong fileHi = 0, fileLo = 0;
                if (!isDirectory && !rows.IsDBNull(5))
                    ScanNode.ParseIdentity(rows.GetString(5).AsSpan(), out fileHi, out fileLo);

                var ownAllocated = rows.IsDBNull(8) ? (long?)null : rows.GetInt64(8);
                var linkTarget = rows.IsDBNull(9) ? null : rows.GetString(9);
                var lastWriteTicks = version >= 4 && !rows.IsDBNull(10) ? rows.GetInt64(10) : 0L;

                var nameOrPath = (isDirectory || parent == null)
                    ? path
                    : (!fileNameSpan.IsEmpty ? fileNameSpan.ToString() : Path.GetFileName(path));

                var node = ScanNode.CreateFromCache(
                    nameOrPath,
                    isDirectory,
                    parent,
                    appsList,
                    bytes,
                    alloc,
                    !isDirectory && !isShared ? alloc : null,
                    ownAllocated,
                    fileHi,
                    fileLo,
                    isShared,
                    ownSkipped,
                    linkTarget,
                    lastWriteTicks);
                parent?.Add(node);
                nodes.Add(node);
            }
            rows.Close();
            if (nodes.Count == 0 || !nodes[0].IsDirectory) return null;
            TreeScanner.AggregateFromCache(nodes);
            var result = new TreeScanResult(nodes[0], false, TimeSpan.Zero)
                { FromCache = true, ScannedUtc = scanned, Method = method, AllocationScope = scope };
            if (!IsPreviewFresh(databasePath, identity))
                TrySavePreview(databasePath, result, identity);
            NtfsSnapshot? native = null;
            if (includeNative && nativeVolume != null)
            {
                command.CommandText = "SELECT id,parent,name,attributes,bytes,allocated FROM native_records ORDER BY ordinal";
                using var records = command.ExecuteReader();
                var entries = new List<NtfsRecord>();
                while (records.Read())
                {
                    token.ThrowIfCancellationRequested();
                    entries.Add(new(ulong.Parse(records.GetString(0), CultureInfo.InvariantCulture),
                        ulong.Parse(records.GetString(1), CultureInfo.InvariantCulture), records.GetString(2),
                        (FileAttributes)records.GetInt32(3), records.GetInt64(4), records.IsDBNull(5) ? null : records.GetInt64(5)));
                }
                native = new(savedRoot, nativeVolume, journal, usn, entries);
            }
            return new(result, native, identity);
        }
        catch (Exception error) when (error is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException or FormatException or ArgumentException or OverflowException)
        { return null; }
    }

    public void Save(TreeScanResult result, NtfsSnapshot? native, CancellationToken token = default)
    {
        if (result.Canceled) return;
        var databasePath = multiDriveDirectoryMode
            ? AppSettings.ResolveIndexPathForRootInDirectory(CurrentPath, result.Root.Path)
            : CurrentPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        try { Write(databasePath, result, native, token); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
        {
            // Preserve the unreadable cache for diagnosis and let the completed scan replace it.
            File.Move(databasePath, databasePath + ".corrupt-" + Guid.NewGuid().ToString("N"));
            Write(databasePath, result, native, token);
        }

        if (multiDriveDirectoryMode)
            TryCleanupMatchingLegacyIndex(databasePath, result.Root.Path);

        try
        {
            TrySavePreview(databasePath, result, GetVolumeIdentity(result.Root.Path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void UpdateNodesOnly(TreeScanResult result, CancellationToken token = default)
    {
        if (result.Canceled) return;
        var databasePath = multiDriveDirectoryMode
            ? AppSettings.ResolveIndexPathForRootInDirectory(CurrentPath, result.Root.Path)
            : CurrentPath;
        if (!File.Exists(databasePath))
        {
            Save(result, null, token);
            return;
        }
        try
        {
            using var connection = Open(databasePath, SqliteOpenMode.ReadWrite);
            using var transaction = connection.BeginTransaction();
            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "SELECT root FROM snapshot WHERE version=4";
                var savedRoot = check.ExecuteScalar() as string;
                if (savedRoot == null || !SameRoot(savedRoot, result.Root.Path))
                {
                    transaction.Dispose();
                    connection.Close();
                    Save(result, null, token);
                    return;
                }
            }
            using (var updateHeader = connection.CreateCommand())
            {
                updateHeader.Transaction = transaction;
                updateHeader.CommandText = "UPDATE snapshot SET scanned=$scanned,method=$method,scope=$scope";
                updateHeader.Parameters.AddWithValue("$scanned", result.ScannedUtc.ToString("O"));
                updateHeader.Parameters.AddWithValue("$method", result.Method);
                updateHeader.Parameters.AddWithValue("$scope", result.AllocationScope);
                updateHeader.ExecuteNonQuery();
            }
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    DROP TABLE IF EXISTS nodes;
                    CREATE TABLE nodes(ordinal INTEGER PRIMARY KEY,parent INTEGER,path TEXT,directory INTEGER,bytes INTEGER,allocated INTEGER,identity TEXT,shared INTEGER,skipped INTEGER,own_allocated INTEGER,link_target TEXT,last_write INTEGER);
                    """;
                command.ExecuteNonQuery();
                WriteNodes(command, result.Root, token);
            }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            try
            {
                TrySavePreview(databasePath, result, GetVolumeIdentity(result.Root.Path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (SqliteException)
        {
            Save(result, null, token);
        }
    }

    private static void TryCleanupMatchingLegacyIndex(string savedPath, string savedRoot)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(savedPath));
            if (string.IsNullOrEmpty(dir)) return;
            var legacyPath = Path.Combine(dir, "scan-index.sqlite3");
            if (legacyPath.Equals(savedPath, StringComparison.OrdinalIgnoreCase) || !File.Exists(legacyPath)) return;

            string? legacyRoot = null;
            using (var conn = Open(legacyPath, SqliteOpenMode.ReadOnly))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT root FROM snapshot WHERE version IN (3, 4) LIMIT 1";
                legacyRoot = cmd.ExecuteScalar() as string;
            }
            if (!string.IsNullOrEmpty(legacyRoot) && SameRoot(legacyRoot, savedRoot))
                ClearIndex(legacyPath);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { }
    }

    private static void Write(string databasePath, TreeScanResult result, NtfsSnapshot? native, CancellationToken token)
    {
        using var connection = Open(databasePath, SqliteOpenMode.ReadWriteCreate);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DROP TABLE IF EXISTS snapshot; DROP TABLE IF EXISTS nodes; DROP TABLE IF EXISTS native_records;
            CREATE TABLE snapshot(version INTEGER,root TEXT,volume TEXT,scanned TEXT,method TEXT,scope TEXT,native_volume TEXT,journal TEXT,usn INTEGER);
            CREATE TABLE nodes(ordinal INTEGER PRIMARY KEY,parent INTEGER,path TEXT,directory INTEGER,bytes INTEGER,allocated INTEGER,identity TEXT,shared INTEGER,skipped INTEGER,own_allocated INTEGER,link_target TEXT,last_write INTEGER);
            CREATE TABLE native_records(ordinal INTEGER PRIMARY KEY,id TEXT,parent TEXT,name TEXT,attributes INTEGER,bytes INTEGER,allocated INTEGER);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO snapshot VALUES(4,$root,$volume,$scanned,$method,$scope,$native,$journal,$usn)";
        command.Parameters.AddWithValue("$root", result.Root.Path);
        command.Parameters.AddWithValue("$volume", GetVolumeIdentity(result.Root.Path));
        command.Parameters.AddWithValue("$scanned", result.ScannedUtc.ToString("O"));
        command.Parameters.AddWithValue("$method", result.Method);
        command.Parameters.AddWithValue("$scope", result.AllocationScope);
        command.Parameters.AddWithValue("$native", (object?)native?.VolumeIdentity ?? DBNull.Value);
        command.Parameters.AddWithValue("$journal", (native?.JournalId ?? 0).ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$usn", native?.NextUsn ?? 0);
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        WriteNodes(command, result.Root, token);
        command.Parameters.Clear();
        command.CommandText = "INSERT INTO native_records VALUES($ordinal,$id,$parent,$name,$attributes,$bytes,$allocated)";
        foreach (var name in new[] { "$ordinal", "$id", "$parent", "$name", "$attributes", "$bytes", "$allocated" })
            command.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        command.Prepare();
        var ordinal = 0;
        foreach (var entry in native?.Records ?? [])
        {
            token.ThrowIfCancellationRequested();
            command.Parameters[0].Value = ordinal++;
            command.Parameters[1].Value = entry.Id.ToString(CultureInfo.InvariantCulture);
            command.Parameters[2].Value = entry.ParentId.ToString(CultureInfo.InvariantCulture);
            command.Parameters[3].Value = entry.Name;
            command.Parameters[4].Value = (int)entry.Attributes;
            command.Parameters[5].Value = entry.Bytes;
            command.Parameters[6].Value = (object?)entry.AllocatedBytes ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    private static void WriteNodes(SqliteCommand command, ScanNode root, CancellationToken token)
    {
        command.Parameters.Clear();
        command.CommandText = "INSERT INTO nodes VALUES($ordinal,$parent,$path,$directory,$bytes,$allocated,$identity,$shared,$skipped,$own,$link,$lastWrite)";
        foreach (var name in new[] { "$ordinal", "$parent", "$path", "$directory", "$bytes", "$allocated", "$identity", "$shared", "$skipped", "$own", "$link", "$lastWrite" })
            command.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        command.Prepare();
        var pending = new Stack<(ScanNode Node, int Parent)>();
        pending.Push((root, -1));
        var ordinal = 0;
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            var node = item.Node;
            command.Parameters[0].Value = ordinal;
            command.Parameters[1].Value = item.Parent;
            command.Parameters[2].Value = node.Path;
            command.Parameters[3].Value = node.IsDirectory;
            command.Parameters[4].Value = node.Bytes;
            command.Parameters[5].Value = (object?)node.AllocatedBytes ?? DBNull.Value;
            command.Parameters[6].Value = (object?)node.FileIdentity ?? DBNull.Value;
            command.Parameters[7].Value = node.SharedAllocation;
            command.Parameters[8].Value = node.OwnSkipped;
            command.Parameters[9].Value = (object?)node.OwnAllocatedBytes ?? DBNull.Value;
            command.Parameters[10].Value = (object?)node.LinkTarget ?? DBNull.Value;
            command.Parameters[11].Value = node.LastWriteUtc is { } lw ? lw.UtcTicks : DBNull.Value;
            command.ExecuteNonQuery();
            foreach (var child in node.Children) pending.Push((child, ordinal));
            ordinal++;
        }
    }

    private static SqliteConnection Open(string databasePath, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = databasePath, Mode = mode, Pooling = false, DefaultTimeout = 5 }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static bool IsPreviewFresh(string databasePath, string volumeIdentity)
    {
        var previewPath = databasePath + ".preview";
        if (!File.Exists(databasePath) || !File.Exists(previewPath)) return false;
        try
        {
            var dbInfo = new FileInfo(databasePath);
            using var stream = new FileStream(previewPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);
            if (reader.ReadInt32() != PreviewMagic) return false;
            if (reader.ReadInt32() != PreviewFormatVersion) return false;
            _ = reader.ReadString(); // rootPath
            var savedVol = reader.ReadString();
            var dbLen = reader.ReadInt64();
            var dbTicks = reader.ReadInt64();
            return savedVol == volumeIdentity && dbLen == dbInfo.Length && dbTicks == dbInfo.LastWriteTimeUtc.Ticks;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return false;
        }
    }

    internal static void TrySavePreview(string databasePath, TreeScanResult result, string volumeIdentity)
    {
        if (result.Canceled || result.IsPreview || !File.Exists(databasePath)) return;
        var previewPath = databasePath + ".preview";
        var tempPath = previewPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dbInfo = new FileInfo(databasePath);
            var nodes = new List<(int ParentIndex, ScanNode Node, int Depth)>();
            nodes.Add((-1, result.Root, 0));

            var topChildren = result.Root.Children.OrderByDescending(c => c.Bytes).ToArray();
            for (var i = 0; i < topChildren.Length; i++)
            {
                var l1 = topChildren[i];
                var l1Idx = nodes.Count;
                nodes.Add((0, l1, 1));
                if (!l1.IsDirectory || l1.LinkTarget != null || l1.Children.Count == 0) continue;

                var l2Children = l1.Children.OrderByDescending(c => c.Bytes).Take(PreviewMaxLevel2PerTop).ToArray();
                for (var j = 0; j < l2Children.Length; j++)
                {
                    var l2 = l2Children[j];
                    var l2Idx = nodes.Count;
                    nodes.Add((l1Idx, l2, 2));
                    if (!l2.IsDirectory || l2.LinkTarget != null || l2.Children.Count == 0) continue;

                    var l3Children = l2.Children.OrderByDescending(c => c.Bytes).Take(PreviewMaxLevel3PerLevel2).ToArray();
                    for (var k = 0; k < l3Children.Length; k++)
                        nodes.Add((l2Idx, l3Children[k], 3));
                }
            }

            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: false))
            {
                writer.Write(PreviewMagic);
                writer.Write(PreviewFormatVersion);
                writer.Write(result.Root.Path);
                writer.Write(volumeIdentity);
                writer.Write(dbInfo.Length);
                writer.Write(dbInfo.LastWriteTimeUtc.Ticks);
                writer.Write(result.ScannedUtc.UtcTicks);
                writer.Write(result.Method ?? "");
                writer.Write(result.AllocationScope ?? "");
                writer.Write(nodes.Count);

                for (var i = 0; i < nodes.Count; i++)
                {
                    var (parentIdx, node, depth) = nodes[i];
                    writer.Write(parentIdx);
                    writer.Write(node.IsDirectory || parentIdx < 0 ? node.Path : node.Name);
                    writer.Write(node.IsDirectory);
                    writer.Write(node.Bytes);
                    writer.Write(node.FileCount);
                    writer.Write(node.AllocatedBytes.HasValue);
                    if (node.AllocatedBytes is { } alloc) writer.Write(alloc);
                    writer.Write(node.Skipped);
                    writer.Write(node.LinkTarget ?? "");

                    var hasComp = depth == 1 && node.IsDirectory && node.LinkTarget == null && node.Bytes > 0 && node.Composition != null;
                    writer.Write(hasComp);
                    if (hasComp)
                    {
                        var sizes = node.Composition!.CopySizes();
                        for (var s = 0; s < sizes.Length; s++)
                            writer.Write(sizes[s]);
                    }
                }
            }

            File.Move(tempPath, previewPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static SavedScan? LoadPreviewFromFile(string databasePath, string? root, IReadOnlyList<InstalledApp>? applications)
    {
        var previewPath = databasePath + ".preview";
        if (!File.Exists(databasePath) || !File.Exists(previewPath)) return null;
        try
        {
            var dbInfo = new FileInfo(databasePath);
            using var stream = new FileStream(previewPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);
            if (reader.ReadInt32() != PreviewMagic) return null;
            if (reader.ReadInt32() != PreviewFormatVersion) return null;

            var savedRoot = reader.ReadString();
            if (root != null && !SameRoot(savedRoot, root)) return null;
            if (!Directory.Exists(savedRoot)) return null;

            var savedVolume = reader.ReadString();
            var dbLen = reader.ReadInt64();
            var dbTicks = reader.ReadInt64();
            if (dbLen != dbInfo.Length || dbTicks != dbInfo.LastWriteTimeUtc.Ticks) return null;
            if (savedVolume != GetVolumeIdentity(savedRoot)) return null;

            var scannedTicks = reader.ReadInt64();
            var method = reader.ReadString();
            var scope = reader.ReadString();
            var count = reader.ReadInt32();
            if (count <= 0 || count > 20000) return null;

            var appsList = applications ?? [];
            var nodes = new List<ScanNode>(count);
            for (var i = 0; i < count; i++)
            {
                var parentIdx = reader.ReadInt32();
                var nameOrPath = reader.ReadString();
                var isDir = reader.ReadBoolean();
                var bytes = reader.ReadInt64();
                var fileCount = reader.ReadInt64();
                long? alloc = reader.ReadBoolean() ? reader.ReadInt64() : null;
                var skipped = reader.ReadInt32();
                var linkRaw = reader.ReadString();
                var linkTarget = linkRaw.Length > 0 ? linkRaw : null;

                FolderComposition? comp = null;
                if (reader.ReadBoolean())
                {
                    var sizes = new long[8];
                    for (var s = 0; s < 8; s++) sizes[s] = reader.ReadInt64();
                    comp = FolderComposition.FromSizes(sizes);
                }

                if ((i == 0 && (parentIdx != -1 || !isDir || !SameRoot(nameOrPath, savedRoot))) ||
                    (i > 0 && (parentIdx < 0 || parentIdx >= nodes.Count || !nodes[parentIdx].IsDirectory)))
                    return null;
                if (bytes < 0 || fileCount < 0 || skipped < 0) return null;

                var parent = parentIdx < 0 ? null : nodes[parentIdx];
                var node = ScanNode.CreatePreviewNode(nameOrPath, isDir, parent, appsList, bytes, fileCount, alloc, skipped, linkTarget, comp);
                parent?.Add(node);
                nodes.Add(node);
            }

            return new SavedScan(
                new TreeScanResult(nodes[0], false, TimeSpan.Zero)
                {
                    FromCache = true,
                    IsPreview = true,
                    ScannedUtc = new DateTimeOffset(scannedTicks, TimeSpan.Zero),
                    Method = method,
                    AllocationScope = scope
                },
                Native: null,
                savedVolume);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException or ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static void ApplyReadPragmas(SqliteConnection connection)
    {
        try
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA mmap_size = 536870912; PRAGMA cache_size = -32768; PRAGMA temp_store = MEMORY;";
            pragma.ExecuteNonQuery();
        }
        catch (SqliteException) { }
    }

    internal static bool IsDirectChildPath(ReadOnlySpan<char> childPath, ReadOnlySpan<char> parentPath, out ReadOnlySpan<char> fileName)
    {
        fileName = default;
        if (childPath.IsEmpty || parentPath.IsEmpty) return false;

        var parentTrimmed = parentPath.TrimEnd(['\\', '/']);
        if (parentTrimmed.IsEmpty) return false;

        var childTrimmed = childPath.TrimEnd(['\\', '/']);
        if (childTrimmed.Length <= parentTrimmed.Length + 1) return false;
        if (!childTrimmed[..parentTrimmed.Length].Equals(parentTrimmed, StringComparison.OrdinalIgnoreCase)) return false;

        var sep = childTrimmed[parentTrimmed.Length];
        if (sep != '\\' && sep != '/') return false;

        var rest = childTrimmed[(parentTrimmed.Length + 1)..];
        if (rest.IsEmpty || rest.IndexOfAny('\\', '/') >= 0) return false;
        if (rest.SequenceEqual(".") || rest.SequenceEqual("..")) return false;

        fileName = rest;
        return true;
    }

    public static bool SameRoot(string first, string second) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
    internal static string GetVolumeIdentity(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path))!;
        return DirectoryEntries.VolumeIdentity(root) ?? throw new IOException("无法确认卷身份，扫描结果尚未保存。");
    }
}
