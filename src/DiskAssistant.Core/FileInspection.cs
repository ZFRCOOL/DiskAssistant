using System.Diagnostics;
using System.Text;

namespace DiskAssistant.Core;

public record FileInspection(string Evidence, string Uncertainty, string? Recommendation = null);

public static class FileInspector
{
    // Inspect only the selection and a bounded set of nearby configuration files.
    public static FileInspection Inspect(ScanNode node, CancellationToken token)
    {
        var evidence = new List<string>();
        var unknown = new List<string>();
        string? recommendation = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!SafePath(node.Path)) return new("目标或父目录包含链接，已停止深入读取。", "请查看实际目标位置后重新分析。");
            if (!node.IsDirectory)
            {
                var file = new FileInfo(node.Path);
                evidence.Add($"当前大小 {Format.Bytes(file.Length)}，修改时间 {file.LastWriteTime:yyyy-MM-dd HH:mm}。");
                if (file.Length != node.Bytes) unknown.Add("文件大小在扫描后发生变化，请重新扫描再决定。");
                var extension = file.Extension.ToLowerInvariant();
                if (extension is ".exe" or ".dll" or ".pyd")
                {
                    var version = FileVersionInfo.GetVersionInfo(file.FullName);
                    var details = new[] { version.ProductName, version.CompanyName, version.FileDescription, version.FileVersion }
                        .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct();
                    var description = string.Join(" · ", details);
                    evidence.Add(description.Length > 0 ? "文件内声明的产品信息为 " + description + "。" : "文件未提供产品版本信息。");
                    unknown.Add("产品信息由文件自身声明，所属软件仍需结合安装位置确认。");
                }
                if (extension is ".gguf" or ".safetensors")
                {
                    var valid = ModelValidation.Validate(file.FullName);
                    evidence.Add(valid ? "通过模型文件结构检查。" : "模型结构检查未通过，可能损坏、格式不受支持或暂不可读。");
                    if (!valid) recommendation = "暂时保留，先确认模型格式与来源";
                    unknown.Add("模型是否仍被工具或工作流使用、能否重新下载，尚需确认。");
                }
            }

            var context = node.IsDirectory ? node : node.Parent;
            bool foundPrograms = false;
            for (var depth = 0; context != null && depth < 5; depth++, context = context.Parent)
            {
                token.ThrowIfCancellationRequested();
                if (!foundPrograms)
                {
                    var programs = context.Children.Where(n => !n.IsDirectory && n.Path != node.Path &&
                        Path.GetExtension(n.Path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(n => n.Name.Contains("crash", StringComparison.OrdinalIgnoreCase)).Take(3);
                    foreach (var program in programs)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (!SafePath(program.Path)) continue;
                            var version = FileVersionInfo.GetVersionInfo(program.Path);
                            evidence.Add("附近程序线索为 " + program.Path + "，文件声明的产品为 " +
                                (string.IsNullOrWhiteSpace(version.ProductName) ? "未提供" : version.ProductName) + "。");
                            foundPrograms = true;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                        { unknown.Add("部分附近程序信息无法读取。"); }
                    }
                    if (foundPrograms) unknown.Add("附近程序仅提供目录归属线索，该文件与程序的依赖关系仍需核实。");
                }
                var markers = context.Children.Where(n => !n.IsDirectory &&
                    (n.Name is "pyvenv.cfg" or "package.json" or "pyproject.toml" or "requirements.txt" or "webui.py" or "nodes.py" ||
                     n.Name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))).Take(6).ToArray();
                if (markers.Length == 0) continue;
                evidence.Add("附近项目或环境位置为 " + context.Path + "，发现 " + string.Join("、", markers.Select(n => n.Name)) + "。");
                unknown.Add("附近项目文件提供归属线索，具体依赖关系仍需确认。");
                break;
            }

            var rules = CacheService.Discover().Where(r => ScanCleanupService.Within(node.Path, r.Root)).ToArray();
            foreach (var rule in rules)
                evidence.Add("命中缓存位置规则“" + rule.Name + "”。清理影响为 " + rule.Effect);
            if (rules.Length > 0) unknown.Add("执行前需通过缓存清理入口检查具体文件范围和应用运行状态。");

            // Search only small text configurations in the selected item's immediate context.
            var parent = node.IsDirectory ? node : node.Parent;
            if (parent != null && !node.IsDirectory)
            {
                var configs = parent.Children.Where(n => !n.IsDirectory && n.Path != node.Path &&
                    new[] { ".json", ".yaml", ".yml", ".toml", ".ini", ".cfg" }.Contains(Path.GetExtension(n.Path).ToLowerInvariant())).Take(20);
                int checkedFiles = 0;
                foreach (var config in configs)
                {
                    token.ThrowIfCancellationRequested();
                    if (!SafePath(config.Path)) continue;
                    using var stream = new FileStream(config.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (stream.Length > 256 * 1024) continue;
                    var bytes = new byte[256 * 1024];
                    var count = stream.ReadAtLeast(bytes, bytes.Length, false);
                    checkedFiles++;
                    var text = Encoding.UTF8.GetString(bytes, 0, count);
                    if (text.Contains(node.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        evidence.Add("配置中发现同名文本引用线索 “" + config.Path + "”，请核对它是否指向此文件。");
                        recommendation = "建议先保留，核对配置中的引用";
                    }
                }
                evidence.Add($"已检查同目录下 {checkedFiles} 个小型配置文件中的文件名线索。");
                unknown.Add("检查范围为同目录最多 20 个、每个不超过 256 KB 的配置。其他目录、运行时和外部工具的引用尚未核实。");
            }
            unknown.Add("个人保留需求、其他副本和恢复来源需要你确认。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            unknown.Add("部分信息读取失败，可能是权限、文件占用或文件已变化。请重新检查目标。");
        }
        return new(string.Join("\n", evidence), string.Join("\n", unknown.Distinct()), recommendation);
    }

    private static bool SafePath(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
