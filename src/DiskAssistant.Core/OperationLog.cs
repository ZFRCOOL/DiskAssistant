using System.Text.Json;

namespace DiskAssistant.Core;

public static class OperationLog
{
    public static bool TryWrite(string action, object detail)
    {
        try { Write(action, detail); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
    public static string DataDirectory { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskAssistant");
    public static void Write(string action, object detail)
    {
        Directory.CreateDirectory(DataDirectory);
        var path = Path.Combine(DataDirectory, "operations.jsonl");
        if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.Move(path, path + ".previous", true);
        File.AppendAllText(path, JsonSerializer.Serialize(new { time = DateTimeOffset.Now, action, detail }) + Environment.NewLine);
    }
}
