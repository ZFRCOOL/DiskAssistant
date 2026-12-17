using System.Buffers.Binary;
using System.Text.Json;

namespace DiskAssistant.Core;

public record ScanCleanupPlan(string Target, string Name, string Impact, bool Model, IReadOnlyList<CacheCandidate> Candidates)
{
    public long Bytes => Candidates.Sum(c => c.Bytes);
    public int Files => Candidates.Sum(c => c.Files.Count);
}

public sealed class ScanCleanupService
{
    private static readonly string[] ModelProcesses = ["lmstudio", "LM Studio", "llama-server", "llama-cli"];
    private readonly CacheService cache = new();
    private readonly Func<IEnumerable<CacheRule>> catalog;
    public ScanCleanupService() : this(CacheService.Discover) { }
    internal ScanCleanupService(Func<IEnumerable<CacheRule>> catalog) => this.catalog = catalog;

    public static bool Within(string path, string root) => path.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public ScanCleanupPlan Prepare(ScanNode target, CancellationToken token)
    {
        var candidates = new List<CacheCandidate>();
        foreach (var rule in catalog())
        {
            token.ThrowIfCancellationRequested();
            if (!Within(rule.Root, target.Path) && !Within(target.Path, rule.Root)) continue;
            var candidate = cache.Scan(rule, token);
            var files = candidate.Files.Where(f => target.IsDirectory ? Within(f.Path, target.Path) : f.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
            candidates.Add(candidate with { Files = files });
        }
        if (candidates.Any(c => c.Files.Count > 0))
            return new(target.Path, "清理此项中的已验证缓存", string.Join("\n", candidates.Where(c => c.Files.Count > 0).Select(c => c.Effect).Distinct()), false, candidates);
        if (!target.IsDirectory && target.Assessment.Purpose == "AI 模型权重或模型下载数据" && IsStandaloneModel(target.Path))
        {
            if (new FileInfo(target.Path).Length != target.Bytes) throw new IOException("文件大小已改变，请重新扫描。");
            if (!ValidateModel(target.Path)) throw new IOException("文件内容未通过模型格式检查，当前不提供删除操作。");
            var parent = Path.GetDirectoryName(target.Path)!;
            var rule = new CacheRule("standalone-model", "独立模型文件", parent, "ollama", "删除后此模型将无法重新加载，再次使用需要重新下载。请确认你不再需要这个模型文件。", Path.GetFileName(target.Path))
            { BlockedProcesses = ModelProcesses };
            var candidate = cache.Scan(rule, token);
            candidate = candidate with { Files = candidate.Files.Where(f => f.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase)).ToArray() };
            return new(target.Path, "删除这个模型文件", rule.Effect, true, [candidate]);
        }
        return new(target.Path, "当前没有可执行的清理项目", "当前项没有匹配到可执行的清理规则。可查看具体子项或所属软件。", false, candidates);
    }

    public CleanupResult Execute(ScanCleanupPlan plan, CancellationToken token)
    {
        var allowed = catalog().ToArray();
        foreach (var candidate in plan.Candidates)
        {
            if (candidate.Files.Any(f => !Within(f.Path, plan.Target))) throw new IOException("清理范围与所选项目不一致。");
            if (plan.Model)
            {
                if (!IsStandaloneModel(plan.Target) || FileAnalyzer.Analyze(plan.Target, false).Purpose != "AI 模型权重或模型下载数据" || candidate.Rule.Id != "standalone-model" || candidate.Rule.Process != "ollama" || !candidate.Rule.BlockedProcesses.SequenceEqual(ModelProcesses) || !candidate.Rule.Root.Equals(Path.GetDirectoryName(plan.Target), StringComparison.OrdinalIgnoreCase) || candidate.Files.Any(f => !f.Path.Equals(plan.Target, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("模型清理范围无效。");
            }
            else if (!allowed.Any(r => r == candidate.Rule)) throw new IOException("清理规则已经改变，请重新检查。");
        }
        if (plan.Model && !ValidateModel(plan.Target)) throw new IOException("模型文件已改变，已停止处理。");
        return cache.Clean(plan.Candidates, token);
    }

    public static bool IsStandaloneModel(string path)
    {
        var parts = path.Split('\\', '/');
        if (parts.Any(p => new[] { "huggingface", "modelscope", ".ollama", "snapshots", "blobs" }.Contains(p, StringComparer.OrdinalIgnoreCase))) return false;
        return Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".safetensors", StringComparison.OrdinalIgnoreCase);
    }
    internal static bool ValidateModel(string path) => ModelValidation.Validate(path);
}
