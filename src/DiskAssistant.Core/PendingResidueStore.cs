using System.Text.Json;

namespace DiskAssistant.Core;

/// <summary>
/// 记录已卸载但尚未完成残留清扫的软件信息，便于用户稍后再次清理。
/// </summary>
public sealed record PendingResidueRecord(
    string Id,
    DateTimeOffset UninstalledUtc,
    InstalledApp App,
    int LastResidueCount,
    long LastResidueBytes,
    bool ForceMode,
    string LastNote = "");

/// <summary>
/// 持久化管理待清残留软件记录（原子写入，容错读取）。
/// </summary>
public sealed class PendingResidueStore(string directory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static PendingResidueStore Default => new(Path.Combine(OperationLog.DataDirectory, "pending-residues"));

    public IReadOnlyList<PendingResidueRecord> List()
    {
        if (!Directory.Exists(directory)) return [];

        var list = new List<PendingResidueRecord>();
        foreach (var path in Directory.GetFiles(directory, "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize<PendingResidueRecord>(File.ReadAllText(path), JsonOptions);
                if (record != null && !string.IsNullOrWhiteSpace(record.Id) && record.App != null && !string.IsNullOrWhiteSpace(record.App.Name))
                    list.Add(record);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }

        return list.OrderByDescending(r => r.UninstalledUtc).ToArray();
    }

    public PendingResidueRecord Upsert(
        InstalledApp app,
        int residueCount,
        long residueBytes,
        bool forceMode,
        string lastNote = "")
    {
        var existing = List().FirstOrDefault(r => IsSameApp(r.App, app));
        var id = existing?.Id ?? Guid.NewGuid().ToString("N");
        ValidateId(id);

        var record = new PendingResidueRecord(
            Id: id,
            UninstalledUtc: DateTimeOffset.UtcNow,
            App: app,
            LastResidueCount: Math.Max(0, residueCount),
            LastResidueBytes: Math.Max(0, residueBytes),
            ForceMode: forceMode,
            LastNote: lastNote);

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(temp, path, true);
        return record;
    }

    public void Remove(string id)
    {
        ValidateId(id);
        var path = Path.Combine(directory, id + ".json");
        if (File.Exists(path)) File.Delete(path);
    }

    public void RemoveByApp(InstalledApp app)
    {
        foreach (var match in List().Where(r => IsSameApp(r.App, app)))
            Remove(match.Id);
    }

    private static bool IsSameApp(InstalledApp a, InstalledApp b)
    {
        if (!string.IsNullOrWhiteSpace(a.RegistryPath) && !string.IsNullOrWhiteSpace(b.RegistryPath))
        {
            return a.RegistryPath.Equals(b.RegistryPath, StringComparison.OrdinalIgnoreCase)
                && a.Hive == b.Hive
                && a.View == b.View;
        }

        return a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase)
            && a.Location.Equals(b.Location, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['\\', '/', ':', '*']) >= 0 || id.Contains(".."))
            throw new ArgumentException("无效的待清残留记录标识。", nameof(id));
    }
}
