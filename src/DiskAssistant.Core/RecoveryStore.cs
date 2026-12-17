using System.Text.Json;

namespace DiskAssistant.Core;

public record EnvBackupRecord(string Id, DateTimeOffset Timestamp, string VariableName, string DisplayName, string? PreviousValue, string NewValue);
public record MigrationRecord(string Id, DateTimeOffset Timestamp, string DisplayName, string SourcePath, string TargetPath, long Bytes, int FileCount);

public sealed class RecoveryStore(string baseDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static RecoveryStore Default => new(Path.Combine(OperationLog.DataDirectory, "recovery"));

    private string EnvDirectory => Path.Combine(baseDirectory, "env");
    private string MigrationDirectory => Path.Combine(baseDirectory, "migrations");

    public void SaveEnvBackup(EnvBackupRecord record) => SaveRecord(EnvDirectory, record.Id, record);

    public IReadOnlyList<EnvBackupRecord> ListEnvBackups() =>
        LoadRecords<EnvBackupRecord>(EnvDirectory, r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.VariableName))
            .OrderByDescending(r => r.Timestamp).ToArray();

    public void RemoveEnvBackup(string id) => RemoveRecord(EnvDirectory, id);

    public void SaveMigration(MigrationRecord record) => SaveRecord(MigrationDirectory, record.Id, record);

    public IReadOnlyList<MigrationRecord> ListMigrations() =>
        LoadRecords<MigrationRecord>(MigrationDirectory, r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.SourcePath) && !string.IsNullOrWhiteSpace(r.TargetPath))
            .OrderByDescending(r => r.Timestamp).ToArray();

    public void RemoveMigration(string id) => RemoveRecord(MigrationDirectory, id);

    private static void SaveRecord<T>(string directory, string id, T record)
    {
        ValidateId(id);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(temp, path, true);
    }

    private static List<T> LoadRecords<T>(string directory, Func<T, bool> isValid)
    {
        if (!Directory.Exists(directory)) return [];
        var list = new List<T>();
        foreach (var path in Directory.GetFiles(directory, "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
                if (record != null && isValid(record)) list.Add(record);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return list;
    }

    private static void RemoveRecord(string directory, string id)
    {
        ValidateId(id);
        var path = Path.Combine(directory, id + ".json");
        if (File.Exists(path)) File.Delete(path);
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['\\', '/', ':', '*']) >= 0 || id.Contains(".."))
            throw new ArgumentException("无效的恢复记录标识。", nameof(id));
    }
}
