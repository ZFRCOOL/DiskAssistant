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

    private sealed class DriveCardItem(string root) : INotifyPropertyChanged
    {
        public string Root { get; } = root;
        public string TitleText { get; private set; } = root.TrimEnd('\\');
        public double UsedPercent { get; private set; }
        public string FreeShortText { get; private set; } = "读取中";
        public string SubText { get; private set; } = "准备就绪";
        public bool IsSelected { get; private set; }
        public Brush CardBackground { get; private set; } = Brushes.White;
        public Brush CardBorderBrush { get; private set; } = CreateBrush("#E3E9E3");
        public Thickness CardBorderThickness { get; private set; } = new(1);
        public Brush BarBrush { get; private set; } = CreateBrush("#2C886A");
        public Brush FreeTextBrush { get; private set; } = CreateBrush("#2C886A");

        public event PropertyChangedEventHandler? PropertyChanged;

        public void UpdateMetrics(string title, double usedPct, string freeText, string subText)
        {
            TitleText = title;
            UsedPercent = usedPct;
            FreeShortText = freeText;
            SubText = subText;
            var colorHex = usedPct >= 90 ? "#C24136" : usedPct >= 80 ? "#C77818" : "#2C886A";
            BarBrush = CreateBrush(colorHex);
            FreeTextBrush = CreateBrush(colorHex);
            NotifyAll();
        }

        public void SetSelected(bool selected)
        {
            IsSelected = selected;
            CardBackground = selected ? CreateBrush("#F1F8F4") : Brushes.White;
            CardBorderBrush = selected ? CreateBrush("#25816B") : CreateBrush("#E3E9E3");
            CardBorderThickness = selected ? new Thickness(1.5) : new Thickness(1);
            NotifyAll();
        }

        private void NotifyAll()
        {
            PropertyChanged?.Invoke(this, new(nameof(TitleText)));
            PropertyChanged?.Invoke(this, new(nameof(UsedPercent)));
            PropertyChanged?.Invoke(this, new(nameof(FreeShortText)));
            PropertyChanged?.Invoke(this, new(nameof(SubText)));
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            PropertyChanged?.Invoke(this, new(nameof(CardBackground)));
            PropertyChanged?.Invoke(this, new(nameof(CardBorderBrush)));
            PropertyChanged?.Invoke(this, new(nameof(CardBorderThickness)));
            PropertyChanged?.Invoke(this, new(nameof(BarBrush)));
            PropertyChanged?.Invoke(this, new(nameof(FreeTextBrush)));
        }

        private static Brush CreateBrush(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
            b.Freeze();
            return b;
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
        foreach (var card in driveCards) _ = UpdateDriveCardAsync(card);
    }

    private void HighlightSelectedDriveCard(string root)
    {
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(root)) ?? root;
        selectedDriveRoot = driveRoot;
        foreach (var card in driveCards)
            card.SetSelected(card.Root.Equals(driveRoot, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task UpdateDriveCardAsync(DriveCardItem card)
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var (title, pct, freeText, sub) = await Task.Run(() =>
        {
            try
            {
                var drive = new DriveInfo(card.Root);
                if (!drive.IsReady) return (card.Root.TrimEnd('\\'), 0d, "未就绪", "磁盘未就绪");
                var total = drive.TotalSize;
                var free = drive.AvailableFreeSpace;
                var usedPct = total > 0 ? 100d * (total - free) / total : 0;
                var shortLetter = card.Root.TrimEnd('\\');
                var role = card.Root.Equals(sysRoot, StringComparison.OrdinalIgnoreCase)
                    ? $"{shortLetter} 系统盘"
                    : string.IsNullOrWhiteSpace(drive.VolumeLabel) || drive.VolumeLabel == "新加卷"
                        ? $"{shortLetter} 盘"
                        : $"{shortLetter} {drive.VolumeLabel}";
                return (role, usedPct, $"{usedPct:F0}%", $"剩 {Format.Bytes(free)}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (card.Root.TrimEnd('\\'), 0d, "不可读", "暂不可访问");
            }
        });
        card.UpdateMetrics(title, pct, freeText, sub);
    }

    private async void OnDriveCardClick(object sender, RoutedEventArgs e)
    {
        if (busy || sender is not Button { Tag: string root }) return;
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
        ClearDiskViewState($"正在切换至 {root.TrimEnd('\\')}…");
        await Task.Run(ReleaseUnusedMemory);
        SetBusy(true, $"正在载入 {root.TrimEnd('\\')} 缓存结果…");
        TreeScanResult? cached = null;
        try
        {
            cached = await Task.Run(() => diskScanner.TryLoadCached(root, apps, CancellationToken.None));
        }
        catch (Exception ex) { OperationLog.TryWrite("drive-cache-load-error", ex.Message); }
        finally { SetBusy(false, "就绪"); }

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
        LargeFilesGrid.ItemsSource = null;
        DiskMap.SetNodes([]);
        DiskBreadcrumb.Text = breadcrumb;
        DiskFilterSummary.Text = "";
        SelectedDiskItem.Text = "请在左侧选择文件或文件夹";
        ItemPurpose.Text = "点击任意大文件或文件夹，即可查看它的用途和能不能删。";
        ItemVerdict.Text = "等待选择";
        UpdateSelectedVerdictBadge("info");
        ItemImpact.Text = "";
        LargeFileDetail.Text = "";
        CleanupStatus.Text = "";
        SelectedCleanupButton.Visibility = Visibility.Collapsed;
        SelectedUninstallButton.Visibility = Visibility.Collapsed;
        SelectedRecycleButton.IsEnabled = false;
        SelectedMigrateButton.IsEnabled = false;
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
                if (!LargeFilesGrid.IsEnabled || !DiskMap.IsEnabled || !FastDiskScanButton.IsEnabled)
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

    private void BrowseDirectory(ScanNode directory)
    {
        currentDirectory = directory;
        var sortedChildren = directory.Children.OrderByDescending(n => n.Bytes).ToArray();
        DiskMap.SetNodes(directory.Children);
        ToggleMapButton.IsEnabled = true;
        LargeFilesGrid.SelectedItem = null;
        LargeFilesGrid.ItemsSource = DiskCategoryAnalyzer.ToListItems(sortedChildren);
        DiskBreadcrumb.Text = directory.Path;
        DiskBreadcrumb.ToolTip = directory.Path;
        DiskFilterSummary.Text = $"共 {sortedChildren.Length} 项 · 双击文件夹可进入";
        DiskUpButton.IsEnabled = directory.Parent != null;
        ShowAssessment(directory);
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
            // Keep surviving duplicate groups >= 2 files
            var filteredGroups = currentDuplicateGroups
                .Select(g => g with { Files = g.Files.Where(f => File.Exists(f.Path)).ToArray() })
                .Where(g => g.Files.Count >= 2)
                .ToArray();
            currentDuplicateGroups = filteredGroups;
            var flat = DiskCategoryAnalyzer.FlattenDuplicates(filteredGroups);
            LargeFilesGrid.ItemsSource = flat;
            DiskFilterSummary.Text = filteredGroups.Length == 0
                ? "未发现重复大文件"
                : $"共 {filteredGroups.Length} 组重复文件 · 可省 {Format.Bytes(filteredGroups.Sum(g => g.ReclaimableBytes))}";
        }
        else
        {
            ApplyNonDuplicateFilter(currentFilter);
        }
    }

    private void OnDiskOpen(object sender, MouseButtonEventArgs e)
    {
        if ((busy && !refreshingDisk) || diskFiltering) return;
        if (LargeFilesGrid.SelectedItem is DiskListItem { Node: { IsDirectory: true, LinkTarget: null } node })
        {
            if (currentFilter != DiskFilterKind.Folders)
            {
                currentFilter = DiskFilterKind.Folders;
                FilterFoldersButton.IsChecked = true;
            }
            BrowseDirectory(node);
        }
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
            ToggleMapButton.IsEnabled = true;
            BrowseDirectory(currentDirectory ?? diskResult.Root);
            return;
        }

        if (mapMode) SwitchMapMode(false);
        ToggleMapButton.IsEnabled = false;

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
        var label = kind switch
        {
            DiskFilterKind.Videos => "视频与录屏文件",
            DiskFilterKind.Installers => "安装包与压缩包（≥20 MB）",
            DiskFilterKind.AiModels => "AI 模型文件（≥50 MB）",
            DiskFilterKind.RecentLarge => "近 30 天新增或修改的大文件（≥50 MB）",
            _ => "筛选结果"
        };
        DiskBreadcrumb.Text = $"{diskResult.Root.Path} · {label}";
        DiskFilterSummary.Text = $"找到 {items.Count} 项 · 合计 {Format.Bytes(items.Sum(i => i.Bytes))}";
        DiskUpButton.IsEnabled = true;
        if (items.Count > 0) LargeFilesGrid.SelectedIndex = 0;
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
            var label = kind switch
            {
                DiskFilterKind.Videos => "视频与录屏文件",
                DiskFilterKind.Installers => "安装包与压缩包（≥20 MB）",
                DiskFilterKind.AiModels => "AI 模型文件（≥50 MB）",
                DiskFilterKind.RecentLarge => "近 30 天新增或修改的大文件（≥50 MB）",
                _ => "筛选结果"
            };
            DiskBreadcrumb.Text = $"{root.Path} · {label}";
            DiskFilterSummary.Text = $"找到 {items.Count} 项 · 合计 {Format.Bytes(items.Sum(i => i.Bytes))}";
            DiskUpButton.IsEnabled = true;
            if (items.Count > 0) LargeFilesGrid.SelectedIndex = 0;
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
            DiskBreadcrumb.Text = $"{root.Path} · 单盘重复大文件检测（≥50 MB，SHA-256 精确核验）";
            DiskFilterSummary.Text = groups.Count == 0
                ? "未发现重复大文件"
                : $"共 {groups.Count} 组 · 可腾出 {Format.Bytes(groups.Sum(g => g.ReclaimableBytes))}";
            DiskStatus.Text = groups.Count == 0
                ? "恭喜，当前盘未发现 50 MB 以上的完全相同重复文件。"
                : $"查出 {groups.Count} 组完全相同的重复大文件，保留「建议保留」那一份即可，其余副本可移入回收站。";
            DiskUpButton.IsEnabled = true;
            if (items.Count > 0) LargeFilesGrid.SelectedIndex = 0;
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
            if (mapMode) SwitchMapMode(false);
            ToggleMapButton.IsEnabled = false;
            LargeFilesGrid.SelectedItem = null;
            LargeFilesGrid.ItemsSource = matches;
            DiskBreadcrumb.Text = filesOnly ? $"全部 {matches.Count:N0} 个文件" : $"搜索“{query}”匹配到 {matches.Count:N0} 项";
            DiskFilterSummary.Text = $"合计 {Format.Bytes(matches.Sum(m => m.Bytes))}";
            DiskUpButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { DiskBreadcrumb.Text = "搜索已停止"; }
        finally { diskFiltering = false; SetBusy(false, "搜索结束"); }
    }

    private void OnToggleMapView(object sender, RoutedEventArgs e) => SwitchMapMode(!mapMode);

    private void SwitchMapMode(bool enableMap)
    {
        mapMode = enableMap;
        DiskMap.Visibility = enableMap ? Visibility.Visible : Visibility.Collapsed;
        LargeFilesGrid.Visibility = enableMap ? Visibility.Collapsed : Visibility.Visible;
        ToggleMapButton.Content = enableMap ? "列表视图" : "矩形图";
    }

    private void OnLargeFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LargeFilesGrid.SelectedItem is DiskListItem item)
        {
            ShowAssessment(item.Node, item);
            DiskMap.SelectNode(item.Node);
        }
    }

    private void OnMapNodeSelected(ScanNode node)
    {
        if ((busy && !refreshingDisk) || diskFiltering) return;
        if (LargeFilesGrid.ItemsSource is IEnumerable<DiskListItem> items)
            LargeFilesGrid.SelectedItem = items.FirstOrDefault(i => ReferenceEquals(i.Node, node));
        ShowAssessment(node);
    }

    private void OnMapNodeOpened(ScanNode node)
    {
        if ((!busy || refreshingDisk) && !diskFiltering && node.IsDirectory && node.LinkTarget == null)
            BrowseDirectory(node);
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
        if (SelectedVerdictBadge == null || ItemVerdict == null) return;
        var converter = new BadgeBrushConverter();
        SelectedVerdictBadge.Background = (Brush)converter.Convert(badgeKind, typeof(Brush), "bg", System.Globalization.CultureInfo.CurrentCulture);
        ItemVerdict.Foreground = (Brush)converter.Convert(badgeKind, typeof(Brush), "fg", System.Globalization.CultureInfo.CurrentCulture);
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
