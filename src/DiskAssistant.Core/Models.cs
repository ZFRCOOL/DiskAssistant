namespace DiskAssistant.Core;

public record CacheRule(string Id, string Name, string Root, string Process, string Effect, string Pattern = "*", int MinimumAgeDays = 0)
{
    public IReadOnlyList<string> BlockedProcesses { get; init; } = [];
    public bool SkipWholeRuleIfRunning { get; init; } = true;
}
public record CacheFile(string Path, long Size, DateTime ModifiedUtc, string Identity);
public record CacheCandidate(CacheRule Rule, IReadOnlyList<CacheFile> Files, string Status)
{
    public DateTime ScannedUtc { get; init; } = DateTime.UtcNow;
    public long Bytes => Files.Sum(f => f.Size);
    public string SizeText => Format.Bytes(Bytes);
    public string Name => Rule.Name;
    public string Effect => Rule.Effect;
}
public record CleanupResult(int Deleted, int Skipped, long Bytes, IReadOnlyList<string> Errors);
public sealed class CacheSummary(string Name, IReadOnlyList<CacheCandidate> Candidates) : System.ComponentModel.INotifyPropertyChanged
{
    private bool isSelected = true;
    public string Name { get; } = Name;
    public IReadOnlyList<CacheCandidate> Candidates { get; } = Candidates;
    public long Bytes => Candidates.Sum(c => c.Bytes);
    public string SizeText => Format.Bytes(Bytes);
    public string Status => Candidates.Any(c => c.Bytes > 0) ? "可清理" : Candidates.Any(c => c.Status.Contains("运行")) ? "应用正在运行，本次跳过" : "暂无可清理内容";
    public string Effect => Candidates[0].Effect;
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isSelected == value) return;
            isSelected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
public static class Format
{
    public static string Bytes(long size) => size switch
    {
        >= 1099511627776 => $"{size / 1099511627776d:F2} TB",
        >= 1073741824 => $"{size / 1073741824d:F2} GB",
        >= 1048576 => $"{size / 1048576d:F1} MB",
        >= 1024 => $"{size / 1024d:F1} KB",
        _ => $"{size} B"
    };
}
