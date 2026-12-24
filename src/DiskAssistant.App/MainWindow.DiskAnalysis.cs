using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class MainWindow
{
    private TreeScanResult? diskResult;
    private readonly DiskScanService diskScanner = new(ScanIndexStore.ForDirectory(() =>
        Environment.GetCommandLineArgs().Contains("--smoke") && !Environment.GetCommandLineArgs().Contains("--smoke-restore")
            ? Path.Combine(Environment.CurrentDirectory, ".test-data", "ui-smoke-index")
            : AppSettings.ResolveIndexDirectory()));
    private bool refreshingDisk;
    private bool switchingDrive;
    private int driveSwitchGeneration;
    private CancellationTokenSource? driveSwitchCts;
    private Task<TreeScanResult?>? driveHydrationTask;
    private int driveHydrationGeneration;
    private ScanNode? currentDirectory;
    private bool diskFiltering;
    private DiskFilterKind currentFilter = DiskFilterKind.Folders;
    private bool mapMode;
    private IReadOnlyList<DuplicateGroup> currentDuplicateGroups = [];
    private CancellationTokenSource? inspectionCancellation;
    private Task selectedInspectionTask = Task.CompletedTask;
    private FileInspection? selectedInspection;
    private readonly AiConnection aiConnection = new();
    private string selectedDriveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    private IReadOnlyList<DriveCardItem> driveCards = [];
    private ScanNode? contextMenuDiskNode;
    private ResolvedDiskLocation? contextMenuLocation;
    private bool suppressNextDiskContextMenu;
    private bool syncingSelection;
    private string currentSelectedBadgeKind = "info";
    private IReadOnlySet<ScanNode>? currentSafeHighlights;
    private readonly DiskTreeFlattener diskTree = new();
    private readonly ObservableCollection<DiskListItem> diskTreeRows = [];
    private DiskTreeSortField diskTreeSortField = DiskTreeSortField.Bytes;
    private bool diskTreeSortDesc = true;
    private readonly Lazy<IReadOnlyList<string>> knownCacheRoots = new(() =>
        CacheService.Discover()
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Root)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray());

    private sealed class DriveCardItem(string root) : INotifyPropertyChanged
    {
        public string Root { get; } = root;
        public string TitleText { get; private set; } = root.TrimEnd('\\');
        public double UsedPercent { get; private set; }
        public double UsedRatio => Math.Clamp(UsedPercent / 100d, 0d, 1d);
        public int WarningLevel => UsedPercent >= 90 ? 2 : UsedPercent >= 80 ? 1 : 0;
        public long TotalBytes { get; private set; }
        public long UsedBytes { get; private set; }
        public long FreeBytes { get; private set; }
        public string FreeShortText { get; private set; } = "读取中";
        public string SubText { get; private set; } = "准备就绪";
        public bool IsSelected { get; private set; }
        public Brush CardBackground { get; private set; } = ThemeManager.GetBrush("CardBgBrush");
        public Brush CardBorderBrush { get; private set; } = ThemeManager.GetBrush("CardBorderBrush");
        public Thickness CardBorderThickness { get; private set; } = new(1);
        public Brush FreeTextBrush { get; private set; } = ThemeManager.GetBrush("InkMutedBrush");

        public event PropertyChangedEventHandler? PropertyChanged;

        public void UpdateMetrics(string title, double usedPct, string freeText, string subText, long totalBytes, long freeBytes)
        {
            TitleText = title;
            UsedPercent = usedPct;
            TotalBytes = totalBytes;
            FreeBytes = freeBytes;
            UsedBytes = Math.Max(0, totalBytes - freeBytes);
            FreeShortText = freeText;
            SubText = subText;
            RefreshThemeBrushes();
        }

        public void SetSelected(bool selected)
        {
            IsSelected = selected;
            RefreshThemeBrushes();
        }

        public void RefreshThemeBrushes()
        {
            CardBackground = IsSelected ? ThemeManager.GetBrush("AccentSoftBgBrush") : ThemeManager.GetBrush("CardBgBrush");
            CardBorderBrush = IsSelected ? ThemeManager.GetBrush("AccentPrimaryBrush") : ThemeManager.GetBrush("CardBorderBrush");
            CardBorderThickness = IsSelected ? new Thickness(1.5) : new Thickness(1);
            FreeTextBrush = WarningLevel switch
            {
                2 => ThemeManager.GetBrush("DangerTextBrush"),
                1 => ThemeManager.GetBrush("WarnTextBrush"),
                _ => ThemeManager.GetBrush("InkMutedBrush")
            };
            NotifyAll();
        }

        private void NotifyAll()
        {
            PropertyChanged?.Invoke(this, new(nameof(TitleText)));
            PropertyChanged?.Invoke(this, new(nameof(UsedPercent)));
            PropertyChanged?.Invoke(this, new(nameof(UsedRatio)));
            PropertyChanged?.Invoke(this, new(nameof(WarningLevel)));
            PropertyChanged?.Invoke(this, new(nameof(FreeShortText)));
            PropertyChanged?.Invoke(this, new(nameof(SubText)));
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            PropertyChanged?.Invoke(this, new(nameof(CardBackground)));
            PropertyChanged?.Invoke(this, new(nameof(CardBorderBrush)));
            PropertyChanged?.Invoke(this, new(nameof(CardBorderThickness)));
            PropertyChanged?.Invoke(this, new(nameof(FreeTextBrush)));
        }
    }

    private void InitializeDrives()
    {
        var cards = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed || d.Name.Equals(selectedDriveRoot, StringComparison.OrdinalIgnoreCase))
            .Select(d => new DriveCardItem(d.Name))
            .ToList();
        if (cards.Count == 0) cards.Add(new DriveCardItem(selectedDriveRoot));
        driveCards = cards;
        DriveCardsControl.ItemsSource = driveCards;
        HighlightSelectedDriveCard(selectedDriveRoot);
        foreach (var card in driveCards) _ = UpdateAndRefreshDriveCardAsync(card);
    }

    private async Task UpdateAndRefreshDriveCardAsync(DriveCardItem card)
    {
        await UpdateDriveCardAsync(card);
        UpdateDiskWaterline();
        UpdateGuardDriveFlowHeader();
    }

    private void HighlightSelectedDriveCard(string root)
    {
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(root)) ?? root;
        selectedDriveRoot = driveRoot;
        foreach (var card in driveCards)
            card.SetSelected(card.Root.Equals(driveRoot, StringComparison.OrdinalIgnoreCase));
        UpdateDiskWaterline();
    }

    private static async Task UpdateDriveCardAsync(DriveCardItem card)
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var (title, pct, freeText, sub, totalBytes, freeBytes) = await Task.Run(() =>
        {
            try
            {
                var drive = new DriveInfo(card.Root);
                if (!drive.IsReady) return (card.Root.TrimEnd('\\'), 0d, "未就绪", "磁盘未就绪", 0L, 0L);
                var total = drive.TotalSize;
                var free = drive.AvailableFreeSpace;
                var usedPct = total > 0 ? 100d * (total - free) / total : 0;
                var shortLetter = card.Root.TrimEnd('\\');
                var role = card.Root.Equals(sysRoot, StringComparison.OrdinalIgnoreCase)
                    ? $"{shortLetter} 系统盘"
                    : string.IsNullOrWhiteSpace(drive.VolumeLabel) || drive.VolumeLabel == "新加卷"
                        ? $"{shortLetter} 盘"
                        : $"{shortLetter} {drive.VolumeLabel}";
                return (role, usedPct, $"{usedPct:F0}%", $"剩 {Format.Bytes(free)}", total, free);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (card.Root.TrimEnd('\\'), 0d, "不可读", "暂不可访问", 0L, 0L);
            }
        });
        card.UpdateMetrics(title, pct, freeText, sub, totalBytes, freeBytes);
    }

    private void UpdateDiskWaterline()
    {
        if (DiskWaterline == null || DiskWaterlinePrefix == null || DiskReclaimableText == null) return;

        var activeCard = driveCards.FirstOrDefault(c => c.Root.Equals(selectedDriveRoot, StringComparison.OrdinalIgnoreCase));
        var totalBytes = activeCard?.TotalBytes ?? 0;
        var usedBytes = activeCard?.UsedBytes ?? 0;
        var usedRatio = activeCard?.UsedRatio ?? 0d;

        long reclaimableBytes = 0;
        if (currentFilter == DiskFilterKind.Duplicates && currentDuplicateGroups.Count > 0)
        {
            reclaimableBytes = currentDuplicateGroups.Sum(g => g.ReclaimableBytes);
        }
        else if (diskResult != null)
        {
            var roots = knownCacheRoots.Value;
            if (roots.Count > 0)
            {
                // 只按已知缓存目录路径匹配，避免对全树每节点调用 Assessment 造成性能损耗
                var scannedRootNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(diskResult.Root.Path));
                foreach (var cacheRoot in roots)
                {
                    if (!ScanCleanupService.Within(cacheRoot, scannedRootNorm)) continue;
                    var hit = FindNodeByPath(diskResult.Root, cacheRoot);
                    if (hit != null && hit.Bytes > 0)
                        reclaimableBytes += hit.Bytes;
                }
            }
        }

        var reclaimRatio = totalBytes > 0 ? Math.Clamp(reclaimableBytes / (double)totalBytes, 0d, usedRatio) : 0d;
        DiskWaterline.UsedRatio = usedRatio;
        DiskWaterline.ReclaimableRatio = reclaimRatio;
        // 顶部主水位线严格遵循克制降噪原则：常规已用保持沉稳冷灰，仅用松石翠点亮可释放段
        DiskWaterline.WarningLevel = 0;

        if (activeCard != null && totalBytes > 0)
        {
            DiskWaterlinePrefix.Text = $"{activeCard.Root.TrimEnd('\\')} 已用 {Format.Bytes(usedBytes)} / {Format.Bytes(totalBytes)}";
            DiskReclaimableText.Text = reclaimableBytes > 0
                ? $"· 可安全释放 {Format.Bytes(reclaimableBytes)}"
                : "";
        }
        else
        {
            DiskWaterlinePrefix.Text = "等待扫描磁盘";
            DiskReclaimableText.Text = "";
        }
    }

    private static ScanNode? FindNodeByPath(ScanNode root, string fullPath)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path));
        if (target.Equals(rootPath, StringComparison.OrdinalIgnoreCase)) return root;
        if (!target.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;

        var rel = target[(rootPath.Length + 1)..];
        var parts = rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var cursor = root;
        foreach (var part in parts)
        {
            var next = cursor.Children.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (next == null) return null;
            cursor = next;
        }
        return cursor;
    }

    private async void OnDriveCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string root }) return;
        if (busy && !switchingDrive) return;

        // 重复点击当前已加载盘（完整或预览）：0 ms 瞬切回空间透视
        if (!switchingDrive && diskResult != null && ScanIndexStore.SameRoot(diskResult.Root.Path, root))
        {
            HighlightSelectedDriveCard(root);
            SubModeExplorerButton.IsChecked = true;
            return;
        }

        HighlightSelectedDriveCard(root);
        SubModeExplorerButton.IsChecked = true;
        await SwitchToDriveAsync(root);
    }

    private static void ReleaseUnusedMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
    }

    private async Task SwitchToDriveAsync(string root)
    {
        driveSwitchCts?.Cancel();
        driveSwitchCts?.Dispose();
        var cts = driveSwitchCts = new CancellationTokenSource();
        var token = cts.Token;
        var gen = ++driveSwitchGeneration;
        driveHydrationTask = null;

        // 优先命中轻量 3 层预览快照（< 50 ms 秒开）或内存中的同卷完整树（0 ms）
        var preview = await Task.Run(() => diskScanner.TryLoadPreview(root, apps));
        if (gen != driveSwitchGeneration || token.IsCancellationRequested)
            return;

        if (preview != null)
        {
            switchingDrive = false;
            diskResult = preview;
            currentFilter = DiskFilterKind.Folders;
            FilterFoldersButton.IsChecked = true;
            currentDuplicateGroups = [];
            PresentDiskResult();
            if (!preview.IsPreview)
            {
                DiskStatus.Text = $"已载入 {root.TrimEnd('\\')} 上次结果（{preview.ScannedUtc.ToLocalTime():MM-dd HH:mm}），如需更新请点「扫描当前盘」。";
                Footer.Text = "就绪";
                return;
            }

            DiskStatus.Text = $"已秒开 {root.TrimEnd('\\')} 概览（{preview.ScannedUtc.ToLocalTime():MM-dd HH:mm}），正在后台载入完整索引…";
            Footer.Text = "正在后台载入完整文件索引…";
            StartBackgroundHydration(root, gen, token);
            return;
        }

        // 未命中预览快照（首次加载老索引或该盘从未扫描）：走可取消完整读取（读完自动生成 .preview）
        switchingDrive = true;
        ClearDiskViewState($"正在切换至 {root.TrimEnd('\\')}…");
        SetBusy(true, $"正在载入 {root.TrimEnd('\\')} 缓存结果…");
        TreeScanResult? cached = null;
        var canceled = false;
        try
        {
            cached = await Task.Run(() => diskScanner.TryLoadCached(root, apps, token), token);
        }
        catch (OperationCanceledException) { canceled = true; }
        catch (Exception ex) { OperationLog.TryWrite("drive-cache-load-error", ex.Message); }
        finally
        {
            if (gen == driveSwitchGeneration)
            {
                switchingDrive = false;
                SetBusy(false, "就绪");
            }
        }

        if (canceled || gen != driveSwitchGeneration || token.IsCancellationRequested)
            return;

        if (cached != null)
        {
            diskResult = cached;
            currentFilter = DiskFilterKind.Folders;
            FilterFoldersButton.IsChecked = true;
            currentDuplicateGroups = [];
            PresentDiskResult();
            DiskStatus.Text = $"已载入 {root.TrimEnd('\\')} 上次结果（{cached.ScannedUtc.ToLocalTime():MM-dd HH:mm}），如需更新请点「扫描当前盘」。";
        }
        else
        {
            ClearDiskViewState($"尚未扫描 {root.TrimEnd('\\')} 盘");
            DiskStatus.Text = $"尚未体检 {root.TrimEnd('\\')} 盘，点击右上角「扫描当前盘」即可开始检查。";
        }
    }

    private void StartBackgroundHydration(string root, int gen, CancellationToken token)
    {
        driveHydrationGeneration = gen;
        driveHydrationTask = Task.Run(() =>
        {
            try { return diskScanner.TryLoadCached(root, apps, token); }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                OperationLog.TryWrite("drive-hydration-error", ex.Message);
                return null;
            }
        }, token);
        _ = CompleteBackgroundHydrationAsync(root, gen, token, driveHydrationTask);
    }

    private async Task CompleteBackgroundHydrationAsync(string root, int gen, CancellationToken token, Task<TreeScanResult?> task)
    {
        var full = await task;
        if (gen != driveSwitchGeneration || token.IsCancellationRequested || full == null)
            return;
        ApplyHydratedDiskResult(root, full);
    }

    private void ApplyHydratedDiskResult(string root, TreeScanResult full)
    {
        if (diskResult != null && !diskResult.IsPreview && ScanIndexStore.SameRoot(diskResult.Root.Path, full.Root.Path))
            return;

        var selectedPath = (LargeFilesGrid.SelectedItem as DiskListItem)?.Path ?? selectedDiskNode?.Path;
        var currentDirPath = currentDirectory?.Path;
        diskResult = full;

        var mappedDir = (!string.IsNullOrEmpty(currentDirPath) ? FindNodeByPath(full.Root, currentDirPath) : null) ?? full.Root;
        currentDirectory = mappedDir;

        // 仅在仍停留在当前盘顶层浏览态时静默替换视图，保留已展开目录与选中项不闪烁
        if (currentFilter == DiskFilterKind.Folders && !busy)
        {
            syncingSelection = true;
            try
            {
                RebuildDiskTreeRows(mappedDir, preserveSelectionPath: selectedPath);
                SyncChartsWithNodes(mappedDir.Children, mappedDir.Name, mappedDir.Parent != null);
                var matchedItem = !string.IsNullOrEmpty(selectedPath)
                    ? diskTreeRows.FirstOrDefault(i => !i.IsOverflowPlaceholder && i.Path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (matchedItem != null)
                {
                    LargeFilesGrid.SelectedItem = matchedItem;
                    selectedDiskNode = matchedItem.Node;
                    DiskMap.SelectNode(matchedItem.Node);
                    SunburstMap?.SelectNode(matchedItem.Node);
                }
                else
                {
                    selectedDiskNode = FindNodeByPath(full.Root, selectedPath ?? "") ?? mappedDir;
                }
            }
            finally { syncingSelection = false; }
        }

        UpdateDiskWaterline();
        DiskStatus.Text = $"已载入 {root.TrimEnd('\\')} 完整索引（{full.ScannedUtc.ToLocalTime():MM-dd HH:mm}）· 共 {full.Root.FileCount:N0} 个文件 · {Format.Bytes(full.Root.Bytes)}";
        if (!busy) Footer.Text = "就绪";
    }

    private async Task<bool> EnsureFullDiskResultAsync()
    {
        if (diskResult == null) return false;
        if (!diskResult.IsPreview) return true;

        var root = diskResult.Root.Path;
        var gen = driveSwitchGeneration;
        var hydration = driveHydrationGeneration == gen ? driveHydrationTask : null;
        if (hydration == null)
        {
            driveSwitchCts?.Cancel();
            driveSwitchCts?.Dispose();
            var cts = driveSwitchCts = new CancellationTokenSource();
            var token = cts.Token;
            gen = ++driveSwitchGeneration;
            StartBackgroundHydration(root, gen, token);
            hydration = driveHydrationTask;
        }

        var wasBusy = busy;
        if (!wasBusy) SetBusy(true, "正在完成完整索引加载…");
        try
        {
            var full = hydration != null ? await hydration : null;
            if (gen != driveSwitchGeneration || full == null) return false;
            ApplyHydratedDiskResult(root, full);
            return true;
        }
        finally
        {
            if (!wasBusy) SetBusy(false, "就绪");
        }
    }

    private void ClearDiskViewState(string breadcrumb)
    {
        diskResult = null;
        currentDirectory = null;
        currentDuplicateGroups = [];
        inspectionCancellation?.Cancel();
        selectedInspection = null;
        selectedDiskNode = null;
        selectedCanClean = false;
        selectedCanRecycle = false;
        selectedCanMigrate = false;
        diskTree.Reset();
        diskTreeRows.Clear();
        LargeFilesGrid.ItemsSource = null;
        currentSafeHighlights = null;
        DiskMap.SetNodes([]);
        SunburstMap?.SetNodes([], "等待扫描", false);
        DiskBreadcrumb.Text = breadcrumb;
        DiskFilterSummary.Text = "";
        SelectedDiskItem.Text = "请在左侧或列表选择文件/文件夹";
        ItemPurpose.Text = "点击任意扇区或列表项，查看它的用途与处理建议。";
        ItemVerdict.Text = "等待选择";
        UpdateSelectedVerdictBadge("info");
        ItemImpact.Text = "";
        LargeFileDetail.Text = "";
        CleanupStatus.Text = "";
        SelectedCleanupButton.Visibility = Visibility.Collapsed;
        SelectedUninstallButton.Visibility = Visibility.Collapsed;
        SelectedRecycleButton.IsEnabled = false;
        SelectedMigrateButton.IsEnabled = false;
        UpdateDiskWaterline();
    }

    private async void OnDiskScan(object sender, RoutedEventArgs e)
    {
        if (!busy) await ScanLocationAsync(selectedDriveRoot);
    }

    private async void OnFastDiskScan(object sender, RoutedEventArgs e)
    {
        if (busy && !refreshingDisk) return;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            if (refreshingDisk) { DiskStatus.Text = "当前已在管理员极速更新中，可等待完成或点停止。"; return; }
            await ScanLocationAsync(selectedDriveRoot);
            return;
        }
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add("--scan");
            start.ArgumentList.Add(selectedDriveRoot);
            if (Process.Start(start) != null) Close();
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        { DiskStatus.Text = "已取消管理员授权，可继续直接点击「扫描当前盘」。"; }
        catch (Exception error) { ShowError(error); }
    }

    private async Task<bool> RestoreLastScanAsync()
    {
        if (busy) return false;
        var isSmoke = Environment.GetCommandLineArgs().Contains("--smoke");
        if (!isSmoke)
        {
            var preview = await Task.Run(() => diskScanner.RestorePreview(apps));
            if (preview != null)
            {
                var gen = ++driveSwitchGeneration;
                diskResult = preview;
                HighlightSelectedDriveCard(preview.Root.Path);
                PresentDiskResult();
                driveSwitchCts?.Cancel();
                driveSwitchCts?.Dispose();
                var cts = driveSwitchCts = new CancellationTokenSource();
                DiskStatus.Text = $"已秒开上次概览（{preview.ScannedUtc.ToLocalTime():MM-dd HH:mm}），正在后台载入完整索引…";
                Footer.Text = "正在后台载入完整文件索引…";
                StartBackgroundHydration(preview.Root.Path, gen, cts.Token);
                return true;
            }
        }

        SetBusy(true, "正在读取上次扫描结果…");
        DiskStatus.Text = "正在读取上次扫描记录…";
        TreeScanResult? restored = null;
        try
        {
            restored = await Task.Run(() => diskScanner.Restore(apps, cancellation.Token));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { DiskStatus.Text = "上次结果读取失败，可重新扫描。"; OperationLog.TryWrite("scan-restore-error", error.Message); }
        finally { SetBusy(false, "就绪"); }
        if (restored == null) { DiskStatus.Text = "点上方任意磁盘卡片即可切换，再点「扫描当前盘」开始检查。"; return false; }
        diskResult = restored;
        HighlightSelectedDriveCard(restored.Root.Path);
        PresentDiskResult();
        if (Environment.GetCommandLineArgs().Contains("--smoke-refresh-cancel"))
        {
            DiskStatus.Text = $"已恢复 {restored.ScannedUtc.ToLocalTime():MM-dd HH:mm:ss} 的结果，正在后台更新…";
            await ScanLocationAsync(restored.Root.Path, true);
        }
        else
        {
            DiskStatus.Text = $"已载入上次结果（{restored.ScannedUtc.ToLocalTime():MM-dd HH:mm}），如需更新请点「扫描当前盘」。";
        }
        return true;
    }

    private void PresentDiskResult()
    {
        if (diskResult == null) return;
        currentFilter = DiskFilterKind.Folders;
        FilterFoldersButton.IsChecked = true;
        currentDuplicateGroups = [];
        BrowseDirectory(diskResult.Root);
        var stateLabel = diskResult.Canceled ? "已暂停（部分结果）" : "体检完成";
        DiskStatus.Text = $"{stateLabel} · 共 {diskResult.Root.FileCount:N0} 个文件 · 占用 {Format.Bytes(diskResult.Root.Bytes)} · 用时 {diskResult.Elapsed.TotalSeconds:F1} 秒";
        DiskStatus.ToolTip = $"检查时间 {diskResult.ScannedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · 扫描方式：{diskResult.Method}\n{diskResult.Note}";
        UpdateDiskWaterline();
    }

    private async void OnPickFolder(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择要检查的文件夹（任意磁盘均可）" };
        if (dialog.ShowDialog(this) == true) await ScanLocationAsync(dialog.FolderName);
    }

    private async Task ScanLocationAsync(string root, bool preserveResult = false)
    {
        if (busy) return;
        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        HighlightSelectedDriveCard(root);
        refreshingDisk = preserveResult;
        if (!preserveResult)
        {
            ClearDiskViewState(root);
            await Task.Run(ReleaseUnusedMemory);
            ItemPurpose.Text = "正在扫描该盘文件与大文件夹…";
            ItemVerdict.Text = "扫描中";
            SelectedDiskItem.Text = "正在读取文件大小，请稍候…";
        }
        SetBusy(true, $"正在扫描 {root}…");
        RefreshDrive(root);
        var progress = new Progress<ScanProgress>(p =>
        {
            DiskStatus.Text = $"{(preserveResult ? "后台更新中 · " : "")}已读取 {p.Files:N0} 个文件 · {Format.Bytes(p.Bytes)}";
            if (preserveResult && !token.IsCancellationRequested && Environment.GetCommandLineArgs().Contains("--smoke-refresh-cancel"))
            {
                if (!LargeFilesGrid.IsEnabled || !DiskMap.IsEnabled || !SunburstMap.IsEnabled || !FastDiskScanButton.IsEnabled)
                    throw new InvalidOperationException("后台刷新浏览入口不可用");
                if (diskResult?.Root.Children.FirstOrDefault(n => n.IsDirectory) is { } folder)
                    BrowseDirectory(folder);
                OnCancel(this, new RoutedEventArgs());
            }
        });
        try
        {
            var scanned = await Task.Run(() => diskScanner.Scan(root, token, progress, apps));
            diskResult = preserveResult && scanned.Canceled && diskResult != null
                ? diskResult with { Canceled = true, Note = "后台更新已停止，保留上次扫描结果。", Elapsed = scanned.Elapsed }
                : scanned;
            PresentDiskResult();
        }
        catch (Exception ex) { DiskStatus.Text = "扫描未完成"; ShowError(ex); }
        finally
        {
            refreshingDisk = false;
            ReleaseUnusedMemory();
            SetBusy(false, "检查完成");
            if (LargeFilesGrid.Items.Count > 0 && LargeFilesGrid.SelectedItem == null)
                LargeFilesGrid.SelectedIndex = 0;
        }
    }

    private void SyncChartsWithNodes(IEnumerable<ScanNode> nodes, string title, bool allowGoUp, IReadOnlySet<ScanNode>? safeHighlights = null)
    {
        currentSafeHighlights = safeHighlights;
        var nodeArray = nodes as ScanNode[] ?? nodes.ToArray();
        DiskMap.SetNodes(nodeArray, safeHighlights);
        SunburstMap?.SetNodes(nodeArray, title, allowGoUp, safeHighlights);
    }

    private void RebuildDiskTreeRows(ScanNode directory, string? preserveSelectionPath = null, ScanNode? preserveSelectionNode = null)
    {
        var isPreview = diskResult?.IsPreview == true;
        var built = diskTree.BuildVisibleRows(directory, isPreview, diskTreeSortField, diskTreeSortDesc);
        diskTreeRows.Clear();
        foreach (var row in built)
            diskTreeRows.Add(row);

        if (!ReferenceEquals(LargeFilesGrid.ItemsSource, diskTreeRows))
            LargeFilesGrid.ItemsSource = diskTreeRows;

        DiskListItem? restored = null;
        if (preserveSelectionNode != null)
            restored = diskTreeRows.FirstOrDefault(r => !r.IsOverflowPlaceholder && ReferenceEquals(r.Node, preserveSelectionNode));
        if (restored == null && !string.IsNullOrEmpty(preserveSelectionPath))
            restored = diskTreeRows.FirstOrDefault(r => !r.IsOverflowPlaceholder && r.Path.Equals(preserveSelectionPath, StringComparison.OrdinalIgnoreCase));

        if (restored != null)
            LargeFilesGrid.SelectedItem = restored;
    }

    private void BrowseDirectory(ScanNode directory)
    {
        currentDirectory = directory;
        diskTree.Reset();
        SyncChartsWithNodes(directory.Children, directory.Name, directory.Parent != null);
        ToggleMapButton.IsEnabled = true;
        if (ChartSunburstButton != null) ChartSunburstButton.IsEnabled = true;
        LargeFilesGrid.SelectedItem = null;
        RebuildDiskTreeRows(directory);
        DiskBreadcrumb.Text = directory.Path;
        DiskBreadcrumb.ToolTip = directory.Path;
        DiskFilterSummary.Text = $"共 {directory.Children.Count} 项";
        DiskFilterSummary.ToolTip = "点 ▸ 原地展开子项，双击文件夹进入下钻";
        DiskUpButton.IsEnabled = directory.Parent != null;

        var firstNode = directory.Children.Where(n => n.Bytes > 0).OrderByDescending(n => n.Bytes).FirstOrDefault();
        if (firstNode != null)
        {
            syncingSelection = true;
            try
            {
                DiskMap.SelectNode(firstNode);
                SunburstMap?.SelectNode(firstNode);
            }
            finally { syncingSelection = false; }
        }
        ShowAssessment(directory);
        UpdateDiskWaterline();
    }

    private async void OnTreeRowExpandClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((busy && !refreshingDisk) || diskFiltering || currentFilter != DiskFilterKind.Folders || currentDirectory == null) return;
        if (sender is not FrameworkElement { DataContext: DiskListItem item } || item.IsOverflowPlaceholder || !item.CanExpand) return;

        var targetNode = item.Node;
        var targetPath = targetNode.Path;
        var dirPath = currentDirectory.Path;

        if (targetNode.Children.Count == 0 && diskResult?.IsPreview == true)
        {
            if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
            currentDirectory = FindNodeByPath(diskResult.Root, dirPath) ?? diskResult.Root;
            targetNode = FindNodeByPath(diskResult.Root, targetPath) ?? targetNode;
        }

        var selectedPath = (LargeFilesGrid.SelectedItem as DiskListItem)?.Path;
        diskTree.ToggleExpand(targetNode.Path);
        syncingSelection = true;
        try
        {
            RebuildDiskTreeRows(currentDirectory, preserveSelectionPath: selectedPath ?? targetNode.Path);
        }
        finally { syncingSelection = false; }
    }

    private void OnLargeFilesGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (currentFilter != DiskFilterKind.Folders || currentDirectory == null || (busy && !refreshingDisk) || diskFiltering) return;
        if (LargeFilesGrid.SelectedItem is not DiskListItem item || item.IsOverflowPlaceholder) return;

        if (e.Key == Key.Right && item.CanExpand)
        {
            if (!item.IsExpanded)
            {
                diskTree.SetExpanded(item.Node.Path, true);
                syncingSelection = true;
                try { RebuildDiskTreeRows(currentDirectory, preserveSelectionNode: item.Node); }
                finally { syncingSelection = false; }
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Left)
        {
            if (item.CanExpand && item.IsExpanded)
            {
                diskTree.SetExpanded(item.Node.Path, false);
                syncingSelection = true;
                try { RebuildDiskTreeRows(currentDirectory, preserveSelectionNode: item.Node); }
                finally { syncingSelection = false; }
                e.Handled = true;
            }
            else if (item.Depth > 0 && item.Node.Parent != null)
            {
                var parentRow = diskTreeRows.FirstOrDefault(r => !r.IsOverflowPlaceholder && ReferenceEquals(r.Node, item.Node.Parent));
                if (parentRow != null)
                {
                    LargeFilesGrid.SelectedItem = parentRow;
                    LargeFilesGrid.ScrollIntoView(parentRow);
                    e.Handled = true;
                }
            }
        }
    }

    private void OnLargeFilesGridSorting(object sender, DataGridSortingEventArgs e)
    {
        if (currentFilter != DiskFilterKind.Folders || currentDirectory == null) return;
        e.Handled = true;

        var member = e.Column.SortMemberPath;
        var nextField = member switch
        {
            "DisplayTitle" => DiskTreeSortField.Name,
            "BadgeText" => DiskTreeSortField.Verdict,
            _ => DiskTreeSortField.Bytes
        };

        if (diskTreeSortField == nextField)
            diskTreeSortDesc = !diskTreeSortDesc;
        else
        {
            diskTreeSortField = nextField;
            diskTreeSortDesc = nextField == DiskTreeSortField.Bytes;
        }

        foreach (var col in LargeFilesGrid.Columns)
            col.SortDirection = null;
        e.Column.SortDirection = diskTreeSortDesc ? ListSortDirection.Descending : ListSortDirection.Ascending;

        var selectedPath = (LargeFilesGrid.SelectedItem as DiskListItem)?.Path;
        syncingSelection = true;
        try { RebuildDiskTreeRows(currentDirectory, preserveSelectionPath: selectedPath); }
        finally { syncingSelection = false; }
    }

    private void RefreshActiveDiskView()
    {
        if (diskResult == null) return;
        if (currentFilter == DiskFilterKind.Folders)
        {
            var target = currentDirectory ?? diskResult.Root;
            BrowseDirectory(target);
        }
        else if (currentFilter == DiskFilterKind.Duplicates)
        {
            var filteredGroups = currentDuplicateGroups
                .Select(g => g with { Files = g.Files.Where(f => File.Exists(f.Path)).ToArray() })
                .Where(g => g.Files.Count >= 2)
                .ToArray();
            currentDuplicateGroups = filteredGroups;
            var flat = DiskCategoryAnalyzer.FlattenDuplicates(filteredGroups);
            LargeFilesGrid.ItemsSource = flat;
            var redundant = flat.Where(i => !i.IsPrimaryDuplicate).Select(i => i.Node).ToHashSet();
            SyncChartsWithNodes(flat.Select(i => i.Node), "重复大文件", true, redundant);
            DiskFilterSummary.Text = filteredGroups.Length == 0
                ? "未发现重复大文件"
                : $"共 {filteredGroups.Length} 组 · 可省 {Format.Bytes(filteredGroups.Sum(g => g.ReclaimableBytes))}";
            UpdateDiskWaterline();
        }
        else
        {
            ApplyNonDuplicateFilter(currentFilter);
        }
    }

    private async void OnDiskOpen(object sender, MouseButtonEventArgs e)
    {
        if ((busy && !refreshingDisk) || diskFiltering) return;
        // 避免快速点击树形展开箭头按钮时误触发双击下钻
        if (e.OriginalSource is DependencyObject dep && FindVisualAncestor<Button>(dep) != null)
            return;

        if (LargeFilesGrid.SelectedItem is DiskListItem { IsOverflowPlaceholder: true, OverflowParent: { } overflowParent } && currentDirectory != null)
        {
            ExpandOverflowRow(overflowParent);
            return;
        }

        if (LargeFilesGrid.SelectedItem is DiskListItem { Node: { IsDirectory: true, LinkTarget: null } node })
        {
            var targetPath = node.Path;
            if (diskResult?.IsPreview == true)
            {
                if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
                node = FindNodeByPath(diskResult.Root, targetPath) ?? diskResult.Root;
            }
            if (currentFilter != DiskFilterKind.Folders)
            {
                currentFilter = DiskFilterKind.Folders;
                FilterFoldersButton.IsChecked = true;
            }
            BrowseDirectory(node);
        }
    }

    private void ExpandOverflowRow(ScanNode overflowParent)
    {
        if (currentDirectory == null) return;
        var prevCount = diskTreeRows.Count(r => !r.IsOverflowPlaceholder && ReferenceEquals(r.Node.Parent, overflowParent));
        diskTree.ExpandOverflow(overflowParent.Path);
        syncingSelection = true;
        try
        {
            RebuildDiskTreeRows(currentDirectory);
            var newlyVisible = diskTreeRows.Where(r => !r.IsOverflowPlaceholder && ReferenceEquals(r.Node.Parent, overflowParent)).Skip(prevCount).FirstOrDefault();
            if (newlyVisible != null)
            {
                LargeFilesGrid.SelectedItem = newlyVisible;
                LargeFilesGrid.ScrollIntoView(newlyVisible);
            }
        }
        finally { syncingSelection = false; }
    }

    private void OnDiskUp(object sender, RoutedEventArgs e)
    {
        if ((busy && !refreshingDisk) || diskFiltering || diskResult == null) return;
        if (currentFilter != DiskFilterKind.Folders)
        {
            currentFilter = DiskFilterKind.Folders;
            FilterFoldersButton.IsChecked = true;
            BrowseDirectory(currentDirectory ?? diskResult.Root);
            return;
        }
        if (currentDirectory?.Parent is { } parent) BrowseDirectory(parent);
    }

    private void OnCleanSubModeChanged(object sender, RoutedEventArgs e)
    {
        if (DiskExplorerPanel == null || QuickCleanPanel == null) return;
        var explorer = SubModeExplorerButton.IsChecked == true;
        DiskExplorerPanel.Visibility = explorer ? Visibility.Visible : Visibility.Collapsed;
        QuickCleanPanel.Visibility = explorer ? Visibility.Collapsed : Visibility.Visible;
        if (!explorer && cacheSummaries.Count == 0 && !busy && !Environment.GetCommandLineArgs().Contains("--smoke"))
            _ = ScanAsync();
    }

    private async void OnDiskFilterChanged(object sender, RoutedEventArgs e)
    {
        if (LargeFilesGrid == null || sender is not RadioButton { Tag: string tag } || !Enum.TryParse<DiskFilterKind>(tag, out var kind)) return;
        if (currentFilter == kind && kind != DiskFilterKind.Folders) return;
        currentFilter = kind;
        if (diskResult == null)
        {
            DiskBreadcrumb.Text = "请先点击「扫描当前盘」再按分类筛查";
            return;
        }

        if (kind == DiskFilterKind.Folders)
        {
            BrowseDirectory(currentDirectory ?? diskResult.Root);
            return;
        }

        if (diskResult.IsPreview && !await EnsureFullDiskResultAsync())
            return;

        if (kind == DiskFilterKind.Duplicates)
        {
            await RunDuplicateScanAsync();
            return;
        }

        await ApplyNonDuplicateFilterAsync(kind);
    }

    private void ApplyNonDuplicateFilter(DiskFilterKind kind)
    {
        if (diskResult == null) return;
        var items = DiskCategoryAnalyzer.Filter(diskResult.Root, kind, CancellationToken.None);
        LargeFilesGrid.SelectedItem = null;
        LargeFilesGrid.ItemsSource = items;
        var (label, shortTitle) = kind switch
        {
            DiskFilterKind.Videos => ("视频与录屏文件", "视频录屏"),
            DiskFilterKind.Installers => ("安装包与压缩包（≥20 MB）", "安装包"),
            DiskFilterKind.AiModels => ("AI 模型文件（≥50 MB）", "AI 模型"),
            DiskFilterKind.RecentLarge => ("近 30 天新增或修改的大文件（≥50 MB）", "近期大文件"),
            _ => ("筛选结果", "筛选结果")
        };
        SyncChartsWithNodes(items.Select(i => i.Node), shortTitle, true);
        DiskBreadcrumb.Text = $"{diskResult.Root.Path} · {label}";
        DiskFilterSummary.Text = $"找到 {items.Count} 项 · {Format.Bytes(items.Sum(i => i.Bytes))}";
        DiskUpButton.IsEnabled = true;
        if (items.Count > 0) LargeFilesGrid.SelectedIndex = 0;
        UpdateDiskWaterline();
    }

    private async Task ApplyNonDuplicateFilterAsync(DiskFilterKind kind)
    {
        if (busy || diskResult == null) return;
        diskFiltering = true;
        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        SetBusy(true, "正在按分类筛选大文件…");
        try
        {
            var root = diskResult.Root;
            var items = await Task.Run(() => DiskCategoryAnalyzer.Filter(root, kind, token), token);
            LargeFilesGrid.SelectedItem = null;
            LargeFilesGrid.ItemsSource = items;
            var (label, shortTitle) = kind switch
            {
                DiskFilterKind.Videos => ("视频与录屏文件", "视频录屏"),
                DiskFilterKind.Installers => ("安装包与压缩包（≥20 MB）", "安装包"),
                DiskFilterKind.AiModels => ("AI 模型文件（≥50 MB）", "AI 模型"),
                DiskFilterKind.RecentLarge => ("近 30 天新增或修改的大文件（≥50 MB）", "近期大文件"),
                _ => ("筛选结果", "筛选结果")
            };
            SyncChartsWithNodes(items.Select(i => i.Node), shortTitle, true);
            DiskBreadcrumb.Text = $"{root.Path} · {label}";
            DiskFilterSummary.Text = $"找到 {items.Count} 项 · {Format.Bytes(items.Sum(i => i.Bytes))}";
            DiskUpButton.IsEnabled = true;
            if (items.Count > 0) LargeFilesGrid.SelectedIndex = 0;
            UpdateDiskWaterline();
        }
        catch (OperationCanceledException) { DiskFilterSummary.Text = "筛选已取消"; }
        finally { diskFiltering = false; SetBusy(false, "筛选完成"); }
    }

    private async Task RunDuplicateScanAsync()
    {
        if (busy || diskResult == null) return;
        diskFiltering = true;
        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        SetBusy(true, "正在排查单盘 ≥50 MB 重复大文件…");
        var progress = new Progress<DuplicateProgress>(p =>
        {
            DiskStatus.Text = p.Stage;
            Footer.Text = p.TotalCandidateFiles > 0 ? $"{p.Stage} ({p.ProcessedFiles}/{p.TotalCandidateFiles})" : p.Stage;
        });
        try
        {
            var root = diskResult.Root;
            var groups = await Task.Run(() => DiskCategoryAnalyzer.FindDuplicates(root, token, progress), token);
            currentDuplicateGroups = groups;
            var items = DiskCategoryAnalyzer.FlattenDuplicates(groups);
            LargeFilesGrid.SelectedItem = null;
            LargeFilesGrid.ItemsSource = items;
            var redundant = items.Where(i => !i.IsPrimaryDuplicate).Select(i => i.Node).ToHashSet();
            SyncChartsWithNodes(items.Select(i => i.Node), "重复大文件", true, redundant);
            DiskBreadcrumb.Text = $"{root.Path} · 单盘重复大文件检测（≥50 MB，SHA-256 精确核验）";
            DiskFilterSummary.Text = groups.Count == 0
                ? "未发现重复大文件"
                : $"共 {groups.Count} 组 · 可腾出 {Format.Bytes(groups.Sum(g => g.ReclaimableBytes))}";
            DiskStatus.Text = groups.Count == 0
                ? "恭喜，当前盘未发现 50 MB 以上的完全相同重复文件。"
                : $"查出 {groups.Count} 组完全相同的重复大文件，保留「建议保留」那一份即可，其余副本可移入回收站。";
            DiskUpButton.IsEnabled = true;
            if (items.Count > 0) LargeFilesGrid.SelectedIndex = 0;
            UpdateDiskWaterline();
        }
        catch (OperationCanceledException) { DiskFilterSummary.Text = "重复检测已取消"; }
        catch (Exception ex) { ShowError(ex); }
        finally { diskFiltering = false; SetBusy(false, "重复大文件排查结束"); }
    }

    private async void OnDiskSearch(object sender, RoutedEventArgs e) => await SearchDiskAsync();
    private async void OnDiskSearchKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await SearchDiskAsync(); }

    private async Task SearchDiskAsync(bool filesOnly = false)
    {
        if (busy || diskFiltering || diskResult == null) return;
        var query = DiskSearch.Text.Trim();
        if (query.Length == 0 && !filesOnly)
        {
            currentFilter = DiskFilterKind.Folders;
            FilterFoldersButton.IsChecked = true;
            BrowseDirectory(currentDirectory ?? diskResult.Root);
            return;
        }
        if (diskResult.IsPreview && !await EnsureFullDiskResultAsync())
            return;
        diskFiltering = true;
        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        SetBusy(true, "正在搜索全部扫描结果…");
        try
        {
            var root = diskResult.Root;
            var hasSeparator = query.Contains('\\') || query.Contains('/');
            var matches = await Task.Run(() =>
            {
                var found = root.Descendants()
                    .Where(n =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (filesOnly && n.IsDirectory) return false;
                        if (filesOnly) return true;
                        if (!hasSeparator)
                            return n.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                   (n.Parent?.Path.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
                        return n.Path.Contains(query, StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderByDescending(n => n.Bytes)
                    .ToArray();
                return DiskCategoryAnalyzer.ToListItems(found, includeFolderPath: true);
            }, token);
            LargeFilesGrid.SelectedItem = null;
            LargeFilesGrid.ItemsSource = matches;
            var chartTitle = filesOnly ? "全部文件" : $"搜索“{query}”";
            SyncChartsWithNodes(matches.Select(m => m.Node), chartTitle, true);
            DiskBreadcrumb.Text = filesOnly ? $"全部 {matches.Count:N0} 个文件" : $"搜索“{query}”匹配到 {matches.Count:N0} 项";
            DiskFilterSummary.Text = $"合计 {Format.Bytes(matches.Sum(m => m.Bytes))}";
            DiskUpButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { DiskBreadcrumb.Text = "搜索已停止"; }
        finally { diskFiltering = false; SetBusy(false, "搜索结束"); }
    }

    private void OnSwitchSunburstView(object sender, RoutedEventArgs e) => SwitchMapMode(false);
    private void OnToggleMapView(object sender, RoutedEventArgs e) => SwitchMapMode(true);

    private void SwitchMapMode(bool enableMap)
    {
        mapMode = enableMap;
        DiskMap.Visibility = enableMap ? Visibility.Visible : Visibility.Collapsed;
        if (SunburstMap != null) SunburstMap.Visibility = enableMap ? Visibility.Collapsed : Visibility.Visible;
        LargeFilesGrid.Visibility = Visibility.Visible;
        UpdateMapToggleStyles();
    }

    private void UpdateMapToggleStyles()
    {
        if (ChartSunburstButton == null || ToggleMapButton == null) return;
        ApplySegmentButtonStyle(ChartSunburstButton, !mapMode);
        ApplySegmentButtonStyle(ToggleMapButton, mapMode);
    }

    private static void ApplySegmentButtonStyle(Button button, bool active)
    {
        if (active)
        {
            button.Background = ThemeManager.GetBrush("CardBgBrush");
            button.BorderBrush = ThemeManager.GetBrush("CardBorderBrush");
            button.BorderThickness = new Thickness(1);
            button.Foreground = ThemeManager.GetBrush("InkPrimaryBrush");
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            button.BorderThickness = new Thickness(1);
            button.Foreground = ThemeManager.GetBrush("InkSecondaryBrush");
            button.FontWeight = FontWeights.Normal;
        }
    }

    private void OnMapSmallItemsSelected()
    {
        if (currentDirectory != null)
            LargeFilesGrid.ScrollIntoView(LargeFilesGrid.Items.Count > 0 ? LargeFilesGrid.Items[^1] : null);
    }

    private void OnLargeFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (syncingSelection) return;
        if (LargeFilesGrid.SelectedItem is DiskListItem item)
        {
            if (item.IsOverflowPlaceholder && item.OverflowParent != null)
            {
                ExpandOverflowRow(item.OverflowParent);
                return;
            }

            syncingSelection = true;
            try
            {
                ShowAssessment(item.Node, item);
                DiskMap.SelectNode(item.Node);
                SunburstMap?.SelectNode(item.Node);
            }
            finally { syncingSelection = false; }
        }
    }

    private void OnMapNodeSelected(ScanNode node)
    {
        if ((busy && !refreshingDisk) || diskFiltering || syncingSelection) return;
        syncingSelection = true;
        try
        {
            if (currentFilter == DiskFilterKind.Folders && currentDirectory != null && !ReferenceEquals(node, currentDirectory))
            {
                // 若点击的是旭日图外环或矩阵图内部子块，自动展开右侧树表父路径并精确高亮定位
                var direct = diskTreeRows.FirstOrDefault(i => !i.IsOverflowPlaceholder && ReferenceEquals(i.Node, node));
                if (direct == null && IsDescendantOf(node, currentDirectory))
                {
                    diskTree.ExpandToNode(currentDirectory, node);
                    RebuildDiskTreeRows(currentDirectory, preserveSelectionNode: node);
                    direct = diskTreeRows.FirstOrDefault(i => !i.IsOverflowPlaceholder && ReferenceEquals(i.Node, node));
                }
                if (direct != null)
                {
                    LargeFilesGrid.SelectedItem = direct;
                    LargeFilesGrid.ScrollIntoView(direct);
                }
            }
            else if (LargeFilesGrid.ItemsSource is IEnumerable<DiskListItem> items)
            {
                var list = items as IList<DiskListItem> ?? items.ToList();
                var direct = list.FirstOrDefault(i => !i.IsOverflowPlaceholder && ReferenceEquals(i.Node, node));
                if (direct == null)
                {
                    var cursor = node.Parent;
                    while (cursor != null && direct == null)
                    {
                        direct = list.FirstOrDefault(i => !i.IsOverflowPlaceholder && ReferenceEquals(i.Node, cursor));
                        cursor = cursor.Parent;
                    }
                }
                if (direct != null)
                {
                    LargeFilesGrid.SelectedItem = direct;
                    LargeFilesGrid.ScrollIntoView(direct);
                }
            }
            DiskMap.SelectNode(node);
            SunburstMap?.SelectNode(node);
            ShowAssessment(node);
        }
        finally { syncingSelection = false; }
    }

    private static bool IsDescendantOf(ScanNode node, ScanNode ancestor)
    {
        var cursor = node.Parent;
        while (cursor != null)
        {
            if (ReferenceEquals(cursor, ancestor)) return true;
            cursor = cursor.Parent;
        }
        return false;
    }

    private async void OnMapNodeOpened(ScanNode node)
    {
        if ((!busy || refreshingDisk) && !diskFiltering && node.IsDirectory && node.LinkTarget == null)
        {
            var targetPath = node.Path;
            if (diskResult?.IsPreview == true)
            {
                if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
                node = FindNodeByPath(diskResult.Root, targetPath) ?? diskResult.Root;
            }
            BrowseDirectory(node);
        }
    }

    private void ShowAssessment(ScanNode node, DiskListItem? item = null)
    {
        selectedInspection = null;
        var share = diskResult?.Root.Bytes > 0 ? node.Bytes * 100d / diskResult.Root.Bytes : 0;
        SelectedDiskItem.Text = $"{node.Name}  ·  {node.SizeText}（占本盘 {share:F1}%）";
        SelectedDiskItem.ToolTip = node.Path;
        var info = node.Assessment;
        ItemPurpose.Text = info.Purpose;
        var verdictText = item?.BadgeText ?? node.Verdict;
        var badgeKind = item?.BadgeKind ?? (node.LinkTarget != null || node.Verdict == "可清理缓存" ? "safe" : node.Verdict.Contains("保留") ? "danger" : "warn");
        ItemVerdict.Text = verdictText;
        UpdateSelectedVerdictBadge(badgeKind);
        ItemImpact.Text = info.Impact;
        var alloc = node.AllocatedBytes is { } ab ? Format.Bytes(ab) : "未完整读取";
        LargeFileDetail.Text = $"{info.Action}\n\n{info.Evidence}\n\n完整路径：{node.Path}\n逻辑体积 {node.SizeText} · 实际占盘 {alloc}";
        if (node.SharedAllocation) LargeFileDetail.Text += "\n注：此文件与同盘其他路径共享磁盘数据（硬链接）。";
        if (node.LinkTarget != null) LargeFileDetail.Text += $"\n此项已无感搬家，实际数据存放在：{node.LinkTarget}。";
        UpdateSelectedActions(node);
        if (node.Skipped > 0) LargeFileDetail.Text += $"\n扫描时跳过 {node.Skipped} 个受系统限制的条目。";
        selectedInspectionTask = InspectSelectionAsync(node, LargeFileDetail.Text);
    }

    private void UpdateSelectedVerdictBadge(string badgeKind)
    {
        currentSelectedBadgeKind = badgeKind;
        if (SelectedVerdictBadge == null || ItemVerdict == null) return;
        var converter = new BadgeBrushConverter();
        SelectedVerdictBadge.Background = (Brush)converter.Convert(badgeKind, typeof(Brush), "verdict-bg", System.Globalization.CultureInfo.CurrentCulture);
        SelectedVerdictBadge.BorderBrush = (Brush)converter.Convert(badgeKind, typeof(Brush), "verdict-border", System.Globalization.CultureInfo.CurrentCulture);
        ItemVerdict.Foreground = (Brush)converter.Convert(badgeKind, typeof(Brush), "verdict-fg", System.Globalization.CultureInfo.CurrentCulture);
    }

    private async Task InspectSelectionAsync(ScanNode node, string originalDetail)
    {
        inspectionCancellation?.Cancel();
        inspectionCancellation?.Dispose();
        var source = inspectionCancellation = new CancellationTokenSource();
        var token = source.Token;
        LargeFileDetail.Text += "\n\n正在检查文件头与附近关联配置…";
        try
        {
            var inspection = await Task.Run(() => FileInspector.Inspect(node, token), token);
            if (token.IsCancellationRequested || !ReferenceEquals(selectedDiskNode, node)) return;
            selectedInspection = inspection;
            LargeFileDetail.Text = originalDetail + "\n\n深入检查依据\n" + inspection.Evidence +
                "\n\n仍需确认\n" + inspection.Uncertainty;
            if (inspection.Recommendation != null && node.Skipped == 0 && diskResult?.Canceled != true)
                ItemVerdict.Text = inspection.Recommendation;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(selectedDiskNode, node))
                LargeFileDetail.Text = originalDetail + "\n\n深入检查未完成，请确认文件仍可读取后重试。";
        }
    }

    private async void OnExplainWithAi(object sender, RoutedEventArgs e)
    {
        if (busy || selectedDiskNode == null) return;
        if (diskResult?.IsPreview == true)
        {
            var path = selectedDiskNode.Path;
            if (!await EnsureFullDiskResultAsync() || diskResult == null) return;
            selectedDiskNode = FindNodeByPath(diskResult.Root, path) ?? selectedDiskNode;
        }
        var node = selectedDiskNode;
        await selectedInspectionTask;
        if (!ReferenceEquals(node, selectedDiskNode) || selectedInspection == null || busy) return;
        var evidence = AiExplanationService.BuildEvidence(node, selectedInspection, diskResult?.Canceled == true);
        var dialog = new AiExplanationDialog(this, node.Path, evidence, aiConnection);
        dialog.ShowDialog();
        if (dialog.Explanation != null && ReferenceEquals(node, selectedDiskNode))
        {
            DetailExpander.IsExpanded = true;
            LargeFileDetail.Text += "\n\nAI 辅助意见（" + aiConnection.Model + "）\n" + dialog.Explanation;
        }
    }

    private void OnLocateFile(object sender, RoutedEventArgs e)
    {
        if (selectedDiskNode == null) return;
        var loc = DiskPathLocator.Resolve(selectedDiskNode.Path, selectedDiskNode.IsDirectory, selectedDiskNode.LinkTarget);
        TryLaunchExplorer(DiskPathLocator.BuildOpenFolderStartInfo(loc), loc.ActualFolderPath);
    }

    private void OnLargeFilesGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindVisualAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is DiskListItem item)
        {
            LargeFilesGrid.SelectedItem = item;
            row.IsSelected = true;
            contextMenuDiskNode = item.Node;
            suppressNextDiskContextMenu = false;
        }
        else
        {
            contextMenuDiskNode = null;
            suppressNextDiskContextMenu = true;
        }
    }

    private void OnLargeFilesGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        bool keyboard = e.CursorLeft < 0 && e.CursorTop < 0;
        if (!keyboard && suppressNextDiskContextMenu)
        {
            suppressNextDiskContextMenu = false;
            e.Handled = true;
            return;
        }
        suppressNextDiskContextMenu = false;
        var node = keyboard
            ? (LargeFilesGrid.SelectedItem as DiskListItem)?.Node
            : (contextMenuDiskNode ?? (LargeFilesGrid.SelectedItem as DiskListItem)?.Node);
        PrepareDiskContextMenu(node, e);
    }

    private void OnSunburstPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var node = SunburstMap.HitTestNode(e.GetPosition(SunburstMap));
        if (node != null)
        {
            SunburstMap.SelectNode(node);
            OnMapNodeSelected(node);
            contextMenuDiskNode = node;
            suppressNextDiskContextMenu = false;
        }
        else
        {
            contextMenuDiskNode = null;
            suppressNextDiskContextMenu = true;
        }
    }

    private void OnDiskMapPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var node = DiskMap.HitTestNode(e.GetPosition(DiskMap));
        if (node != null)
        {
            DiskMap.SelectNode(node);
            OnMapNodeSelected(node);
            contextMenuDiskNode = node;
            suppressNextDiskContextMenu = false;
        }
        else
        {
            contextMenuDiskNode = null;
            suppressNextDiskContextMenu = true;
        }
    }

    private void OnDiskMapContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        bool keyboard = e.CursorLeft < 0 && e.CursorTop < 0;
        if (!keyboard && suppressNextDiskContextMenu)
        {
            suppressNextDiskContextMenu = false;
            e.Handled = true;
            return;
        }
        suppressNextDiskContextMenu = false;
        var node = keyboard ? selectedDiskNode : (contextMenuDiskNode ?? selectedDiskNode);
        PrepareDiskContextMenu(node, e);
    }

    private void PrepareDiskContextMenu(ScanNode? node, ContextMenuEventArgs e)
    {
        if (node == null)
        {
            e.Handled = true;
            return;
        }

        var loc = DiskPathLocator.Resolve(node.Path, node.IsDirectory, node.LinkTarget);
        contextMenuLocation = loc;

        CtxDiskPathText.Text = loc.LinkTargetPath != null
            ? $"实际文件夹：{DiskPathLocator.FormatMenuPath(loc.ActualFolderPath)}（已搬家/联接）"
            : loc.IsDirectory
                ? $"实际文件夹：{DiskPathLocator.FormatMenuPath(loc.ActualFolderPath)}"
                : $"所在文件夹：{DiskPathLocator.FormatMenuPath(loc.ActualFolderPath)}";

        CtxDiskPathHeader.ToolTip = loc.LinkTargetPath != null
            ? $"原位置：{loc.OriginalPath}\n实际文件夹：{loc.ActualFolderPath}"
            : loc.IsDirectory
                ? $"实际文件夹：{loc.ActualFolderPath}"
                : $"完整文件路径：{loc.OriginalPath}\n所在文件夹：{loc.ActualFolderPath}";

        CtxDiskOpenFolder.Header = loc.IsDirectory ? "打开实际文件夹 ↗" : "打开所在文件夹并选中文件 ↗";
        CtxDiskOpenFolder.IsEnabled = loc.Exists;

        if (loc.LinkTargetPath != null)
        {
            CtxDiskLocateInParent.Header = "在上一级定位原联接位置 ↗";
            CtxDiskLocateInParent.Visibility = Visibility.Visible;
            CtxDiskLocateInParent.IsEnabled = Directory.Exists(loc.OriginalPath) || File.Exists(loc.OriginalPath);
        }
        else if (loc.IsDirectory && !loc.IsDriveRoot)
        {
            CtxDiskLocateInParent.Header = "在上一级文件夹中选中 ↗";
            CtxDiskLocateInParent.Visibility = Visibility.Visible;
            CtxDiskLocateInParent.IsEnabled = loc.Exists;
        }
        else
        {
            CtxDiskLocateInParent.Visibility = Visibility.Collapsed;
        }

        CtxDiskCopyPath.Header = loc.IsDirectory ? "复制实际文件夹路径" : "复制完整文件路径";
        CtxDiskCopyPath.IsEnabled = true;
    }

    private void OnContextOpenActualFolder(object sender, RoutedEventArgs e)
    {
        if (contextMenuLocation is not { } loc) return;
        TryLaunchExplorer(DiskPathLocator.BuildOpenFolderStartInfo(loc), loc.ActualFolderPath);
    }

    private void OnContextLocateInParent(object sender, RoutedEventArgs e)
    {
        if (contextMenuLocation is not { } loc) return;
        var target = loc.LinkTargetPath != null ? loc.OriginalPath : loc.ActualFolderPath;
        TryLaunchExplorer(DiskPathLocator.BuildSelectInParentStartInfo(target), target);
    }

    private void OnContextCopyActualPath(object sender, RoutedEventArgs e)
    {
        if (contextMenuLocation is not { } loc) return;
        var text = loc.IsDirectory ? loc.ActualFolderPath : (loc.SelectTargetPath ?? loc.OriginalPath);
        try
        {
            Clipboard.SetText(text);
            Footer.Text = $"已复制路径：{text}";
        }
        catch (Exception ex)
        {
            ActionDialog.Info(this, "复制失败", ex.Message);
        }
    }

    private void TryLaunchExplorer(ProcessStartInfo? startInfo, string missingTarget)
    {
        if (startInfo == null)
        {
            ActionDialog.Info(this, "位置不可用", $"所选位置已不存在或暂时无法访问：\n{missingTarget}");
            return;
        }

        try
        {
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            ActionDialog.Info(this, "无法打开文件夹", ex.Message);
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T target) return target;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }
}
