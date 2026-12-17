using System.Diagnostics;
using DiskAssistant.Core;

internal static class ScanBenchmarks
{
    internal static void Run(string root, string output)
    {
        Directory.CreateDirectory(output);
        var lines = new List<string>();
        var clock = Stopwatch.StartNew();
        var legacyRoot = Legacy(root);
        lines.Add($"LegacyDirectoryScan Seconds={clock.Elapsed.TotalSeconds:F3} Files={legacyRoot.FileCount} Bytes={legacyRoot.Bytes} Skipped={legacyRoot.Skipped}");
        clock.Restart();
        var current = TreeScanner.Scan(root, CancellationToken.None);
        lines.Add($"BatchedDirectoryScan Seconds={clock.Elapsed.TotalSeconds:F3} Files={current.Root.FileCount} Bytes={current.Root.Bytes} Allocated={current.Root.AllocatedBytes} Skipped={current.Root.Skipped}");
        var store = new ScanIndexStore(Path.Combine(output, "benchmark.sqlite3"));
        clock.Restart();
        store.Save(current, null);
        lines.Add($"SQLiteSave Seconds={clock.Elapsed.TotalSeconds:F3}");
        clock.Restart();
        var restored = new ScanIndexStore(Path.Combine(output, "benchmark.sqlite3")).Load(root);
        lines.Add($"SQLiteRestore Seconds={clock.Elapsed.TotalSeconds:F3} Files={restored?.Result.Root.FileCount} Bytes={restored?.Result.Root.Bytes}");
        lines.Add($"StaticFixtureMatch={legacyRoot.FileCount == current.Root.FileCount && legacyRoot.Bytes == current.Root.Bytes && current.Root.Bytes == restored?.Result.Root.Bytes}");
        File.WriteAllLines(Path.Combine(output, "benchmark.txt"), lines);
        foreach (var line in lines) Console.WriteLine(line);
    }

    // Reproduce the original single-threaded DirectoryInfo traversal for timing comparison.
    private static ScanNode Legacy(string path)
    {
        var root = new ScanNode(Path.GetFullPath(path), true, null, []);
        var pending = new Stack<ScanNode>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            try
            {
                if ((File.GetAttributes(directory.Path) & FileAttributes.ReparsePoint) != 0) { directory.Skipped++; continue; }
                foreach (var info in new DirectoryInfo(directory.Path).EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { directory.Skipped++; continue; }
                        var isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
                        var node = new ScanNode(info.FullName, isDirectory, directory, []);
                        if (isDirectory) pending.Push(node);
                        else { node.Bytes = ((FileInfo)info).Length; node.FileCount = 1; }
                        directory.Add(node);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { directory.Skipped++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { directory.Skipped++; }
        }
        TreeScanner.Aggregate(root);
        return root;
    }
}
