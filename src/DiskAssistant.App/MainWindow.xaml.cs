using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class MainWindow : Window
{
    private readonly CacheService cache = new();
    private IReadOnlyList<CacheCandidate> candidates = [];
    private IReadOnlyList<CacheSummary> cacheSummaries = [];
    private IReadOnlyList<InstalledApp> apps = [];
    private CancellationTokenSource cancellation = new();
    private bool busy;
    private bool syncingThemeToggle;

    public MainWindow()
    {
        InitializeComponent();
        var assembly = Assembly.GetExecutingAssembly();
        var rawVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3)
            ?? "1.0.0";
        var cleanVersion = rawVersion.Split('+')[0];
        AppVersionText.Text = $"v{cleanVersion}";

        DiskMap.ContextMenu = DiskNodeContextMenu;
        DiskMap.NodeSelected += OnMapNodeSelected;
        DiskMap.NodeOpened += OnMapNodeOpened;
        DiskMap.SmallItemsSelected += OnMapSmallItemsSelected;

        SunburstMap.ContextMenu = DiskNodeContextMenu;
        SunburstMap.NodeSelected += OnMapNodeSelected;
        SunburstMap.NodeOpened += OnMapNodeOpened;
        SunburstMap.CenterUpClicked += () => OnDiskUp(this, new RoutedEventArgs());
        SunburstMap.SmallItemsSelected += OnMapSmallItemsSelected;

        SyncThemeToggleState();
        ThemeManager.ThemeChanged += OnAppThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnAppThemeChanged;

        var available = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, available.Width);
        MinHeight = Math.Min(MinHeight, available.Height);
        Width = Math.Min(Width, available.Width);
        Height = Math.Min(Height, available.Height);
    }

    private void SyncThemeToggleState()
    {
        syncingThemeToggle = true;
        try
        {
            if (ThemeDarkButton != null) ThemeDarkButton.IsChecked = ThemeManager.IsDark;
            if (ThemeLightButton != null) ThemeLightButton.IsChecked = !ThemeManager.IsDark;
        }
        finally
        {
            syncingThemeToggle = false;
        }
    }

    private void OnThemeSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (syncingThemeToggle || !IsLoaded) return;
        var wantDark = ThemeDarkButton?.IsChecked == true;
        ThemeManager.ApplyTheme(wantDark ? ThemeManager.DarkThemeName : ThemeManager.LightThemeName, persist: true);
    }

    private void OnAppThemeChanged(bool _)
    {
        SyncThemeToggleState();
        foreach (var card in driveCards)
            card.RefreshThemeBrushes();
        if (LargeFilesGrid?.ItemsSource is IEnumerable<DiskListItem> rows)
        {
            foreach (var row in rows)
                row.NotifyThemeChanged();
        }
        UpdateSelectedVerdictBadge(currentSelectedBadgeKind);
        UpdateMapToggleStyles();
        UpdateGuardDriveFlowHeader();
        UpdateDiskWaterline();
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MainWorkspaceGrid == null) return;
        var compact = ActualWidth < 1060 || ActualHeight < 700;
        MainWorkspaceGrid.Margin = compact ? new Thickness(12, 0, 12, 8) : new Thickness(20, 0, 20, 12);
        if (DiskHeroCard != null)
            DiskHeroCard.Padding = compact ? new Thickness(11, 9, 11, 9) : new Thickness(14, 11, 14, 11);
        if (DiskDetailCard != null)
            DiskDetailCard.Padding = compact ? new Thickness(11, 9, 11, 9) : new Thickness(14, 12, 14, 12);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Environment.GetCommandLineArgs().Contains("--smoke-min")) { Width = MinWidth; Height = MinHeight; }
        SyncThemeToggleState();
        UpdateMapToggleStyles();
        InitializeDrives();
        var arguments = Environment.GetCommandLineArgs();
        var tabArg = Array.IndexOf(arguments, "--tab");
        MainTabs.SelectedIndex = (tabArg >= 0 && tabArg + 1 < arguments.Length && arguments[tabArg + 1].Equals("uninstall", StringComparison.OrdinalIgnoreCase))
            ? 2
            : 0;
        HeroLabel.Text = "可安全清理缓存";
        Total.Text = "点击开始检查";
        Total.FontSize = 34;
        UpdateCleanRingGauge(0, false, "待检");
        await RefreshAppsAsync();
        RefreshPendingResidues();
        InitializeGuardPage();
        UpdateElevateButtonVisibility();
        var startupScan = Array.IndexOf(arguments, "--scan");
        if (!arguments.Contains("--smoke"))
        {
            if (startupScan >= 0 && startupScan + 1 < arguments.Length) await ScanLocationAsync(arguments[startupScan + 1]);
            else await RestoreLastScanAsync();
        }
        var scanArgument = Array.IndexOf(arguments, "--smoke-scan");
        if (arguments.Contains("--smoke") && scanArgument >= 0 && scanArgument + 1 < arguments.Length)
            await ScanLocationAsync(arguments[scanArgument + 1]);
        if (arguments.Contains("--smoke-restore") && !await RestoreLastScanAsync())
            throw new InvalidOperationException("启动索引恢复检查失败");
        if (arguments.Contains("--smoke-refresh-cancel") && diskResult?.Canceled != true)
            throw new InvalidOperationException("后台刷新停止检查失败");

        var smoke = Array.IndexOf(arguments, "--smoke");
        if (smoke >= 0 && smoke + 1 < arguments.Length)
        {
            var output = Path.GetFullPath(arguments[smoke + 1]);
            Directory.CreateDirectory(output);
            if (arguments.Contains("--smoke-cleanup"))
            {
                var fixture = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, ".test-data", "ui-cleanup-fixture"));
                if (diskResult == null || !diskResult.Root.Path.TrimEnd('\\').Equals(fixture.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("清理测试限定在受控夹具目录");
                var target = diskResult.Root.Children.Single(n => n.Name == "test-cleanup.gguf");
                ShowAssessment(target);
                var fixturePlan = await Task.Run(() => selectedCleanup.Prepare(target, CancellationToken.None));
                var accept = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                accept.Tick += (_, _) =>
                {
                    foreach (var dialog in Application.Current.Windows.OfType<ActionDialog>().ToArray())
                        if (dialog.FindName("ConfirmAction") is Button button) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                accept.Start();
                try { await CleanSelectedAsync(); } finally { accept.Stop(); }
                if (fixturePlan.Files > 0 && File.Exists(target.Path) || File.ReadAllText(Path.Combine(fixture, "personal.txt")) != "preserve personal data")
                    throw new InvalidOperationException("实际清理结果检查失败");
                if (fixturePlan.Files == 0 && !File.Exists(target.Path))
                    throw new InvalidOperationException("占用保护失败");
                File.WriteAllText(Path.Combine(output, "cleanup-result.txt"), fixturePlan.Files > 0 ? "UI actual model deletion and rescan passed; personal data preserved." : "UI blocked cleanup while model-related processes running; target and personal data preserved. Deletion scenario skipped.");
            }

            // Capture all 4 tabs (Light theme)
            for (var index = 0; index < MainTabs.Items.Count; index++)
            {
                MainTabs.SelectedIndex = index;
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                UpdateLayout();
                SavePreview((FrameworkElement)Content, Path.Combine(output, $"screen-{index}.png"));
            }

            // Capture quick-clean view on Tab 0
            MainTabs.SelectedIndex = 0;
            SubModeCleanButton.IsChecked = true;
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            SavePreview((FrameworkElement)Content, Path.Combine(output, "screen-0-clean.png"));
            SubModeExplorerButton.IsChecked = true;
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // Capture Dark theme preview on Tab 0 (never writes user settings.json in --smoke)
            ThemeDarkButton.IsChecked = true;
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            SavePreview((FrameworkElement)Content, Path.Combine(output, "screen-0-dark.png"));
            ThemeLightButton.IsChecked = true;
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();

            if (diskResult != null)
            {
                var root = diskResult.Root;
                if (DiskMap.RepresentedBytes != root.Bytes) throw new InvalidOperationException("矩形图统计检查失败");
                if (SunburstMap.RepresentedBytes != root.Bytes) throw new InvalidOperationException("旭日图统计检查失败");
                if (SunburstMap.Visibility != Visibility.Visible) throw new InvalidOperationException("旭日图默认显示检查失败");
                SwitchMapMode(true);
                if (DiskMap.Visibility != Visibility.Visible || LargeFilesGrid.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("矩形图显示检查失败");
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                UpdateLayout();
                SavePreview((FrameworkElement)Content, Path.Combine(output, "screen-0-treemap.png"));
                SwitchMapMode(false);
                if (SunburstMap.Visibility != Visibility.Visible || LargeFilesGrid.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("旭日图与列表同屏检查失败");

                // 校验树形原地展开并输出展开态截图
                var beforeExpandCount = LargeFilesGrid.Items.Count;
                var firstExpandable = diskTreeRows.FirstOrDefault(r => r.CanExpand && !r.IsOverflowPlaceholder);
                if (firstExpandable != null)
                {
                    diskTree.SetExpanded(firstExpandable.Node.Path, true);
                    RebuildDiskTreeRows(root, preserveSelectionNode: firstExpandable.Node);
                    if (LargeFilesGrid.Items.Count <= beforeExpandCount)
                        throw new InvalidOperationException("文件夹树原地展开检查失败");
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    UpdateLayout();
                    SavePreview((FrameworkElement)Content, Path.Combine(output, "screen-0-tree-expanded.png"));
                    diskTree.Reset();
                    RebuildDiskTreeRows(root);
                }

                await SearchDiskAsync(true);
                if (LargeFilesGrid.Items.Count != root.FileCount) throw new InvalidOperationException("全部文件视图检查失败");
                if (!ToggleMapButton.IsEnabled) throw new InvalidOperationException("扁平筛选态图表切换检查失败");
                SwitchMapMode(true);
                if (DiskMap.Visibility != Visibility.Visible) throw new InvalidOperationException("扁平筛选态矩形图显示检查失败");
                SwitchMapMode(false);
                BrowseDirectory(root);

                var folder = root.Children.FirstOrDefault(n => n.IsDirectory);
                if (folder != null)
                {
                    OnMapNodeSelected(folder);
                    if ((LargeFilesGrid.SelectedItem as DiskListItem)?.Node != folder) throw new InvalidOperationException("图形列表联动检查失败");
                    OnMapNodeOpened(folder);
                    if (currentDirectory != folder) throw new InvalidOperationException("图形进入文件夹检查失败");
                    OnDiskUp(this, new RoutedEventArgs());
                    LargeFilesGrid.SelectedItem = LargeFilesGrid.Items.Cast<DiskListItem>().First(i => i.Node == folder);
                    OnDiskOpen(this, new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left));
                    if (currentDirectory != folder) throw new InvalidOperationException("目录下钻检查失败");
                    OnDiskUp(this, new RoutedEventArgs());
                    if (currentDirectory != root) throw new InvalidOperationException("返回上级检查失败");
                }

                // Exercise quick category filter tabs
                FilterVideosButton.IsChecked = true;
                while (busy || diskFiltering)
                    await Task.Delay(30);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                FilterFoldersButton.IsChecked = true;
                while (busy || diskFiltering)
                    await Task.Delay(30);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

                var target = root.Descendants().FirstOrDefault(n => !n.IsDirectory);
                if (target != null)
                {
                    DiskSearch.Text = target.Path;
                    await SearchDiskAsync();
                    if (!LargeFilesGrid.Items.Cast<DiskListItem>().Any(i => i.Node == target)) throw new InvalidOperationException("全量文件搜索检查失败");
                    LargeFilesGrid.SelectedItem = LargeFilesGrid.Items.Cast<DiskListItem>().First(i => i.Node == target);
                    if (ItemImpact.Text != target.Assessment.Impact || ItemPurpose.Text != target.Purpose) throw new InvalidOperationException("用途和删除影响展示检查失败");
                    await selectedInspectionTask;
                    if (!LargeFileDetail.Text.Contains("深入检查依据") || !LargeFileDetail.Text.Contains("仍需确认"))
                        throw new InvalidOperationException("深入检查结果展示失败");
                    if (arguments.Contains("--smoke-ai")) VerifyAiDialog(target, output);
                    MainTabs.SelectedIndex = 0;
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    SavePreview((FrameworkElement)Content, Path.Combine(output, "analysis-detail.png"));
                    DiskSearch.Text = "";
                    await SearchDiskAsync();
                }
            }

            // Verify Tab 2 (软件卸载) & Tab 3 (还原与工具)
            Nav3.IsChecked = true;
            if (MainTabs.SelectedIndex != 3) throw new InvalidOperationException("还原与工具导航检查失败");
            Nav2.IsChecked = true;
            if (MainTabs.SelectedIndex != 2) throw new InvalidOperationException("软件卸载导航检查失败");
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            SavePreview((FrameworkElement)Content, Path.Combine(output, "screen-2-uninstall.png"));

            var count = AppsGrid.Items.Count;
            Search.Text = "DiskAssistant-impossible-search-fixture";
            if (AppsGrid.Items.Count != 0) throw new InvalidOperationException("搜索过滤检查失败");
            Search.Text = "";
            if (AppsGrid.Items.Count != count) throw new InvalidOperationException("搜索恢复检查失败");
            if (count > 0)
            {
                AppsGrid.SelectedIndex = 0;
                if (!UninstallButton.IsEnabled || !ForceUninstallButton.IsEnabled) throw new InvalidOperationException("软件选择检查失败");
            }

            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var dialog = Application.Current.Windows.OfType<ActionDialog>().Single();
                SavePreview((FrameworkElement)dialog.Content, Path.Combine(output, "confirmation.png"));
                dialog.Close();
            };
            timer.Start();
            if (ActionDialog.Confirm(this, "清理推荐项", "此界面用于确认本次清理范围。\n\n浏览器缓存会在下次访问时重新下载。密码、登录信息和历史记录会保留。", "开始清理"))
                throw new InvalidOperationException("确认弹窗取消检查失败");

            MaximizeWindowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (WindowState != WindowState.Maximized) throw new InvalidOperationException("最大化按钮检查失败");
            MaximizeWindowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (WindowState != WindowState.Normal) throw new InvalidOperationException("还原按钮检查失败");
            MinimizeWindowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (WindowState != WindowState.Minimized) throw new InvalidOperationException("最小化按钮检查失败");
            SystemCommands.RestoreWindow(this);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            File.WriteAllText(Path.Combine(output, "smoke.txt"), $"Window loaded. Cache groups={candidates.Count}. Installed apps={apps.Count}. Tabs={MainTabs.Items.Count}. DiskFiles={diskResult?.Root.FileCount}. DiskBytes={diskResult?.Root.Bytes}. Navigation/search/selection/dialog-cancel/window-controls/disk-browsing/sunburst/theme passed. Size={ActualWidth}x{ActualHeight}.");
            CloseWindowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }

    private static void SavePreview(FrameworkElement content, string path)
    {
        content.UpdateLayout();
        var width = Math.Max(1, (int)content.ActualWidth);
        var height = Math.Max(1, (int)content.ActualHeight);
        var image = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var visual = new System.Windows.Media.DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, width, height);
            drawing.DrawRectangle(ThemeManager.GetBrush("WindowBgBrush"), null, bounds);
            drawing.DrawRectangle(new System.Windows.Media.VisualBrush(content), null, bounds);
        }
        image.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private void UpdateCleanRingGauge(double progress, bool isScanning, string centerText)
    {
        if (CleanRingGauge == null) return;
        CleanRingGauge.Progress = progress;
        CleanRingGauge.IsScanning = isScanning;
        CleanRingGauge.CenterText = centerText;
    }

    private void SetBusy(bool value, string message)
    {
        busy = value;
        ScanButton.IsEnabled = !value;
        DiskScanButton.IsEnabled = !value;
        FastDiskScanButton.IsEnabled = !value || refreshingDisk;
        PickFolderButton.IsEnabled = !value;
        LargeFilesGrid.IsEnabled = !value || refreshingDisk;
        DiskMap.IsEnabled = !value || refreshingDisk;
        if (SunburstMap != null) SunburstMap.IsEnabled = !value || refreshingDisk;
        if (FilterFoldersButton != null)
        {
            FilterFoldersButton.IsEnabled = !value;
            FilterVideosButton.IsEnabled = !value;
            FilterInstallersButton.IsEnabled = !value;
            FilterModelsButton.IsEnabled = !value;
            FilterRecentButton.IsEnabled = !value;
            FilterDuplicatesButton.IsEnabled = !value;
            ToggleMapButton.IsEnabled = !value;
            if (ChartSunburstButton != null) ChartSunburstButton.IsEnabled = !value;
        }
        SelectedCleanupButton.IsEnabled = !value && selectedCanClean;
        SelectedRecycleButton.IsEnabled = !value && selectedCanRecycle;
        SelectedMigrateButton.IsEnabled = !value && selectedCanMigrate;
        SelectedUninstallButton.IsEnabled = !value;
        CleanButton.IsEnabled = !value && cacheSummaries.Any(s => s.IsSelected && s.Bytes > 0);
        var selectedRow = AppsGrid?.SelectedItem as AppRowItem;
        var hasAppSelected = selectedRow != null;
        var hasPendingSelected = selectedRow?.PendingRecord != null;
        UninstallButton.IsEnabled = !value && hasAppSelected && !hasPendingSelected;
        if (ScanResidueButton != null) ScanResidueButton.IsEnabled = !value && hasAppSelected && !hasPendingSelected;
        if (ForceUninstallButton != null) ForceUninstallButton.IsEnabled = !value && hasAppSelected && !hasPendingSelected;
        if (QuietUninstallButton != null) QuietUninstallButton.IsEnabled = !value && !hasPendingSelected && (selectedRow?.App.CanQuietUninstall ?? false);
        if (CleanPendingButton != null) CleanPendingButton.IsEnabled = !value && hasPendingSelected;
        if (DismissPendingButton != null) DismissPendingButton.IsEnabled = !value && hasPendingSelected;
        if (BannerCleanPendingButton != null) BannerCleanPendingButton.IsEnabled = !value && pendingResidues.Count > 0;
        if (BannerViewPendingButton != null) BannerViewPendingButton.IsEnabled = !value;
        if (RefreshAppsButton != null) RefreshAppsButton.IsEnabled = !value;
        if (GuardApplyEnvButton != null) GuardApplyEnvButton.IsEnabled = !value && GetVisibleEnvGuardItems().Any(i => i.IsSelected && i.CanSelect) && guardDrives.Count > 0;
        if (GuardMigrateFolderButton != null) UpdateFolderMigrateButtonState();
        if (CustomMigrateButton != null) CustomMigrateButton.IsEnabled = !value && guardDrives.Count > 0;
        if (GuardRelocateIndexButton != null) GuardRelocateIndexButton.IsEnabled = !value && guardDrives.Count > 0;
        if (GuardClearIndexButton != null) GuardClearIndexButton.IsEnabled = !value && ScanIndexStore.GetAllIndexSizeBytes(AppSettings.ResolveIndexDirectory()) > 0;
        if (GuardPickRootButton != null) GuardPickRootButton.IsEnabled = !value;
        if (UnifiedRestoreButton != null) UpdateUnifiedRestoreButtonState();
        Footer.Text = message;
        HeaderStatus.Text = value ? "正在处理" : "就绪";
        if (HeaderStatusDot != null)
            HeaderStatusDot.Fill = ThemeManager.GetBrush(value ? "AccentPrimaryBrush" : "SafeFocalBrush");
        StopScanButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        StopDiskButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ScanAsync()
    {
        if (busy) return;
        cancellation.Dispose(); cancellation = new();
        SetBusy(true, "正在查找可安全清理的缓存…");
        HeroLabel.Text = "正在检查缓存";
        Total.FontSize = 32;
        Total.Text = "正在检查…";
        UpdateCleanRingGauge(0, true, "检查中");
        try
        {
            candidates = await Task.Run(() => CacheService.Discover().Select(r => cache.Scan(r, cancellation.Token)).ToArray());
            SetCacheSummaries(candidates.GroupBy(c => c.Name).Select(g => new CacheSummary(g.Key, g.ToArray())).ToArray());
            HeroLabel.Text = "可安全清理缓存";
            UpdateSelectedCacheTotals();
            ScanStatus.Text = "已核查浏览器、显卡缓存、安装包缓存、剪映与录屏软件内核缓存及过期临时文件。";
            Details.Text = "文件预览（最多显示 2000 项）\n" + string.Join(Environment.NewLine, candidates.SelectMany(c => c.Files).Take(2000).Select(f => $"{Format.Bytes(f.Size)}   {f.Path}"));
        }
        catch (OperationCanceledException) { Total.Text = "检查已停止"; candidates = []; SetCacheSummaries([]); UpdateCleanRingGauge(0, false, "已停止"); }
        catch (Exception ex) { Total.Text = "检查未完成"; UpdateCleanRingGauge(0, false, "异常"); ShowError(ex); }
        finally { SetBusy(false, "检查结束"); }
    }

    private void SetCacheSummaries(IReadOnlyList<CacheSummary> items)
    {
        foreach (var existing in cacheSummaries) existing.PropertyChanged -= OnCacheSummaryChanged;
        cacheSummaries = items;
        foreach (var item in cacheSummaries) item.PropertyChanged += OnCacheSummaryChanged;
        CacheGrid.ItemsSource = cacheSummaries;
    }

    private void OnCacheSummaryChanged(object? sender, PropertyChangedEventArgs e) => UpdateSelectedCacheTotals();

    private void UpdateSelectedCacheTotals()
    {
        if (cacheSummaries.Count == 0) return;
        var selected = cacheSummaries.Where(s => s.IsSelected).ToArray();
        var totalBytes = cacheSummaries.Sum(s => s.Bytes);
        var selectedBytes = selected.Sum(s => s.Bytes);
        Total.FontSize = 34;
        Total.Text = Format.Bytes(selectedBytes);
        GroupCount.Text = $"已选 {selected.Length}/{cacheSummaries.Count} 项";
        CleanButton.IsEnabled = !busy && selectedBytes > 0;
        var ratio = totalBytes > 0 ? Math.Clamp(selectedBytes / (double)totalBytes, 0d, 1d) : 0d;
        UpdateCleanRingGauge(ratio, false, totalBytes > 0 ? $"{ratio * 100:F0}%" : "0%");
    }

    private async void OnScan(object sender, RoutedEventArgs e) => await ScanAsync();
    private void OnCancel(object sender, RoutedEventArgs e) => cancellation.Cancel();

    private void OnCacheSelected(object sender, SelectionChangedEventArgs e)
    {
        if (CacheGrid.SelectedItem is CacheSummary item) CacheDetail.Text = item.Effect;
    }

    private async void OnClean(object sender, RoutedEventArgs e)
    {
        var selectedSummaries = cacheSummaries.Where(s => s.IsSelected && s.Bytes > 0).ToArray();
        var selectedCandidates = selectedSummaries.SelectMany(s => s.Candidates).ToArray();
        if (busy || selectedCandidates.Length == 0) return;
        var summary = string.Join("\n\n", selectedSummaries.Select(s => s.Name + "\n" + s.Effect));
        if (!ActionDialog.Confirm(this, "清理选中缓存", $"即将清理已勾选的 {selectedSummaries.Length} 项缓存，共可释放 {Format.Bytes(selectedCandidates.Sum(c => c.Bytes))}。\n\n{summary}", "开始清理")) return;
        cancellation.Dispose(); cancellation = new();
        SetBusy(true, "正在清理缓存…");
        UpdateCleanRingGauge(0, true, "清理中");
        try
        {
            OperationLog.Write("cleanup-start", new { roots = selectedCandidates.Select(c => c.Rule.Root).ToArray() });
            var result = await Task.Run(() => cache.Clean(selectedCandidates, cancellation.Token));
            Total.Text = result.Skipped == 0 && !cancellation.IsCancellationRequested ? "清理完成" : "已完成部分清理";
            Total.FontSize = 30;
            HeroLabel.Text = "本次清理结果";
            ScanStatus.Text = $"已清理 {result.Deleted} 个文件，释放 {Format.Bytes(result.Bytes)}，跳过 {result.Skipped} 项。";
            Details.Text = string.Join(Environment.NewLine, result.Errors);
            candidates = []; SetCacheSummaries([]);
            GroupCount.Text = "可重新检查";
            UpdateCleanRingGauge(1.0, false, "已净");
            RefreshDrive();
            if (!OperationLog.TryWrite("cleanup-result", result)) ScanStatus.Text += " 操作记录写入失败，请检查可用空间。";
        }
        catch (Exception ex) { UpdateCleanRingGauge(0, false, "失败"); ShowError(ex); }
        finally { SetBusy(false, "清理结束"); }
    }

    // Uninstaller tab logic is implemented in MainWindow.Uninstaller.cs

    private void OnWindowsApps(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true });

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(OperationLog.DataDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { OperationLog.DataDirectory }, UseShellExecute = true });
    }

    private void ShowError(Exception ex) { Footer.Text = ex.Message; ActionDialog.Info(this, "操作未完成", ex.Message); }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (refreshingDisk || switchingDrive) { StopAppResortTimer(); driveSwitchCts?.Cancel(); cancellation.Cancel(); inspectionCancellation?.Cancel(); folderSizeCancellation?.Cancel(); return; }
        if (busy) { e.Cancel = true; ActionDialog.Info(this, "任务进行中", "请先停止当前检查或完成卸载向导，再关闭窗口。"); }
        else { StopAppResortTimer(); driveSwitchCts?.Cancel(); inspectionCancellation?.Cancel(); folderSizeCancellation?.Cancel(); }
    }

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();
    private void OnMinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeWindow(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (MaximizeGlyph == null) return;
        MaximizeGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeWindowButton.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
    }

    private void OnNavigation(object sender, RoutedEventArgs e)
    {
        if (MainTabs != null && sender is RadioButton { Tag: string index }) MainTabs.SelectedIndex = int.Parse(index);
    }

    private void OnPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MainTabs == null || !ReferenceEquals(e.OriginalSource, MainTabs)) return;
        var navigation = new[] { Nav0, Nav1, Nav2, Nav3 };
        var index = MainTabs.SelectedIndex;
        if (index < 0 || index >= navigation.Length) return;
        navigation[index].IsChecked = true;
        PageTitle.Text = ((TabItem)MainTabs.SelectedItem).Header.ToString();
        if (index == 1) { EnsureGuardAutoDiscoveryStarted(); UpdateGuardDriveFlowHeader(); }
        if (index == 2) UpdateElevateButtonVisibility();
        if (index == 3) { RefreshUnifiedBackups(); RefreshIndexStatus(); }
    }

    private async void RefreshDrive(string? path = null)
    {
        if (driveCards.Count == 0) return;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            var target = driveCards.FirstOrDefault(c => c.Root.Equals(root, StringComparison.OrdinalIgnoreCase));
            if (target != null)
            {
                await UpdateDriveCardAsync(target);
                UpdateDiskWaterline();
                UpdateGuardDriveFlowHeader();
                return;
            }
        }
        foreach (var card in driveCards)
            _ = UpdateDriveCardAsync(card);
        UpdateDiskWaterline();
        UpdateGuardDriveFlowHeader();
    }
}
