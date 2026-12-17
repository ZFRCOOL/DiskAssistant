namespace DiskAssistant.Core;

public record LargeFile(string Path, long Bytes, string Description)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string SizeText => Format.Bytes(Bytes);
}
public record DiskScanResult(IReadOnlyList<LargeFile> Files, long TotalBytes, int FileCount, int Skipped);
public static class DiskScan
{
    public static DiskScanResult Scan(string root, CancellationToken token)
    {
        var result = TreeScanner.Scan(root, token);
        if (result.Canceled) throw new OperationCanceledException(token);
        var files = result.Root.Descendants().Where(n => !n.IsDirectory).OrderByDescending(n => n.Bytes)
            .Select(n => new LargeFile(n.Path, n.Bytes, Explain(n.Path))).ToArray();
        return new(files, result.Root.Bytes, checked((int)result.Root.FileCount), result.Root.Skipped);
    }

    public static string Explain(string path)
    {
        var assessment = FileAnalyzer.Analyze(path, false);
        return assessment.Purpose + "。" + assessment.Impact;
    }
}
