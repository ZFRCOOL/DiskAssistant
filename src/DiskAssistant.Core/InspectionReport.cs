using System.Text;

namespace DiskAssistant.Core;

public static class InspectionReport
{
    public static string Create(TreeScanResult scan, CancellationToken token)
    {
        var nodes = scan.Root.Descendants().Where(n => !n.IsDirectory).OrderByDescending(n => n.Bytes).Take(20).ToArray();
        var report = new StringBuilder("# 大文件本地评估报告\n\n");
        report.AppendLine("扫描范围为 " + scan.Root.Path + "。\n");
        report.AppendLine($"读取 {scan.Root.FileCount:N0} 个文件，逻辑大小 {scan.Root.SizeText}，跳过 {scan.Root.Skipped:N0} 项，耗时 {scan.Elapsed.TotalSeconds:F1} 秒。\n");
        report.AppendLine(scan.Canceled ? "扫描已中止，以下为已读取结果中的前 20 个大文件。\n" : "以下为已读取文件中体积最大的 20 个文件。\n");
        if (scan.Root.Skipped > 0) report.AppendLine("存在无法读取或为链接的项目，大小排序仅覆盖已读取范围。\n");
        report.AppendLine("评估使用本地规则与深入检查。引用检查覆盖同目录最多 20 个小型配置文件。用途和归属可能仍需确认，个人需求、备份及恢复来源需人工判断。\n");
        for (var index = 0; index < nodes.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var node = nodes[index];
            var inspection = FileInspector.Inspect(node, token);
            report.AppendLine($"## {index + 1}. {node.Name}\n");
            report.AppendLine(node.Path + "\n");
            report.AppendLine($"逻辑大小 {node.SizeText}。\n");
            report.AppendLine("用途为 " + node.Purpose + "。\n");
            report.AppendLine("本地建议为 " + (inspection.Recommendation ?? node.Verdict) + "。\n");
            report.AppendLine("删除影响为 " + node.Assessment.Impact + "\n");
            report.AppendLine("建议操作为 " + node.Assessment.Action + "\n");
            report.AppendLine("已有依据\n\n" + node.Assessment.Evidence + "\n\n" + inspection.Evidence + "\n");
            report.AppendLine("仍需确认\n\n" + inspection.Uncertainty + "\n");
        }
        return report.ToString();
    }
}
