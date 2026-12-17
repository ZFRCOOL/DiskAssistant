using System.Text.Json;

namespace DiskAssistant.Core;

public record HogSnapshotEntry(
    string Path,
    long BaselineBytes,
    DateTimeOffset BaselineUtc,
    long LastBytes,
    DateTimeOffset LastUtc);

public sealed class HogSnapshotStore(string? filePath = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path = filePath ?? Path.Combine(OperationLog.DataDirectory, "hog-snapshots.json");

    public Dictionary<string, HogSnapshotEntry> Load()
    {
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var entries = JsonSerializer.Deserialize<List<HogSnapshotEntry>>(File.ReadAllText(path));
            var dict = new Dictionary<string, HogSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
            if (entries == null) return dict;
            foreach (var e in entries)
            {
                if (!string.IsNullOrWhiteSpace(e.Path))
                    dict[Normalize(e.Path)] = e;
            }
            return dict;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Save(IReadOnlyDictionary<string, HogSnapshotEntry> entries)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries.Values.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToArray(), JsonOptions));
        File.Move(temp, full, true);
    }

    public static long Observe(
        Dictionary<string, HogSnapshotEntry> snapshotMap,
        string dirPath,
        long currentBytes,
        DateTimeOffset now)
    {
        var key = Normalize(dirPath);
        if (!snapshotMap.TryGetValue(key, out var existing))
        {
            snapshotMap[key] = new(key, currentBytes, now, currentBytes, now);
            return 0;
        }

        if (now - existing.BaselineUtc < TimeSpan.FromHours(24))
        {
            snapshotMap[key] = existing with { LastBytes = currentBytes, LastUtc = now };
            return Math.Max(0, currentBytes - existing.BaselineBytes);
        }

        // Roll baseline forward only after >= 24h window so same-day refreshes preserve growth badge.
        var growth = Math.Max(0, currentBytes - existing.BaselineBytes);
        snapshotMap[key] = new(key, existing.LastBytes, existing.LastUtc, currentBytes, now);
        return growth;
    }

    public void RemovePath(string dirPath)
    {
        var map = Load();
        if (map.Remove(Normalize(dirPath)))
            Save(map);
    }

    private static string Normalize(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
}

