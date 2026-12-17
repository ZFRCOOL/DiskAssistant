namespace DiskAssistant.Core;

public static class PathGuard
{
    public static bool IsAllowedFile(string path, string root)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(root)) return false;
            if (path.StartsWith(@"\\") || root.StartsWith(@"\\")) return false;
            if (path.Split('\\', '/').Contains("..")) return false;
            var full = Path.GetFullPath(path);
            var allowed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (allowed.Length <= 3 || !full.StartsWith(allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(full)) return false;
            for (string? current = full; current != null; current = Path.GetDirectoryName(current))
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (current == full && (attributes & FileAttributes.System) != 0) return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
