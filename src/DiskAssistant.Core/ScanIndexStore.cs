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

    public static long GetIndexSizeBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return 0;
        var total = new FileInfo(path).Length;
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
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
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            if (File.Exists(candidate))
            {
                File.Delete(candidate);
                if (candidate == path) existed = true;
            }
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

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = version >= 4
                ? "SELECT parent,path,directory,bytes,allocated,identity,shared,skipped,own_allocated,link_target,last_write FROM nodes ORDER BY ordinal"
                : "SELECT parent,path,directory,bytes,allocated,identity,shared,skipped,own_allocated,link_target FROM nodes ORDER BY ordinal";
            using var rows = command.ExecuteReader();
            var nodes = new List<ScanNode>();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var parentIndex = rows.GetInt32(0);
                var path = rows.GetString(1);
                if ((nodes.Count == 0 && (parentIndex != -1 || !SameRoot(path, savedRoot))) ||
                    (nodes.Count > 0 && (parentIndex < 0 || parentIndex >= nodes.Count ||
                     !nodes[parentIndex].IsDirectory || !SameRoot(Path.GetDirectoryName(path) ?? "", nodes[parentIndex].Path))))
                    throw new InvalidDataException("保存的目录关系无效");
                var parent = parentIndex < 0 ? null : nodes[parentIndex];
                var isDirectory = rows.GetBoolean(2);
                var alloc = rows.IsDBNull(4) ? (long?)null : rows.GetInt64(4);
                var isShared = rows.GetBoolean(6);
                DateTimeOffset? lastWrite = version >= 4 && !rows.IsDBNull(10)
                    ? new DateTimeOffset(rows.GetInt64(10), TimeSpan.Zero)
                    : null;
                ScanNode.ParseIdentity(rows.IsDBNull(5) ? null : rows.GetString(5), out var fileHi, out var fileLo);
                var node = new ScanNode(path, isDirectory, parent, applications ?? [])
                {
                    Bytes = rows.GetInt64(3),
                    AllocatedBytes = alloc,
                    OwnFileAllocatedBytes = !isDirectory && !isShared ? alloc : null,
                    FileIdHigh = fileHi,
                    FileIdLow = fileLo,
                    SharedAllocation = isShared, Skipped = rows.GetInt32(7),
                    OwnAllocatedBytes = rows.IsDBNull(8) ? null : rows.GetInt64(8),
                    LinkTarget = rows.IsDBNull(9) ? null : rows.GetString(9),
                    LastWriteUtc = lastWrite
                };
                if (node.Bytes < 0 || node.AllocatedBytes < 0 || node.Skipped < 0) throw new InvalidDataException("保存的大小无效");
                node.FileCount = node.IsDirectory ? 0 : 1;
                parent?.Add(node);
                nodes.Add(node);
            }
            rows.Close();
            if (nodes.Count == 0 || !nodes[0].IsDirectory) return null;
            TreeScanner.Aggregate(nodes[0]);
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
            return new(new(nodes[0], false, TimeSpan.Zero)
                { FromCache = true, ScannedUtc = scanned, Method = method, AllocationScope = scope }, native, identity);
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

    internal static bool SameRoot(string first, string second) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
    internal static string GetVolumeIdentity(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path))!;
        return DirectoryEntries.VolumeIdentity(root) ?? throw new IOException("无法确认卷身份，扫描结果尚未保存。");
    }
}