public static class CDriveHogScanner
{
    private static readonly HashSet<string> ExcludedContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Google", "NVIDIA", "NVIDIA Corporation", "Intel", "AMD",
        "Temp", "CrashDumps", "ConnectedDevicesPlatform", "D3DSCache",
        "Packages", "Programs", "VirtualStore", "Comms", "DiskAssistant",
        "agy", "antigravity", "antigravity-updater", "Squirrel", "ElevatedDiagnostics",
        "ToastNotificationManager", "PlaceholderTileLogoFolder", "PeerDistRepub",
        "History", "Temporary Internet Files", "INetCache", "INetCookies", "Application Data",
        "Assembly", "Publishers", "SystemCertificates", "Diagnostics"
    };

    private static readonly HashSet<string> DrillDownVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tencent", "kingsoft", "JetBrains", "ByteDance", "Adobe"
    };

    public static IReadOnlyList<FolderGuardItem> DiscoverAutoHogs(
        string guardRoot,
        IReadOnlyList<FolderGuardItem> knownItems,
        HogSnapshotStore snapshotStore,
        CancellationToken token,
        Action<FolderGuardItem>? onItemDiscovered = null,
        long minUnknownBytes = 100L * 1024 * 1024,
        IReadOnlyList<string>? customRoots = null,
        bool skipSafetyCheckForTest = false,
        DateTimeOffset? nowOverride = null)
    {
        var normalizedGuard = string.IsNullOrWhiteSpace(guardRoot) ? @"F:\DiskGuard" : Path.GetFullPath(guardRoot);
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var recentCutoff = now.AddDays(-7);
        var candidates = CollectCandidateDirectories(knownItems, token, customRoots, skipSafetyCheckForTest);
        var snapshots = snapshotStore.Load();
        var results = new List<FolderGuardItem>();

        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (NtfsJunction.TryReadTarget(candidate, out _)) continue;
            var (bytes, latestWrite) = FolderMigrationService.ComputeDirectoryStats(candidate, token);
            if (bytes < minUnknownBytes) continue;

            var name = Path.GetFileName(candidate);
            var folderKey = SanitizeSubFolderName(candidate);
            var targetPath = Path.Combine(normalizedGuard, "links", folderKey);
            var rule = new FolderGuardRule(
                "auto-" + folderKey.ToLowerInvariant(),
                "自动发现大户",
                name + "（自动发现）",
                candidate,
                Path.Combine("links", folderKey),
                [],
                "自动扫出的 C 盘大文件夹。如不再往这里写数据可直接无感搬家到目标盘，原软件通常不受影响（请先退出对应程序）。");
            var item = new FolderGuardItem(rule, FolderGuardStatus.OnSystemDrive, targetPath, isAutoDiscovered: true);
            var growth = HogSnapshotStore.Observe(snapshots, candidate, bytes, now);
            var recentlyActive = latestWrite.HasValue && latestWrite.Value >= recentCutoff;
            item.SetStats(bytes, growth, recentlyActive);
            results.Add(item);
            onItemDiscovered?.Invoke(item);
        }

        // Also update snapshots for known items already quantified if passed in
        foreach (var item in knownItems)
        {
            if (item.Status == FolderGuardStatus.OnSystemDrive && item.Bytes is { } b)
                HogSnapshotStore.Observe(snapshots, item.SourcePath, b, now);
            else if (item.Status == FolderGuardStatus.AlreadyMigrated)
                snapshots.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.SourcePath)));
        }

        snapshotStore.Save(snapshots);
        return results;
    }

    public static IReadOnlyList<FolderGuardItem> SortItems(IEnumerable<FolderGuardItem> items) =>
        items
            .OrderBy(i => i.Status == FolderGuardStatus.OnSystemDrive ? 0 : 1)
            .ThenByDescending(i => i.GrowthBytes is >= 50L * 1024 * 1024)
            .ThenByDescending(i => i.Bytes ?? 0)
            .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static List<string> CollectCandidateDirectories(
        IReadOnlyList<FolderGuardItem> knownItems,
        CancellationToken token,
        IReadOnlyList<string>? customRoots,
        bool skipSafetyCheckForTest)
    {
        var knownPaths = knownItems
            .Select(i => Path.TrimEndingDirectorySeparator(Path.GetFullPath(i.SourcePath)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var roots = new List<(string Dir, bool DotFoldersOnly, bool ExcludeStandardAppData)>();
        if (customRoots != null)
        {
            foreach (var r in customRoots)
                if (Directory.Exists(r)) roots.Add((r, false, false));
        }
        else
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appDataRoot = Path.Combine(profile, "AppData");
            var localLow = Path.Combine(appDataRoot, "LocalLow");
            if (Directory.Exists(roaming)) roots.Add((roaming, false, false));
            if (Directory.Exists(local)) roots.Add((local, false, false));
            if (Directory.Exists(localLow)) roots.Add((localLow, false, false));
            if (Directory.Exists(appDataRoot)) roots.Add((appDataRoot, false, true));
            if (Directory.Exists(profile)) roots.Add((profile, true, false));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        foreach (var (rootDir, dotOnly, excludeStd) in roots)
        {
            token.ThrowIfCancellationRequested();
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(rootDir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

            foreach (var child in children)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(child);
                if (dotOnly && !name.StartsWith(".", StringComparison.Ordinal)) continue;
                if (excludeStd && name is "Local" or "Roaming" or "LocalLow") continue;
                if (ExcludedContainers.Contains(name)) continue;
                if (SafetyGuard.IsReparsePoint(child)) continue;

                if (DrillDownVendors.Contains(name))
                {
                    IEnumerable<string> subDirs;
                    try { subDirs = Directory.EnumerateDirectories(child); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                    foreach (var sub in subDirs)
                        TryAddCandidate(sub, knownPaths, seen, output, skipSafetyCheckForTest);
                }
                else
                {
                    TryAddCandidate(child, knownPaths, seen, output, skipSafetyCheckForTest);
                }
            }
        }
        return output;
    }

    private static void TryAddCandidate(
        string dir,
        HashSet<string> knownPaths,
        HashSet<string> seen,
        List<string> output,
        bool skipSafetyCheckForTest)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (SafetyGuard.IsReparsePoint(full)) return;
        if (knownPaths.Any(k => IsSameOrNested(full, k))) return;
        if (!skipSafetyCheckForTest && !SafetyGuard.CanMigrateSource(full).Allowed) return;
        if (seen.Add(full)) output.Add(full);
    }

    private static bool IsSameOrNested(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
        a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string SanitizeSubFolderName(string fullPath)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(fullPath) ?? "") ?? "";
        var leaf = Path.GetFileName(fullPath);
        var raw = string.IsNullOrEmpty(parent) || parent is "Roaming" or "Local" or "LocalLow" or "AppData"
            ? leaf
            : $"{parent}-{leaf}";
        return raw.Replace(' ', '-').Replace(':', '_');
    }
}
