using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class MainWindow
{
    private readonly EnvGuardService envGuard = new();
    private readonly FolderMigrationService folderMigration = new();
    private readonly RecoveryStore recoveryStore = RecoveryStore.Default;
    private readonly HogSnapshotStore hogSnapshots = new();
    private DiskAssistantSettings appSettings = AppSettings.Load();
    private IReadOnlyList<DriveHealthInfo> guardDrives = [];
    private IReadOnlyList<EnvGuardItem> envGuardItems = [];
    private List<FolderGuardItem> folderGuardItems = [];
    private IReadOnlyList<UnifiedRecoveryItem> unifiedRecoveryItems = [];
    private CancellationTokenSource? folderSizeCancellation;
    private bool updatingGuardControls;
    private bool guardAutoDiscoveryRan;

    private sealed class UnifiedRecoveryItem(
        string typeLabel,
        string badgeKind,
        string title,
        string detail,
        DateTimeOffset sortTime,
        MigrationRecord? migration = null,
        EnvBackupRecord? env = null,
        string? registryBackupPath = null)
    {
        public string TypeLabel { get; } = typeLabel;
        public string BadgeKind { get; } = badgeKind;
        public string Title { get; } = title;
        public string Detail { get; } = detail;
        public DateTimeOffset SortTime { get; } = sortTime;
        public string TimeText { get; } = sortTime.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        public MigrationRecord? Migration { get; } = migration;
        public EnvBackupRecord? Env { get; } = env;
        public string? RegistryBackupPath { get; } = registryBackupPath;
    }

    private void InitializeGuardPage()
    {
        appSettings = AppSettings.Load();
        RefreshGuardDrives();
        RefreshEnvGuardItems();
        RefreshFolderGuardItems(includeAutoDiscovery: false);
        RefreshIndexStatus();
        RefreshUnifiedBackups();
    }

    private void EnsureGuardAutoDiscoveryStarted()
    {
        if (guardAutoDiscoveryRan || Environment.GetCommandLineArgs().Contains("--smoke")) return;
        guardAutoDiscoveryRan = true;
        RefreshFolderGuardItems(includeAutoDiscovery: true);
    }

    private void RefreshGuardDrives()
    {
        updatingGuardControls = true;
        try
        {
            guardDrives = envGuard.InspectTargetDrives();
            GuardDriveSelector.ItemsSource = guardDrives;
            var configuredRoot = appSettings.GuardRoot;
            if (string.IsNullOrWhiteSpace(configuredRoot) && guardDrives.Count > 0)
                configuredRoot = Path.Combine(guardDrives[0].Root, "DiskGuard");
            GuardRootBox.Text = configuredRoot ?? "未检测到非系统磁盘";

            if (!string.IsNullOrWhiteSpace(configuredRoot) && Path.IsPathFullyQualified(configuredRoot))
            {
                var rootDrive = Path.GetPathRoot(Path.GetFullPath(configuredRoot));
                GuardDriveSelector.SelectedItem = guardDrives.FirstOrDefault(d =>
                    d.Root.Equals(rootDrive, StringComparison.OrdinalIgnoreCase));
            }
            else if (guardDrives.Count > 0)
            {
                GuardDriveSelector.SelectedIndex = 0;
            }
            UpdateGuardDriveWarning();
            UpdateGuardDriveFlowHeader();
        }
        finally
        {
            updatingGuardControls = false;
        }
    }

    private void UpdateGuardDriveFlowHeader()
    {
        if (SourceCDriveWaterline == null || TargetDriveWaterline == null) return;
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        try
        {
            var sysDrive = new DriveInfo(sysRoot);
            if (sysDrive.IsReady && sysDrive.TotalSize > 0)
            {
                var ratio = Math.Clamp((sysDrive.TotalSize - sysDrive.AvailableFreeSpace) / (double)sysDrive.TotalSize, 0d, 1d);
                var pct = ratio * 100d;
                SourceCDriveTitle.Text = $"源盘 · {sysRoot.TrimEnd('\\')}";
                SourceCDriveSub.Text = $"{pct:F0}% · 剩 {Format.Bytes(sysDrive.AvailableFreeSpace)}";
                SourceCDriveWaterline.UsedRatio = ratio;
                SourceCDriveWaterline.WarningLevel = pct >= 90 ? 2 : pct >= 80 ? 1 : 0;
                SourceCDriveSub.Foreground = pct >= 90
                    ? ThemeManager.GetBrush("DangerTextBrush")
                    : pct >= 80
                        ? ThemeManager.GetBrush("WarnTextBrush")
                        : ThemeManager.GetBrush("InkMutedBrush");
            }
        }
        catch { }

        if (GuardDriveSelector?.SelectedItem is DriveHealthInfo target && target.TotalBytes > 0)
        {
            var usedRatio = Math.Clamp(target.UsedPercent / 100d, 0d, 1d);
            TargetDriveWaterline.UsedRatio = Math.Clamp(1d - usedRatio, 0.02d, 1d);
            TargetDriveSub.Text = $"剩 {Format.Bytes(target.FreeBytes)}";
            TargetDriveSub.Foreground = target.IsHighLoad
                ? ThemeManager.GetBrush("WarnTextBrush")
                : ThemeManager.GetBrush("SafeTextBrush");
        }
        else
        {
            TargetDriveWaterline.UsedRatio = 0;
            TargetDriveSub.Text = "";
        }
    }

    private void UpdateGuardDriveWarning()
    {
        if (GuardDriveSelector.SelectedItem is DriveHealthInfo drive && drive.IsHighLoad)
        {
            GuardDriveWarningText.Text = $"提示：{drive.Root.TrimEnd('\\')} 当前已用 {drive.UsedPercent:F1}%（只剩 {Format.Bytes(drive.FreeBytes)}）。如果它快满了，可以先在「全盘清理」里腾出空间再搬家。";
            GuardDriveWarning.Visibility = Visibility.Visible;
        }
        else if (guardDrives.Count == 0)
        {
            GuardDriveWarningText.Text = "未检测到其他本地磁盘，无感搬家和改默认路径暂不可用。";
            GuardDriveWarning.Visibility = Visibility.Visible;
        }
        else
        {
            GuardDriveWarning.Visibility = Visibility.Collapsed;
        }
    }

    private string GetCurrentGuardRoot()
    {
        var guardRoot = GuardRootBox.Text.Trim();
        return !string.IsNullOrWhiteSpace(guardRoot) && Path.IsPathFullyQualified(guardRoot) ? guardRoot : @"F:\DiskGuard";
    }

    private IReadOnlyList<EnvGuardItem> GetVisibleEnvGuardItems()
    {
        if (EnvOnlyDetectedCheck?.IsChecked == true)
        {
            var detected = envGuardItems.Where(i => i.IsDetectedLocally).ToArray();
            if (detected.Length > 0) return detected;
        }
        return envGuardItems;
    }

    private void RefreshEnvGuardItems()
    {
        foreach (var item in envGuardItems)
            item.PropertyChanged -= OnEnvGuardItemChanged;

        envGuardItems = envGuard.InspectAll(GetCurrentGuardRoot());
        foreach (var item in envGuardItems)
            item.PropertyChanged += OnEnvGuardItemChanged;

        EnvGuardGrid.ItemsSource = GetVisibleEnvGuardItems();
        UpdateEnvGuardSummary();
    }

    private void OnEnvFilterChanged(object sender, RoutedEventArgs e)
    {
        if (EnvGuardGrid == null) return;
        EnvGuardGrid.ItemsSource = GetVisibleEnvGuardItems();
        UpdateEnvGuardSummary();
    }

    private async void RefreshFolderGuardItems(bool includeAutoDiscovery = true)
    {
        folderSizeCancellation?.Cancel();
        folderSizeCancellation?.Dispose();
        var source = folderSizeCancellation = new CancellationTokenSource();
        var token = source.Token;

        var guardRoot = GetCurrentGuardRoot();
        var known = folderMigration.DiscoverKnownTargets(guardRoot, recoveryStore).ToList();
        folderGuardItems = CDriveHogScanner.SortItems(known).ToList();
        FolderGuardGrid.ItemsSource = folderGuardItems;
        UpdateFolderGuardSummary();

        if (Environment.GetCommandLineArgs().Contains("--smoke")) return;

        StopHogScanButton.Visibility = includeAutoDiscovery ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            await Task.Run(() =>
            {
                var snapMap = hogSnapshots.Load();
                var now = DateTimeOffset.UtcNow;
                var recentCutoff = now.AddDays(-7);

                foreach (var item in known)
                {
                    if (token.IsCancellationRequested) break;
                    if (!item.CanMigrate)
                    {
                        if (item.Status == FolderGuardStatus.AlreadyMigrated)
                            snapMap.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.SourcePath)));
                        continue;
                    }
                    var (bytes, latest) = FolderMigrationService.ComputeDirectoryStats(item.SourcePath, token);
                    if (token.IsCancellationRequested) break;
                    var growth = HogSnapshotStore.Observe(snapMap, item.SourcePath, bytes, now);
                    var recent = latest.HasValue && latest.Value >= recentCutoff;
                    Dispatcher.Invoke(() =>
                    {
                        if (!token.IsCancellationRequested)
                        {
                            item.SetStats(bytes, growth, recent);
                            ReorderFolderGuardList();
                        }
                    });
                }
                hogSnapshots.Save(snapMap);

                if (includeAutoDiscovery && !token.IsCancellationRequested)
                {
                    CDriveHogScanner.DiscoverAutoHogs(
                        guardRoot,
                        known,
                        hogSnapshots,
                        token,
                        discovered =>
                        {
                            Dispatcher.Invoke(() =>
                            {
                                if (token.IsCancellationRequested) return;
                                folderGuardItems.Add(discovered);
                                ReorderFolderGuardList();
                            });
                        });
                }
            }, token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            StopHogScanButton.Visibility = Visibility.Collapsed;
            UpdateFolderGuardSummary();
        }
    }

    private void ReorderFolderGuardList()
    {
        var selectedPath = (FolderGuardGrid.SelectedItem as FolderGuardItem)?.SourcePath;
        folderGuardItems = CDriveHogScanner.SortItems(folderGuardItems).ToList();
        FolderGuardGrid.Tag = folderGuardItems.Where(i => i.Bytes.HasValue).Select(i => i.Bytes!.Value).DefaultIfEmpty(0).Max();
        FolderGuardGrid.ItemsSource = folderGuardItems;
        if (selectedPath != null)
            FolderGuardGrid.SelectedItem = folderGuardItems.FirstOrDefault(i =>
                i.SourcePath.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
        UpdateFolderGuardSummary();
    }

    private void OnStopHogScan(object sender, RoutedEventArgs e) => folderSizeCancellation?.Cancel();

    private void UpdateFolderGuardSummary()
    {
        if (FolderGuardSummary == null) return;
        var migrated = folderGuardItems.Count(i => i.Status == FolderGuardStatus.AlreadyMigrated);
        var pending = folderGuardItems.Count(i => i.CanMigrate);
        var totalPendingBytes = folderGuardItems.Where(i => i.CanMigrate && i.Bytes.HasValue).Sum(i => i.Bytes!.Value);
        FolderGuardSummary.Text = pending > 0
            ? $"发现 {pending} 个 C 盘大户（共 {Format.Bytes(totalPendingBytes)}）· 已无感搬走 {migrated} 个"
            : $"已无感搬走 {migrated} 个 · 暂未发现其他待搬大户";
        UpdateFolderMigrateButtonState();
    }

    private void UpdateFolderMigrateButtonState()
    {
        if (GuardMigrateFolderButton == null) return;
        GuardMigrateFolderButton.IsEnabled = !busy &&
            FolderGuardGrid?.SelectedItem is FolderGuardItem { CanMigrate: true } &&
            guardDrives.Count > 0;
    }

    private void OnFolderGuardSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFolderMigrateButtonState();

    private void OnEnvGuardItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateEnvGuardSummary();

    private void UpdateEnvGuardSummary()
    {
        var visible = GetVisibleEnvGuardItems();
        var protectedCount = envGuardItems.Count(i => i.Status == EnvGuardStatus.AlreadyOnOtherDrive);
        var detectedCount = envGuardItems.Count(i => i.IsDetectedLocally);
        var selectedCount = visible.Count(i => i.IsSelected && i.CanSelect);

        if (EnvGuardSummary != null)
            EnvGuardSummary.Text = $"已改道 {protectedCount}/{envGuardItems.Count} · 当前列表待改道 {selectedCount} 项";
        if (EnvGuardExpander != null)
            EnvGuardExpander.Header = $"改 AI 与开发工具默认下载路径（已检测到 {detectedCount} 个常用工具 · 已改道 {protectedCount} 项）";
        if (GuardApplyEnvButton != null)
            GuardApplyEnvButton.IsEnabled = !busy && selectedCount > 0 && guardDrives.Count > 0;
    }

    private void RefreshIndexStatus()
    {
        var indexDir = AppSettings.ResolveIndexDirectory();
        var bytes = ScanIndexStore.GetAllIndexSizeBytes(indexDir);
        if (IndexStatusText != null)
        {
            IndexStatusText.Text = bytes > 0
                ? $"当前位置：{indexDir}（全部磁盘快照共占 {Format.Bytes(bytes)}）"
                : $"当前位置：{indexDir}（尚无缓存文件）";
        }
        if (GuardRelocateIndexButton != null)
            GuardRelocateIndexButton.IsEnabled = !busy && guardDrives.Count > 0;
        if (GuardClearIndexButton != null)
            GuardClearIndexButton.IsEnabled = !busy && bytes > 0;
    }

    private void OnGuardDriveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingGuardControls || GuardDriveSelector.SelectedItem is not DriveHealthInfo drive) return;
        var nextRoot = Path.Combine(drive.Root, "DiskGuard");
        GuardRootBox.Text = nextRoot;
        appSettings = appSettings with { GuardRoot = nextRoot, Theme = ThemeManager.CurrentTheme };
        AppSettings.Save(appSettings);
        UpdateGuardDriveWarning();
        UpdateGuardDriveFlowHeader();
        RefreshEnvGuardItems();
        RefreshFolderGuardItems(includeAutoDiscovery: true);
    }

    private void OnPickGuardRoot(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择其他盘存放目录（例如 F:\\DiskGuard）" };
        if (dialog.ShowDialog(this) != true) return;
        var chosen = Path.GetFullPath(dialog.FolderName);
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var chosenRoot = Path.GetPathRoot(chosen) ?? "";
        if (chosenRoot.Equals(sysRoot, StringComparison.OrdinalIgnoreCase))
        {
            ActionDialog.Info(this, "不能选系统盘", "搬家存放目录必须在 C 盘以外的其他盘（例如 E 盘或 F 盘）。");
            return;
        }
        GuardRootBox.Text = chosen;
        appSettings = appSettings with { GuardRoot = chosen, Theme = ThemeManager.CurrentTheme };
        AppSettings.Save(appSettings);
        updatingGuardControls = true;
        try
        {
            GuardDriveSelector.SelectedItem = guardDrives.FirstOrDefault(d =>
                d.Root.Equals(chosenRoot, StringComparison.OrdinalIgnoreCase));
            UpdateGuardDriveWarning();
            UpdateGuardDriveFlowHeader();
        }
        finally
        {
            updatingGuardControls = false;
        }
        RefreshEnvGuardItems();
        RefreshFolderGuardItems(includeAutoDiscovery: true);
    }

    private void OnRefreshGuard(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        guardAutoDiscoveryRan = true;
        RefreshGuardDrives();
        RefreshEnvGuardItems();
        RefreshFolderGuardItems(includeAutoDiscovery: true);
        GuardActionStatus.Text = "正在重新扫描 C 盘数据大户与磁盘余量…";
    }

    private async void OnApplyEnvGuard(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var selected = GetVisibleEnvGuardItems().Where(i => i.IsSelected && i.CanSelect).ToArray();
        if (selected.Length == 0) return;
        var guardRoot = GetCurrentGuardRoot();
        var preview = string.Join("\n", selected.Select(i => $"{i.DisplayName}（{i.VariableName}） → {i.PlannedTargetPath}"));
        var message = $"即将把以下 {selected.Length} 个工具的默认下载目录改道到其他盘（原值会自动备份，随时可在「还原与工具」撤回）：\n\n{preview}\n\n提示：新打开的命令行或开发工具立即生效；当前已经开着的软件重启一次后生效。";
        if (!ActionDialog.Confirm(this, "改默认下载路径", message, "确认改道")) return;

        SetBusy(true, "正在更新默认路径设置…");
        try
        {
            var result = await Task.Run(() => envGuard.Apply(selected, guardRoot, recoveryStore));
            OperationLog.TryWrite("env-guard-apply", new { guardRoot, result.Applied, result.Skipped, result.Details });
            GuardActionStatus.Text = $"已完成：{result.Applied} 项默认路径已改道到其他盘。";
            RefreshEnvGuardItems();
            RefreshUnifiedBackups();
            ActionDialog.Info(this, "默认路径已改道",
                $"已保存 {result.Applied} 项，跳过 {result.Skipped} 项。\n\n" + string.Join("\n", result.Details));
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "设置更新完成"); }
    }

    private async void OnMigrateSelectedKnownFolder(object sender, RoutedEventArgs e)
    {
        if (busy || FolderGuardGrid.SelectedItem is not FolderGuardItem item || !item.CanMigrate) return;
        await ExecuteFolderMigrationAsync(
            item.SourcePath,
            Path.GetDirectoryName(item.TargetPath)!,
            Path.GetFileName(item.TargetPath),
            item.DisplayName,
            item.Bytes,
            item.Rule.RelatedProcesses,
            item.Rule.PreferOfficialMigration);
    }

    private async void OnCustomFolderMigrate(object sender, RoutedEventArgs e)
    {
        if (busy || guardDrives.Count == 0) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择想要无感搬家的 C 盘文件夹" };
        if (dialog.ShowDialog(this) != true) return;

        var sourcePath = Path.GetFullPath(dialog.FolderName);
        var destParent = Path.Combine(GetCurrentGuardRoot(), "links");
        var check = SafetyGuard.CanMigrate(sourcePath, destParent);
        if (!check.Allowed)
        {
            ActionDialog.Info(this, "该文件夹不能搬家", check.Reason);
            return;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourcePath));
        long? bytes = null;
        try { bytes = await Task.Run(() => FolderMigrationService.ComputeDirectorySize(sourcePath, CancellationToken.None)); }
        catch { }
        await ExecuteFolderMigrationAsync(sourcePath, destParent, name, name, bytes, [], false);
    }

    private async Task ExecuteFolderMigrationAsync(
        string sourcePath,
        string destParent,
        string targetFolderName,
        string displayName,
        long? knownBytes,
        IReadOnlyList<string> relatedProcesses,
        bool preferOfficialMigration)
    {
        var sizeNote = knownBytes.HasValue ? Format.Bytes(knownBytes.Value) : "正在统计";
        var targetFull = Path.Combine(destParent, targetFolderName);
        var officialTip = preferOfficialMigration
            ? "\n\n【温馨提示】微信更推荐在软件「设置 → 文件管理 → 更改」中官方迁移；如坚持在此无感搬家，请务必先完全退出微信。"
            : "";
        var processTip = relatedProcesses.Count > 0
            ? $"\n搬家前请确保已退出对应软件（会检测：{string.Join("、", relatedProcesses)}）。"
            : "";
        var confirmMsg = $"原位置（C 盘）：\n{sourcePath}\n\n当前占了：{sizeNote}\n\n搬到目标盘：\n{targetFull}\n\n搬完后原位置会自动建好“快捷通道”，软件完全感知不到变化，照常打开即可；随时也能在「还原与工具」一键搬回。{processTip}{officialTip}";
        if (!ActionDialog.Confirm(this, "无感搬家到其他盘", confirmMsg, "开始安全搬家")) return;

        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        SetBusy(true, $"正在无感搬家 {displayName}…");
        var progress = new Progress<MigrationProgress>(p =>
        {
            var detail = p.TotalFiles > 0 ? $"{p.Stage} ({p.CopiedFiles:N0}/{p.TotalFiles:N0} · {Format.Bytes(p.CopiedBytes)}/{Format.Bytes(p.TotalBytes)})" : p.Stage;
            Footer.Text = detail;
            GuardActionStatus.Text = detail;
        });

        try
        {
            var outcome = await Task.Run(() => folderMigration.Migrate(
                sourcePath, destParent, displayName, relatedProcesses,
                recoveryStore, progress, token, allowSameVolumeForTest: false, targetFolderName: targetFolderName), token);
            hogSnapshots.RemovePath(sourcePath);
            GuardActionStatus.Text = outcome.Summary;
            RefreshFolderGuardItems(includeAutoDiscovery: true);
            RefreshUnifiedBackups();
            RefreshGuardDrives();
            RefreshDrive();
            ActionDialog.Info(this, "无感搬家成功", outcome.Summary + "\n\n如需搬回原位，可在「还原与工具」点击「一键还原所选项」。");
        }
        catch (OperationCanceledException) { GuardActionStatus.Text = "搬家已取消，原文件夹保持原样。"; }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "搬家流程结束"); }
    }

    private async void OnRelocateIndex(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var guardRoot = GuardRootBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(guardRoot) || !Path.IsPathFullyQualified(guardRoot))
        {
            ActionDialog.Info(this, "请先选择目标盘目录", "请先在「防占 C 盘」选定非系统盘存放目录（例如 F:\\DiskGuard）。");
            return;
        }
        var targetDir = Path.Combine(guardRoot, "app-data");
        var sourceDir = AppSettings.ResolveIndexDirectory();
        var size = ScanIndexStore.GetAllIndexSizeBytes(sourceDir);
        if (!ActionDialog.Confirm(this, "把扫描缓存迁出 C 盘",
            $"将把磁盘扫描缓存统一存放到：\n{targetDir}\n\n当前共占空间：{Format.Bytes(size)}。迁移后下次打开各个盘仍可秒出历史记录。",
            "确认迁出"))
            return;

        SetBusy(true, "正在迁出扫描缓存…");
        try
        {
            diskScanner.ClearLast();
            await Task.Run(() => ScanIndexStore.RelocateAllIndexes(sourceDir, targetDir));
            appSettings = appSettings with { CustomIndexDirectory = targetDir, Theme = ThemeManager.CurrentTheme };
            AppSettings.Save(appSettings);
            OperationLog.TryWrite("relocate-index", new { sourceDir, targetDir, size });
            RefreshIndexStatus();
            RefreshDrive();
            RefreshGuardDrives();
            RecoveryStatus.Text = $"扫描缓存已迁出至 {targetDir}。";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "缓存迁移结束"); }
    }

    private async void OnClearIndex(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dir = AppSettings.ResolveIndexDirectory();
        var size = ScanIndexStore.GetAllIndexSizeBytes(dir);
        if (size == 0) return;
        if (!ActionDialog.Confirm(this, "清空扫描缓存",
            $"将清除本工具保存的各盘扫描历史快照（{Format.Bytes(size)}）：\n{dir}\n\n不会影响磁盘上的任何文件，需要时随时可以重新扫描。",
            "清空缓存"))
            return;

        SetBusy(true, "正在清空扫描缓存…");
        try
        {
            diskScanner.ClearLast();
            await Task.Run(() => ScanIndexStore.ClearAllIndexes(dir));
            OperationLog.TryWrite("clear-index", new { dir, size });
            RefreshIndexStatus();
            RefreshDrive();
            RefreshGuardDrives();
            RecoveryStatus.Text = $"已清空全部扫描缓存，释放 {Format.Bytes(size)}。";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "缓存清理完成"); }
    }

    private void RefreshUnifiedBackups()
    {
        if (UnifiedRecoveryGrid == null) return;
        var items = new List<UnifiedRecoveryItem>();

        foreach (var m in recoveryStore.ListMigrations())
        {
            items.Add(new("目录搬家", "safe", m.DisplayName,
                $"{m.SourcePath}  →  {m.TargetPath}（{Format.Bytes(m.Bytes)}）",
                m.Timestamp, migration: m));
        }

        foreach (var e in recoveryStore.ListEnvBackups())
        {
            var prev = string.IsNullOrEmpty(e.PreviousValue) ? "系统默认位置" : e.PreviousValue;
            items.Add(new("默认路径", "info", $"{e.DisplayName}（{e.VariableName}）",
                $"现路径：{e.NewValue}  ·  原路径：{prev}",
                e.Timestamp, env: e));
        }

        var regDir = Path.Combine(OperationLog.DataDirectory, "backups");
        if (Directory.Exists(regDir))
        {
            foreach (var path in Directory.GetFiles(regDir, "*.json"))
            {
                try
                {
                    var backup = JsonSerializer.Deserialize<RegistryBackupRecord>(File.ReadAllText(path));
                    if (backup != null)
                    {
                        var created = new DateTimeOffset(File.GetCreationTimeUtc(path), TimeSpan.Zero);
                        var hiveName = backup.Hive == Microsoft.Win32.RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        var targetDesc = string.IsNullOrEmpty(backup.SingleValueName)
                            ? $@"{hiveName}\{backup.KeyPath}（{backup.View}）"
                            : $@"{hiveName}\{backup.KeyPath} [{backup.SingleValueName}]";
                        items.Add(new("注册表", "warn", $"{backup.Product}",
                            $"已清理并备份：{targetDesc}",
                            created, registryBackupPath: path));
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
        }

        unifiedRecoveryItems = items.OrderByDescending(i => i.SortTime).ToArray();
        UnifiedRecoveryGrid.ItemsSource = unifiedRecoveryItems;
        UnifiedRecoveryCount.Text = unifiedRecoveryItems.Count == 0 ? "暂无记录" : $"共 {unifiedRecoveryItems.Count} 条可撤回记录";
        UpdateUnifiedRestoreButtonState();
    }

    private void OnRefreshUnifiedBackups(object sender, RoutedEventArgs e) => RefreshUnifiedBackups();

    private void OnUnifiedRecoverySelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateUnifiedRestoreButtonState();

    private void UpdateUnifiedRestoreButtonState()
    {
        if (UnifiedRestoreButton != null)
            UnifiedRestoreButton.IsEnabled = !busy && UnifiedRecoveryGrid?.SelectedItem is UnifiedRecoveryItem;
    }

    private async void OnUnifiedRestore(object sender, RoutedEventArgs e)
    {
        if (busy || UnifiedRecoveryGrid.SelectedItem is not UnifiedRecoveryItem selected) return;

        if (selected.Migration is { } rec)
        {
            if (!ActionDialog.Confirm(this, "把文件夹搬回原位",
                $"项目：{rec.DisplayName}\nC 盘原路径：{rec.SourcePath}\n目标盘数据：{rec.TargetPath}\n\n将安全把文件复制回原位并核对完整性，随后恢复为普通文件夹并删掉目标盘副本。请先退出相关软件。",
                "确认搬回原位"))
                return;

            cancellation.Dispose(); cancellation = new();
            var token = cancellation.Token;
            SetBusy(true, $"正在搬回 {rec.DisplayName}…");
            var progress = new Progress<MigrationProgress>(p =>
            {
                var detail = p.TotalFiles > 0 ? $"{p.Stage} ({p.CopiedFiles:N0}/{p.TotalFiles:N0})" : p.Stage;
                Footer.Text = detail;
                RecoveryStatus.Text = detail;
            });

            try
            {
                var summary = await Task.Run(() => folderMigration.Restore(rec, recoveryStore, progress, token), token);
                RecoveryStatus.Text = summary;
                RefreshUnifiedBackups();
                RefreshFolderGuardItems(includeAutoDiscovery: true);
                RefreshGuardDrives();
                RefreshDrive();
                ActionDialog.Info(this, "搬回完成", summary);
            }
            catch (OperationCanceledException) { RecoveryStatus.Text = "搬回已取消，原状态不变。"; }
            catch (Exception ex) { ShowError(ex); }
            finally { SetBusy(false, "还原完成"); }
        }
        else if (selected.Env is { } envRec)
        {
            var previousDesc = string.IsNullOrEmpty(envRec.PreviousValue)
                ? "删除该配置（恢复成默认路径）"
                : $"还原为：{envRec.PreviousValue}";
            if (!ActionDialog.Confirm(this, "还原默认路径",
                $"工具：{envRec.DisplayName}（{envRec.VariableName}）\n目前路径：{envRec.NewValue}\n\n还原后将：{previousDesc}\n（已经下载到其他盘的文件不会删除。）",
                "确认还原"))
                return;

            try
            {
                envGuard.Rollback(envRec, recoveryStore);
                OperationLog.TryWrite("env-guard-rollback", envRec);
                RefreshUnifiedBackups();
                RefreshEnvGuardItems();
                RecoveryStatus.Text = $"已还原 {envRec.DisplayName} 的默认路径。";
            }
            catch (Exception ex) { ShowError(ex); }
        }
        else if (!string.IsNullOrWhiteSpace(selected.RegistryBackupPath))
        {
            if (!ActionDialog.Confirm(this, "恢复软件设置", "将还原卸载前备份的注册表配置；如当前已有新设置会自动避让不覆盖。", "恢复设置"))
                return;
            try
            {
                RegistryBackup.Restore(selected.RegistryBackupPath);
                RecoveryStatus.Text = $"已恢复：{selected.Title}。";
            }
            catch (UnauthorizedAccessException)
            {
                ActionDialog.Info(this, "需要管理员权限", "该注册表备份位于系统全局区（HKLM），请以管理员身份运行本程序后再执行还原。");
            }
            catch (System.Security.SecurityException)
            {
                ActionDialog.Info(this, "需要管理员权限", "该注册表备份位于系统全局区（HKLM），请以管理员身份运行本程序后再执行还原。");
            }
            catch (Exception ex) { ShowError(ex); }
        }
    }
}
