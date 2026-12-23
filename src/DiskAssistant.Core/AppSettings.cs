using System.Text.Json;

namespace DiskAssistant.Core;

public record DiskAssistantSettings(string? GuardRoot = null, string? CustomIndexDirectory = null, string? Theme = "Light");

public static class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string SettingsPath => Path.Combine(OperationLog.DataDirectory, "settings.json");

    public static DiskAssistantSettings Load(string? settingsPath = null)
    {
        var path = settingsPath ?? SettingsPath;
        if (!File.Exists(path)) return new();
        try
        {
            return JsonSerializer.Deserialize<DiskAssistantSettings>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public static void Save(DiskAssistantSettings settings, string? settingsPath = null)
    {
        var path = Path.GetFullPath(settingsPath ?? SettingsPath);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, path, true);
    }

    public static string ResolveIndexDirectory(string? settingsPath = null)
    {
        var settings = Load(settingsPath);
        if (!string.IsNullOrWhiteSpace(settings.CustomIndexDirectory) && Path.IsPathFullyQualified(settings.CustomIndexDirectory))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.CustomIndexDirectory));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(OperationLog.DataDirectory));
    }

    public static string ResolveIndexPath(string? settingsPath = null) =>
        Path.Combine(ResolveIndexDirectory(settingsPath), "scan-index.sqlite3");

    public static string ResolveIndexPathForRoot(string? root, string? settingsPath = null) =>
        ResolveIndexPathForRootInDirectory(ResolveIndexDirectory(settingsPath), root);

    public static string ResolveIndexPathForRootInDirectory(string directory, string? root)
    {
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.IsNullOrWhiteSpace(root))
            return Path.Combine(baseDir, "scan-index.sqlite3");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var driveRoot = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(fullRoot) ?? "");
        if (fullRoot.Equals(driveRoot, StringComparison.OrdinalIgnoreCase) && driveRoot.Length >= 2 && char.IsLetter(driveRoot[0]))
            return Path.Combine(baseDir, $"scan-index-{char.ToUpperInvariant(driveRoot[0])}.sqlite3");
        return Path.Combine(baseDir, "scan-index-folder.sqlite3");
    }
}
