using System.Diagnostics;
using System.IO;
using System.Windows;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class MainWindow
{
    private ScanNode? selectedDiskNode;
    private InstalledApp? selectedOwner;
    private bool selectedCanClean;
    private bool selectedCanRecycle;
    private bool selectedCanMigrate;
    private readonly ScanCleanupService selectedCleanup = new();

    private void UpdateSelectedActions(ScanNode node)
    {
        selectedDiskNode = node;
        selectedOwner = apps.Where(a => !string.IsNullOrWhiteSpace(a.Location) && ScanCleanupService.Within(node.Path, a.Location))
            .OrderByDescending(a => a.Location.Length).FirstOrDefault();
        bool model = !node.IsDirectory && node.Assessment.Purpose == "AI 模型权重或模型下载数据" && ScanCleanupService.IsStandaloneModel(node.Path);
        bool knownCache = CacheService.Discover().Any(r => ScanCleanupService.Within(r.Root, node.Path) || ScanCleanupService.Within(node.Path, r.Root));
        selectedCanClean = model || knownCache;

        var recycleCheck = SafetyGuard.CanRecycle(node.Path);
        selectedCanRecycle = recycleCheck.Allowed;
        var migrateCheck = node.IsDirectory && node.LinkTarget == null
            ? SafetyGuard.CanMigrateSource(node.Path)
            : new SafetyCheckResult(false, node.LinkTarget != null ? "该文件夹已经无感搬走，如需搬回请在「还原与工具」操作。" : "搬家功能仅支持文件夹，不支持单个文件。");
        selectedCanMigrate = migrateCheck.Allowed;

        SelectedCleanupButton.Visibility = selectedCanClean ? Visibility.Visible : Visibility.Collapsed;
        SelectedCleanupButton.Content = model ? "检查并删除此模型" : "一键清理内含缓存";
        SelectedCleanupButton.IsEnabled = !busy && selectedCanClean;

        SelectedRecycleButton.IsEnabled = !busy && selectedCanRecycle;
        SelectedRecycleButton.ToolTip = recycleCheck.Reason;
        SelectedMigrateButton.IsEnabled = !busy && selectedCanMigrate;
        SelectedMigrateButton.ToolTip = migrateCheck.Reason;
        SelectedUninstallButton.Visibility = selectedOwner == null ? Visibility.Collapsed : Visibility.Visible;
        SelectedUninstallButton.IsEnabled = !busy;

        CleanupStatus.Text = node.LinkTarget != null
            ? $"此文件夹已搬至 {node.LinkTarget}，不占当前磁盘空间。"
            : model ? "如已不再使用此模型，可直接清理（执行前会核对格式与占用）。"
            : knownCache ? "识别到内部有已知缓存，可直接按规则安全清理。"
            : selectedOwner != null ? $"属于已安装软件「{selectedOwner.Name}」，建议走官方卸载。"
            : selectedCanRecycle && selectedCanMigrate ? "确认无需留存可安全移入回收站，或将文件夹无感搬去其他盘。"
            : selectedCanRecycle ? "确认不需要后可安全移入回收站（随时可还原）。"
            : recycleCheck.Reason;
    }

    private async void OnSelectedCleanup(object sender, RoutedEventArgs e) => await CleanSelectedAsync();

    private async Task CleanSelectedAsync()
    {
        if (busy || selectedDiskNode == null || !selectedCanClean) return;
        if (diskResult?.IsPreview == true)
        {
            var targetPath = selectedDiskNode.Path;
            if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
            selectedDiskNode = FindNodeByPath(diskResult.Root, targetPath) ?? selectedDiskNode;
        }
        var node = selectedDiskNode;
        var scannedRoot = diskResult?.Root.Path;
        CleanupResult? result = null;
        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        SetBusy(true, "正在核对可清理范围…");
        try
        {
            var plan = await Task.Run(() => selectedCleanup.Prepare(node, token));
            if (plan.Files == 0)
            {
                var reasons = string.Join("\n", plan.Candidates.Select(c => c.Status).Distinct());
                ActionDialog.Info(this, "当前没有可清理内容", plan.Impact + "\n\n" + reasons);
                return;
            }
            var preview = string.Join("\n", plan.Candidates.SelectMany(c => c.Files).Take(8).Select(f => $"{Format.Bytes(f.Size)}  {f.Path}"));
            var message = $"所选项目\n{plan.Target}\n\n这是什么\n{node.Purpose}\n\n本次将清理 {plan.Files:N0} 个文件，释放 {Format.Bytes(plan.Bytes)}。\n\n删后影响\n{plan.Impact}\n\n清理清单（最多显示 8 项）\n{preview}";
            if (!ActionDialog.Confirm(this, plan.Name, message, plan.Model ? "确认删除此模型" : "确认清理缓存")) return;
            if (token.IsCancellationRequested) return;
            SetBusy(true, "正在清理已确认内容…");
            result = await Task.Run(() => selectedCleanup.Execute(plan, token));
            OperationLog.TryWrite("selected-cleanup", new { plan.Target, plan.Model, result });
            ActionDialog.Info(this, result.Skipped == 0 ? "清理完成" : "已完成部分清理",
                $"已清理 {result.Deleted:N0} 个文件，释放 {Format.Bytes(result.Bytes)}。\n跳过 {result.Skipped:N0} 项。\n\n" + string.Join("\n", result.Errors.Take(8)));
        }
        catch (OperationCanceledException) { CleanupStatus.Text = "检查已停止。"; }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "清理完成"); }

        if (result != null && result.Deleted > 0 && scannedRoot != null)
        {
            RefreshDrive(scannedRoot);
            if (!node.IsDirectory && !File.Exists(node.Path) && diskResult != null && diskResult.Root.RemoveChildAndRecalculate(node))
            {
                RefreshActiveDiskView();
                _ = Task.Run(() => diskScanner.PersistUpdatedResult(diskResult));
            }
            else
            {
                await ScanLocationAsync(scannedRoot);
            }
            DiskStatus.Text = $"已清理 {result.Deleted:N0} 个文件（释放 {Format.Bytes(result.Bytes)}）";
        }
    }

    private async void OnSelectedRecycle(object sender, RoutedEventArgs e)
    {
        if (busy || selectedDiskNode == null || !selectedCanRecycle) return;
        if (diskResult?.IsPreview == true)
        {
            var targetPath = selectedDiskNode.Path;
            if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
            selectedDiskNode = FindNodeByPath(diskResult.Root, targetPath) ?? selectedDiskNode;
        }
        var node = selectedDiskNode;
        var scannedRoot = diskResult?.Root.Path;
        var check = SafetyGuard.CanRecycle(node.Path);
        if (!check.Allowed) { ActionDialog.Info(this, "当前项目受保护", check.Reason); return; }

        if (currentFilter == DiskFilterKind.Duplicates)
        {
            var group = currentDuplicateGroups.FirstOrDefault(g =>
                g.Files.Any(f => Path.GetFullPath(f.Path).Equals(Path.GetFullPath(node.Path), StringComparison.OrdinalIgnoreCase)));
            if (group != null && DiskCategoryAnalyzer.CountRemainingDiskCopies(group, node.Path) == 0)
            {
                var warn = $"注意：这组完全相同的文件在磁盘上只剩这最后 1 份了！\n\n{node.Path}\n\n如果现在移入回收站，原文件将被全部移走（之后只能去回收站找回）。确定仍要移入回收站吗？";
                if (!ActionDialog.Confirm(this, "已是最后一份原件", warn, "仍要移入回收站"))
                    return;
            }
        }

        var message = $"所选项目\n{node.Path}\n\n大小：{node.SizeText}\n这是什么：{node.Purpose}\n\n删后影响：{node.Assessment.Impact}\n\n安全提示：移入 Windows 回收站后随时可还原；如果超出回收站容量限制会自动中止，绝不静默永久删除。";
        if (!ActionDialog.Confirm(this, "移入回收站", message, "移入回收站")) return;

        SetBusy(true, "正在安全移入回收站…");
        var moved = false;
        try
        {
            await Task.Run(() => RecycleBinService.MoveToRecycleBin(node.Path));
            OperationLog.TryWrite("recycle-bin", new { node.Path, node.Bytes, node.IsDirectory });
            moved = true;
            ActionDialog.Info(this, "已移入回收站", $"已移入 Windows 回收站：\n{node.Path}\n\n（如需彻底释放磁盘余量，可打开回收站清空。）");
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "回收站操作结束"); }

        if (moved && scannedRoot != null)
        {
            RefreshDrive(scannedRoot);
            if (diskResult != null && diskResult.Root.RemoveChildAndRecalculate(node))
            {
                RefreshActiveDiskView();
                var currentTree = diskResult;
                _ = Task.Run(() => diskScanner.PersistUpdatedResult(currentTree));
            }
            else
            {
                await ScanLocationAsync(scannedRoot);
            }
            DiskStatus.Text = $"已移入回收站：{node.Name}（{node.SizeText}），列表已同步更新。";
        }
    }

    private async void OnSelectedMigrate(object sender, RoutedEventArgs e)
    {
        if (busy || selectedDiskNode == null || !selectedCanMigrate) return;
        if (diskResult?.IsPreview == true)
        {
            var selectedPath = selectedDiskNode.Path;
            if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
            selectedDiskNode = FindNodeByPath(diskResult.Root, selectedPath) ?? selectedDiskNode;
        }
        var node = selectedDiskNode;
        var scannedRoot = diskResult?.Root.Path;
        var defaultLinksDir = Path.Combine(GetCurrentGuardRoot(), "links");
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要搬去的目标位置（将在其中新建同名目录，原位置自动无感对接）"
        };
        if (Directory.Exists(defaultLinksDir)) dialog.InitialDirectory = defaultLinksDir;
        if (dialog.ShowDialog(this) != true) return;

        var destParent = dialog.FolderName;
        var check = SafetyGuard.CanMigrate(node.Path, destParent);
        if (!check.Allowed)
        {
            ActionDialog.Info(this, "不能搬到这个位置", check.Reason);
            return;
        }

        var targetPath = Path.Combine(Path.GetFullPath(destParent), node.Name);
        var confirmMsg = $"原文件夹：\n{node.Path}\n\n当前大小：{node.SizeText}\n\n将无感搬至：\n{targetPath}\n\n搬完后原位置会自动变成通道，原来用它的软件完全不需要修改任何设置；如果搬家时相关软件正在运行请先关闭。之后随时可在「还原与工具」一键搬回原位。";
        if (!ActionDialog.Confirm(this, "无感搬家到其他盘", confirmMsg, "开始安全搬家")) return;

        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        SetBusy(true, $"正在无感搬家 {node.Name}…");
        var progress = new Progress<MigrationProgress>(p =>
        {
            var detail = p.TotalFiles > 0 ? $"{p.Stage} ({p.CopiedFiles:N0}/{p.TotalFiles:N0} · {Format.Bytes(p.CopiedBytes)}/{Format.Bytes(p.TotalBytes)})" : p.Stage;
            Footer.Text = detail;
            DiskStatus.Text = detail;
        });

        MigrationOutcome? outcome = null;
        try
        {
            outcome = await Task.Run(() => folderMigration.Migrate(
                node.Path, destParent, node.Name, [], recoveryStore, progress, token), token);
            RefreshUnifiedBackups();
            RefreshFolderGuardItems();
            RefreshGuardDrives();
            RefreshDrive();
            ActionDialog.Info(this, "无感搬家完成", outcome.Summary + "\n\n如需搬回原盘，请在「还原与工具」中点击「一键还原所选项」。");
        }
        catch (OperationCanceledException) { DiskStatus.Text = "搬家已取消，原文件夹完好无损。"; }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "搬家完成"); }

        if (outcome != null && scannedRoot != null)
        {
            if (diskResult != null && diskResult.Root.ConvertToLinkAndRecalculate(node, outcome.Record.TargetPath))
            {
                RefreshActiveDiskView();
                var currentTree = diskResult;
                _ = Task.Run(() => diskScanner.PersistUpdatedResult(currentTree));
            }
            else
            {
                await ScanLocationAsync(scannedRoot);
            }
            DiskStatus.Text = $"已无感搬家 {node.Name}（{node.SizeText}）→ {outcome.Record.TargetPath}";
        }
    }

    private void OnOpenRecycleBin(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "shell:RecycleBinFolder" }, UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void OnSelectedUninstall(object sender, RoutedEventArgs e)
    {
        if (busy || selectedOwner == null) return;
        MainTabs.SelectedIndex = 2;
        if (AppFilterAllButton != null) AppFilterAllButton.IsChecked = true;
        Search.Text = selectedOwner.Name;
        SelectAppInGrid(selectedOwner);
        OnUninstall(sender, e);
    }
}
