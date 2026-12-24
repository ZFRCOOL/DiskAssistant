using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class MainWindow
{
    private sealed class AppRowItem : INotifyPropertyChanged
    {
        private ImageSource? iconSource;
        private long measuredBytes;
        private bool sizeMeasured;

        public AppRowItem(InstalledApp app)
        {
            App = app;
            measuredBytes = app.EstimatedBytes;
            sizeMeasured = app.EstimatedBytes > 0 || string.IsNullOrWhiteSpace(app.Location);
            InstallDateText = string.IsNullOrEmpty(app.InstallDateText) ? "—" : app.InstallDateText;
            SortDateText = app.InstallDateText;

            if (app.IsOrphaned)
            {
                BadgeText = "失效项";
                BadgeKind = "danger";
            }
            else if (app.Kind == AppKind.StorePackage)
            {
                BadgeText = "商店";
                BadgeKind = "info";
            }
            else if (app.View == Microsoft.Win32.RegistryView.Registry32)
            {
                BadgeText = "32位";
                BadgeKind = "info";
            }
            else if (app.CanQuietUninstall)
            {
                BadgeText = "支持静默";
                BadgeKind = "safe";
            }
            else
            {
                BadgeText = "";
                BadgeKind = "info";
            }

            SubtitleText = string.IsNullOrWhiteSpace(app.Location)
                ? app.Publisher
                : $"{app.Publisher}  ·  {app.Location}{(app.IsLocationInferred ? "（自动定位）" : "")}";
        }

        public AppRowItem(PendingResidueRecord pending)
        {
            PendingRecord = pending;
            App = pending.App;
            measuredBytes = pending.LastResidueBytes;
            sizeMeasured = true;
            var localTime = pending.UninstalledUtc.ToLocalTime();
            InstallDateText = localTime.ToString("yyyy-MM-dd");
            SortDateText = localTime.ToString("yyyyMMddHHmmss");
            BadgeText = "待清残留";
            BadgeKind = "attention";
            SubtitleText = pending.LastResidueCount > 0
                ? $"上次扫出 {pending.LastResidueCount} 项残留 · 卸载于 {localTime:MM-dd HH:mm}"
                : $"{(string.IsNullOrWhiteSpace(pending.LastNote) ? "待深扫注册表与文件残留" : pending.LastNote)} · {localTime:MM-dd HH:mm}";
        }

        public PendingResidueRecord? PendingRecord { get; }
        public InstalledApp App { get; }
        public string Name => App.Name;
        public string Publisher => App.Publisher;
        public string Version => App.Version;
        public string InstallDateText { get; }
        public string SortDateText { get; }
        public string BadgeText { get; }
        public string BadgeKind { get; }
        public string SubtitleText { get; }

        public ImageSource? IconSource
        {
            get => iconSource;
            set
            {
                if (ReferenceEquals(iconSource, value)) return;
                iconSource = value;
                PropertyChanged?.Invoke(this, new(nameof(IconSource)));
            }
        }

        public long EffectiveBytes => measuredBytes;
        public bool IsMeasuring => PendingRecord == null && !sizeMeasured && measuredBytes <= 0 && !string.IsNullOrWhiteSpace(App.Location);
        public string RowKey => PendingRecord != null
            ? $"pending:{PendingRecord.Id}"
            : $"{App.Kind}|{App.Hive}|{App.View}|{App.RegistryPath}|{App.PackageFullName}|{App.Name}";

        public string SizeText
        {
            get
            {
                if (PendingRecord != null)
                {
                    if (measuredBytes > 0) return Format.Bytes(measuredBytes);
                    return PendingRecord.LastResidueCount > 0 ? $"{PendingRecord.LastResidueCount} 项" : "待深扫";
                }
                if (measuredBytes > 0) return Format.Bytes(measuredBytes);
                if (!sizeMeasured && !string.IsNullOrWhiteSpace(App.Location)) return "测算中…";
                return "未提供";
            }
        }

        public void SetMeasuredBytes(long bytes)
        {
            sizeMeasured = true;
            if (bytes > 0) measuredBytes = bytes;
            PropertyChanged?.Invoke(this, new(nameof(EffectiveBytes)));
            PropertyChanged?.Invoke(this, new(nameof(IsMeasuring)));
            PropertyChanged?.Invoke(this, new(nameof(SizeText)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private enum AppFilterMode { AllDesktop, Store, Large, Recent, Orphan, PendingResidue }

    private readonly PendingResidueStore pendingResidueStore = Environment.GetCommandLineArgs().Contains("--smoke")
        ? new PendingResidueStore(Path.Combine(Environment.CurrentDirectory, ".test-data", "ui-smoke-pending"))
        : PendingResidueStore.Default;
    private IReadOnlyList<InstalledApp> storeApps = [];
    private IReadOnlyList<AppRowItem> desktopRows = [];
    private IReadOnlyList<AppRowItem> storeRows = [];
    private IReadOnlyList<PendingResidueRecord> pendingResidues = [];
    private IReadOnlyList<AppRowItem> pendingRows = [];
    private bool storeAppsLoaded;
    private bool storeAppsLoading;
    private CancellationTokenSource? appEnrichCts;
    private CancellationTokenSource? skipUninstallWaitCts;
    private AppSortField currentAppSortField = AppSortField.Size;
    private bool currentAppSortDescending = true;
    private bool syncingAppSortUi;
    private bool syncingAppSelection;
    private bool appSizeMeasuringActive;
    private int appMeasuredDoneCount;
    private int appMeasuredTotalCount;
    private System.Windows.Threading.DispatcherTimer? appResortTimer;
    private bool appResortPending;

    private void StopAppResortTimer()
    {
        appResortPending = false;
        if (appResortTimer != null)
            appResortTimer.Stop();
    }

    private void ScheduleAppResort()
    {
        appResortPending = true;
        if (appResortTimer == null)
        {
            appResortTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            appResortTimer.Tick += (_, _) =>
            {
                appResortTimer.Stop();
                if (!appResortPending) return;
                appResortPending = false;
                FilterApps(preserveSelection: true);
            };
        }
        if (!appResortTimer.IsEnabled)
            appResortTimer.Start();
    }

    private async Task RefreshAppsAsync()
    {
        try
        {
            apps = await Task.Run(AppInventory.Read);
            desktopRows = apps
                .DistinctBy(a => (a.Name, a.Command, a.Hive))
                .Select(a => new AppRowItem(a))
                .ToArray();

            if (AppFilterStoreButton?.IsChecked == true)
                await EnsureStoreAppsLoadedAsync(forceReload: true);

            FilterApps();
            StartAppEnrichment(desktopRows);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task EnsureStoreAppsLoadedAsync(bool forceReload = false)
    {
        if ((storeAppsLoaded && !forceReload) || storeAppsLoading) return;
        storeAppsLoading = true;
        try
        {
            storeApps = await Task.Run(() => StoreAppService.ReadStoreApps());
            storeRows = storeApps.Select(a => new AppRowItem(a)).ToArray();
            storeAppsLoaded = true;
            if (AppFilterStoreButton?.IsChecked == true)
                FilterApps();
            StartAppEnrichment(storeRows);
        }
        catch { }
        finally { storeAppsLoading = false; }
    }

    private void StartAppEnrichment(IReadOnlyList<AppRowItem> rows)
    {
        StopAppResortTimer();
        appEnrichCts?.Cancel();
        appEnrichCts?.Dispose();
        var cts = new CancellationTokenSource();
        appEnrichCts = cts;
        var token = cts.Token;

        var prioritized = rows.OrderByDescending(r => r.EffectiveBytes).ToArray();

        // Stream 1: fast icon extraction (never blocked by directory size calculation)
        _ = Task.Run(async () =>
        {
            foreach (var row in prioritized)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    var icon = AppIconExtractor.TryExtract(row.App);
                    if (icon != null)
                        await Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) row.IconSource = icon; });
                }
                catch { }
            }
        }, token);

        var toMeasure = prioritized
            .Where(r => r.PendingRecord == null && r.App.EstimatedBytes <= 0 && !string.IsNullOrWhiteSpace(r.App.Location) && Directory.Exists(r.App.Location))
            .ToArray();

        if (toMeasure.Length == 0)
        {
            appSizeMeasuringActive = false;
            appMeasuredDoneCount = 0;
            appMeasuredTotalCount = 0;
            FilterApps(preserveSelection: true);
            return;
        }

        appSizeMeasuringActive = true;
        appMeasuredDoneCount = 0;
        appMeasuredTotalCount = toMeasure.Length;
        UpdateAppInventorySummary();

        // Stream 2: background directory size measurement with 400ms throttled resort
        _ = Task.Run(async () =>
        {
            var semaphore = new SemaphoreSlim(4);
            var tasks = toMeasure.Select(async row =>
            {
                if (token.IsCancellationRequested) return;
                await semaphore.WaitAsync(token);
                long bytes = 0;
                try
                {
                    if (token.IsCancellationRequested) return;
                    bytes = TryLookupSizeFromDiskScan(row.App.Location)
                            ?? FolderMigrationService.ComputeDirectorySize(row.App.Location, token);
                }
                catch (OperationCanceledException) { return; }
                catch { }
                finally
                {
                    semaphore.Release();
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    row.SetMeasuredBytes(bytes);
                    appMeasuredDoneCount++;
                    ScheduleAppResort();
                });
            });

            try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                StopAppResortTimer();
                appSizeMeasuringActive = false;
                FilterApps(preserveSelection: true);
            });
        }, token);
    }

    private long? TryLookupSizeFromDiskScan(string location)
    {
        if (diskResult == null) return null;
        try
        {
            var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            var hit = diskResult.Root.Descendants()
                .FirstOrDefault(n => n.IsDirectory && n.Path.Equals(norm, StringComparison.OrdinalIgnoreCase));
            return hit?.Bytes;
        }
        catch { return null; }
    }

    private AppFilterMode GetCurrentAppFilterMode()
    {
        if (AppFilterStoreButton?.IsChecked == true) return AppFilterMode.Store;
        if (AppFilterLargeButton?.IsChecked == true) return AppFilterMode.Large;
        if (AppFilterRecentButton?.IsChecked == true) return AppFilterMode.Recent;
        if (AppFilterOrphanButton?.IsChecked == true) return AppFilterMode.Orphan;
        if (AppFilterPendingResidueButton?.IsChecked == true) return AppFilterMode.PendingResidue;
        return AppFilterMode.AllDesktop;
    }

    private void RefreshPendingResidues()
    {
        pendingResidues = pendingResidueStore.List();
        pendingRows = pendingResidues.Select(p => new AppRowItem(p)).ToArray();

        if (AppFilterPendingResidueButton != null)
        {
            AppFilterPendingResidueButton.Content = pendingResidues.Count > 0
                ? $"待清残留 ({pendingResidues.Count})"
                : "待清残留";
        }

        if (Nav2ResidueBadge != null && Nav2ResidueCount != null)
        {
            Nav2ResidueBadge.Visibility = pendingResidues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Nav2ResidueCount.Text = pendingResidues.Count.ToString();
        }

        if (PendingResidueBanner != null && PendingResidueBannerText != null)
        {
            if (pendingResidues.Count == 0)
            {
                PendingResidueBanner.Visibility = Visibility.Collapsed;
            }
            else
            {
                var latest = pendingResidues[0];
                var countHint = latest.LastResidueCount > 0 ? $"，约 {latest.LastResidueCount} 项残留" : "";
                PendingResidueBannerText.Text = pendingResidues.Count == 1
                    ? $"「{latest.App.Name}」尚有卸载后的残留与注册表未清理{countHint}"
                    : $"有 {pendingResidues.Count} 款已卸载软件尚有残留与注册表未清理（最近：{latest.App.Name}{countHint}）";
                PendingResidueBanner.Visibility = Visibility.Visible;
                if (BannerCleanPendingButton != null)
                {
                    BannerCleanPendingButton.Content = pendingResidues.Count == 1 ? "立即清理残留" : "去处理待清残留";
                    BannerCleanPendingButton.IsEnabled = !busy;
                }
                if (BannerViewPendingButton != null)
                    BannerViewPendingButton.Visibility = pendingResidues.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        if (GetCurrentAppFilterMode() == AppFilterMode.PendingResidue)
            FilterApps();
    }

    private void FilterApps(bool preserveSelection = true)
    {
        if (AppsGrid == null || Search == null) return;
        var selectedKey = preserveSelection ? (AppsGrid.SelectedItem as AppRowItem)?.RowKey : null;
        var mode = GetCurrentAppFilterMode();
        var query = Search.Text.Trim();

        IEnumerable<AppRowItem> source = mode switch
        {
            AppFilterMode.Store => storeRows,
            AppFilterMode.PendingResidue => pendingRows,
            _ => desktopRows
        };

        source = mode switch
        {
            AppFilterMode.Large => source.Where(r => r.EffectiveBytes >= 500L * 1024 * 1024),
            AppFilterMode.Recent => source.Where(r =>
                DateTime.TryParse(r.App.InstallDateText, out var dt) && dt >= DateTime.Today.AddDays(-60)),
            AppFilterMode.Orphan => source.Where(r => r.App.IsOrphaned),
            _ => source
        };

        if (!string.IsNullOrEmpty(query))
        {
            source = source.Where(r =>
                r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.App.Location.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        IReadOnlyList<AppRowItem> result = mode == AppFilterMode.PendingResidue && currentAppSortField == AppSortField.Size && currentAppSortDescending
            ? source.ToArray()
            : AppSortHelper.Sort(
                source,
                currentAppSortField,
                currentAppSortDescending,
                r => r.EffectiveBytes,
                r => r.IsMeasuring,
                r => r.Name,
                r => r.SortDateText,
                r => r.Version);

        AppsGrid.Tag = result.Select(r => r.EffectiveBytes).DefaultIfEmpty(0).Max();
        syncingAppSelection = true;
        try
        {
            AppsGrid.ItemsSource = result;
            if (!string.IsNullOrEmpty(selectedKey))
            {
                var matched = result.FirstOrDefault(r => r.RowKey == selectedKey);
                if (matched != null)
                    AppsGrid.SelectedItem = matched;
            }
        }
        finally { syncingAppSelection = false; }

        SyncAppsColumnSortArrows();
        UpdateAppInventorySummary();
        UpdateUninstallerActionButtons(AppsGrid.SelectedItem as AppRowItem);
    }

    private void SyncAppsColumnSortArrows()
    {
        if (AppsGrid == null) return;
        var targetMember = currentAppSortField switch
        {
            AppSortField.InstallDate => "SortDateText",
            AppSortField.Name => "Name",
            AppSortField.Version => "Version",
            _ => "EffectiveBytes"
        };
        foreach (var col in AppsGrid.Columns)
        {
            col.SortDirection = col.SortMemberPath == targetMember
                ? (currentAppSortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending)
                : null;
        }
    }

    private void UpdateAppInventorySummary()
    {
        if (AppInventorySummary == null || AppsGrid == null) return;
        var shown = AppsGrid.ItemsSource as IReadOnlyList<AppRowItem> ?? [];
        var totalBytes = shown.Sum(r => r.EffectiveBytes);
        if (GetCurrentAppFilterMode() == AppFilterMode.PendingResidue)
        {
            AppInventorySummary.Text = shown.Count == 0
                ? "当前没有待清残留记录"
                : $"待清理残留 {shown.Count} 款（涉及残留文件约 {Format.Bytes(totalBytes)}）";
            return;
        }
        var orphanCount = desktopRows.Count(r => r.App.IsOrphaned);
        var baseText = orphanCount > 0
            ? $"当前显示 {shown.Count} 款（约 {Format.Bytes(totalBytes)}）· 发现 {orphanCount} 个失效项"
            : $"当前显示 {shown.Count} 款软件 · 合计占用约 {Format.Bytes(totalBytes)}";
        if (appSizeMeasuringActive && appMeasuredTotalCount > 0)
            baseText += $" · 正在测算目录大小 ({appMeasuredDoneCount}/{appMeasuredTotalCount})…";
        AppInventorySummary.Text = baseText;
    }

    private void UpdateElevateButtonVisibility()
    {
        if (AppElevateButton == null) return;
        using var id = WindowsIdentity.GetCurrent();
        bool isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        AppElevateButton.Visibility = isAdmin ? Visibility.Collapsed : Visibility.Visible;
    }

    private InstalledApp? GetSelectedInstalledApp() => (AppsGrid?.SelectedItem as AppRowItem)?.App;

    private void SelectAppInGrid(InstalledApp target)
    {
        if (AppsGrid?.ItemsSource is not IEnumerable<AppRowItem> rows) return;
        var match = rows.FirstOrDefault(r =>
            r.App.RegistryPath == target.RegistryPath && r.App.Hive == target.Hive && r.App.View == target.View)
            ?? rows.FirstOrDefault(r => r.App.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            AppsGrid.SelectedItem = match;
            AppsGrid.ScrollIntoView(match);
        }
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => FilterApps();
    private async void OnRefreshApps(object sender, RoutedEventArgs e) { if (!busy) await RefreshAppsAsync(); }

    private void OnAppSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingAppSortUi || AppSortCombo == null) return;
        (currentAppSortField, currentAppSortDescending) = AppSortCombo.SelectedIndex switch
        {
            1 => (AppSortField.InstallDate, true),
            2 => (AppSortField.Name, false),
            _ => (AppSortField.Size, true)
        };
        FilterApps(preserveSelection: true);
    }

    private void OnAppsGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var nextField = e.Column.SortMemberPath switch
        {
            "SortDateText" => AppSortField.InstallDate,
            "Name" => AppSortField.Name,
            "Version" => AppSortField.Version,
            _ => AppSortField.Size
        };

        if (currentAppSortField == nextField)
            currentAppSortDescending = !currentAppSortDescending;
        else
        {
            currentAppSortField = nextField;
            currentAppSortDescending = nextField is AppSortField.Size or AppSortField.InstallDate;
        }

        if (AppSortCombo != null && nextField != AppSortField.Version)
        {
            syncingAppSortUi = true;
            try
            {
                AppSortCombo.SelectedIndex = nextField switch
                {
                    AppSortField.InstallDate => 1,
                    AppSortField.Name => 2,
                    _ => 0
                };
            }
            finally { syncingAppSortUi = false; }
        }

        FilterApps(preserveSelection: true);
    }

    private async void OnAppFilterChanged(object sender, RoutedEventArgs e)
    {
        if (AppFilterStoreButton?.IsChecked == true && !storeAppsLoaded)
            await EnsureStoreAppsLoadedAsync();
        FilterApps();
    }

    private void OnAppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (syncingAppSelection) return;
        var row = AppsGrid?.SelectedItem as AppRowItem;
        UpdateUninstallerActionButtons(row);
        if (row == null) return;

        var app = row.App;
        var pathHint = string.IsNullOrWhiteSpace(app.Location) ? "未检测到本地目录" : app.Location;
        if (row.PendingRecord is { } pending)
        {
            AppDetail.Text = pending.LastResidueCount > 0
                ? $"[待清残留] {app.Name}（{pathHint}）— 上次扫出 {pending.LastResidueCount} 项残留，点击右侧「重新扫描并清理残留」即可弹出清理窗口。"
                : $"[待清残留] {app.Name}（{pathHint}）— 点击右侧「重新扫描并清理残留」立即排查注册表与残留文件。";
            return;
        }

        AppDetail.Text = app.IsOrphaned
            ? $"[失效残留项] {pathHint} — 原卸载程序已丢失，建议直接点击「强制卸载」或「仅扫残留」连根清除。"
            : $"{app.Description}  安装位置：{pathHint}";
    }

    private void UpdateUninstallerActionButtons(AppRowItem? row)
    {
        var inPendingMode = GetCurrentAppFilterMode() == AppFilterMode.PendingResidue || row?.PendingRecord != null;
        var app = row?.App;

        if (inPendingMode)
        {
            UninstallButton.Visibility = Visibility.Collapsed;
            if (ScanResidueButton != null) ScanResidueButton.Visibility = Visibility.Collapsed;
            if (ForceUninstallButton != null) ForceUninstallButton.Visibility = Visibility.Collapsed;
            if (QuietUninstallButton != null) QuietUninstallButton.Visibility = Visibility.Collapsed;
            if (CleanPendingButton != null)
            {
                CleanPendingButton.Visibility = Visibility.Visible;
                CleanPendingButton.IsEnabled = !busy && row?.PendingRecord != null;
            }
            if (DismissPendingButton != null)
            {
                DismissPendingButton.Visibility = Visibility.Visible;
                DismissPendingButton.IsEnabled = !busy && row?.PendingRecord != null;
            }
        }
        else
        {
            UninstallButton.Visibility = Visibility.Visible;
            UninstallButton.IsEnabled = !busy && app != null;
            if (ScanResidueButton != null)
            {
                ScanResidueButton.Visibility = Visibility.Visible;
                ScanResidueButton.IsEnabled = !busy && app != null;
            }
            if (ForceUninstallButton != null)
            {
                ForceUninstallButton.Visibility = Visibility.Visible;
                ForceUninstallButton.IsEnabled = !busy && app != null;
            }
            if (QuietUninstallButton != null)
            {
                var canQuiet = app != null && app.CanQuietUninstall && app.Kind != AppKind.StorePackage;
                QuietUninstallButton.Visibility = canQuiet ? Visibility.Visible : Visibility.Collapsed;
                QuietUninstallButton.IsEnabled = !busy && canQuiet;
            }
            if (CleanPendingButton != null) CleanPendingButton.Visibility = Visibility.Collapsed;
            if (DismissPendingButton != null) DismissPendingButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnAppsGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindVisualAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is AppRowItem item)
        {
            AppsGrid.SelectedItem = item;
            row.IsSelected = true;
        }
    }

    private void OnAppsGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = AppsGrid?.SelectedItem as AppRowItem;
        if (row == null)
        {
            e.Handled = true;
            return;
        }

        var isPending = row.PendingRecord != null || GetCurrentAppFilterMode() == AppFilterMode.PendingResidue;
        var app = row.App;
        if (CtxUninstall != null) CtxUninstall.Visibility = isPending ? Visibility.Collapsed : Visibility.Visible;
        if (CtxQuietUninstall != null)
        {
            CtxQuietUninstall.Visibility = isPending ? Visibility.Collapsed : Visibility.Visible;
            CtxQuietUninstall.IsEnabled = app.CanQuietUninstall;
        }
        if (CtxForceUninstall != null) CtxForceUninstall.Visibility = isPending ? Visibility.Collapsed : Visibility.Visible;
        if (CtxScanResidue != null) CtxScanResidue.Visibility = isPending ? Visibility.Collapsed : Visibility.Visible;
        if (CtxCleanPending != null) CtxCleanPending.Visibility = isPending ? Visibility.Visible : Visibility.Collapsed;
        if (CtxDismissPending != null) CtxDismissPending.Visibility = isPending ? Visibility.Visible : Visibility.Collapsed;
        if (CtxOpenLocation != null) CtxOpenLocation.IsEnabled = !string.IsNullOrWhiteSpace(app.Location) && Directory.Exists(app.Location);
        if (CtxOpenRegistry != null) CtxOpenRegistry.IsEnabled = app.Kind == AppKind.Win32 && !string.IsNullOrWhiteSpace(app.RegistryPath);
    }

    private async void OnAppsGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (busy) return;
        if (AppsGrid?.SelectedItem is AppRowItem { PendingRecord: { } pending })
        {
            await RunResidueScanAndCleanAsync(
                pending.App,
                fromUninstall: true,
                forceMode: pending.ForceMode,
                pendingRecordId: pending.Id);
        }
    }

    private async void OnBannerCleanPendingResidue(object sender, RoutedEventArgs e)
    {
        if (busy || pendingResidues.Count == 0) return;
        if (pendingResidues.Count == 1)
        {
            var only = pendingResidues[0];
            await RunResidueScanAndCleanAsync(
                only.App,
                fromUninstall: true,
                forceMode: only.ForceMode,
                pendingRecordId: only.Id);
            return;
        }

        SwitchToPendingResidueTab();
    }

    private void OnBannerViewPendingResidues(object sender, RoutedEventArgs e) => SwitchToPendingResidueTab();

    private void SwitchToPendingResidueTab()
    {
        if (AppFilterPendingResidueButton == null) return;
        AppFilterPendingResidueButton.IsChecked = true;
        FilterApps();
        if (AppsGrid.Items.Count > 0)
            AppsGrid.SelectedIndex = 0;
    }

    private async void OnCleanSelectedPendingResidue(object sender, RoutedEventArgs e)
    {
        if (busy || AppsGrid?.SelectedItem is not AppRowItem { PendingRecord: { } pending }) return;
        await RunResidueScanAndCleanAsync(
            pending.App,
            fromUninstall: true,
            forceMode: pending.ForceMode,
            pendingRecordId: pending.Id);
    }

    private void OnDismissSelectedPendingResidue(object sender, RoutedEventArgs e)
    {
        if (busy || AppsGrid?.SelectedItem is not AppRowItem { PendingRecord: { } pending }) return;
        pendingResidueStore.Remove(pending.Id);
        RefreshPendingResidues();
        AppDetail.Text = $"已忽略「{pending.App.Name}」的待清残留提醒。";
    }

    private void OnElevateForApps(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            psi.ArgumentList.Add("--tab");
            psi.ArgumentList.Add("uninstall");
            if (Process.Start(psi) != null) Close();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Footer.Text = "已取消管理员授权，日常卸载仍会自动按需提权清理全局残留。";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void OnScanResidue(object sender, RoutedEventArgs e)
    {
        var app = GetSelectedInstalledApp();
        if (busy || app == null) return;
        await RunResidueScanAndCleanAsync(app, fromUninstall: false, forceMode: false);
    }

    private async void OnUninstall(object sender, RoutedEventArgs e) => await ExecuteStandardUninstallAsync(quiet: false);
    private async void OnQuietUninstall(object sender, RoutedEventArgs e) => await ExecuteStandardUninstallAsync(quiet: true);

    private void OnSkipUninstallWait(object sender, RoutedEventArgs e) => skipUninstallWaitCts?.Cancel();

    private async Task ExecuteStandardUninstallAsync(bool quiet)
    {
        var app = GetSelectedInstalledApp();
        if (busy || app == null) return;

        var modeTitle = quiet ? "静默卸载 " + app.Name : "卸载 " + app.Name;
        var modeDesc = quiet
            ? "将使用静默参数自动完成卸载（不弹出或尽量少弹出向导窗口）。"
            : "将调用官方卸载程序并追踪全部派生子进程（自动忽略卸载后弹出的调查网页）。";

        if (!ActionDialog.Confirm(this, modeTitle,
            $"{app.Description}\n\n{modeDesc}\n卸载前请保存正在编辑的内容。\n卸载完成后将默认自动深度扫描十大域注册表与残留目录，并弹出清理窗口由你确认或取消。",
            quiet ? "开始静默卸载" : "确认卸载"))
            return;

        SetBusy(true, quiet ? $"正在静默卸载「{app.Name}」…" : $"正在追踪「{app.Name}」官方卸载程序…");
        cancellation.Dispose(); cancellation = new();
        skipUninstallWaitCts?.Dispose();
        skipUninstallWaitCts = new();
        if (UninstallWaitText != null)
            UninstallWaitText.Text = $"正在等待「{app.Name}」官方卸载程序完成，结束后将自动弹出残留与注册表清理窗口…";
        if (UninstallWaitBanner != null)
            UninstallWaitBanner.Visibility = Visibility.Visible;

        bool verified = false;
        bool restartRequired = false;
        bool registryStillPresent = false;
        string summaryMessage = "";
        try
        {
            OperationLog.Write("uninstall-start", new { app.Name, app.Version, quiet });
            var result = await Task.Run(() =>
                UninstallService.RunAsync(app, cancellation.Token, quiet, skipUninstallWaitCts.Token));
            verified = result.Verified;
            restartRequired = result.RestartRequired;
            registryStillPresent = result.RegistryEntryStillPresent;
            summaryMessage = result.Message;
            if (!OperationLog.TryWrite("uninstall-result", new { app.Name, result, summaryMessage }))
                summaryMessage += "\n操作记录未能写入。";
            AppDetail.Text = summaryMessage;
            await RefreshAppsAsync();
        }
        catch (OperationCanceledException)
        {
            await RefreshAppsAsync();
            var stillInstalled = apps.Any(a =>
                a.RegistryPath == app.RegistryPath && a.Hive == app.Hive && a.View == app.View);
            if (!stillInstalled)
            {
                pendingResidueStore.Upsert(app, 0, 0, forceMode: false, lastNote: "卸载等待被手动停止，建议重新扫描残留");
                RefreshPendingResidues();
                summaryMessage = $"「{app.Name}」已从已安装列表移除，已保留到「待清残留」入口以便随时清理。";
            }
            else
            {
                summaryMessage = "已停止等待。若官方卸载仍在运行，完成后可在列表右键「仅扫残留」。";
            }
            AppDetail.Text = summaryMessage;
        }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            if (UninstallWaitBanner != null) UninstallWaitBanner.Visibility = Visibility.Collapsed;
            SetBusy(false, "卸载结束");
        }

        if (verified)
        {
            await RunResidueScanAndCleanAsync(
                app,
                fromUninstall: true,
                forceMode: registryStillPresent,
                baseUninstallMessage: summaryMessage);
        }
        else if (!restartRequired && !string.IsNullOrEmpty(summaryMessage) && app.Kind == AppKind.Win32)
        {
            if (ActionDialog.Confirm(this, "改用强制卸载？",
                summaryMessage + "\n\n如果官方向导已经卡死、报错或找不到卸载程序，可以改用「强制卸载」直接结束占用进程并拔除全部文件与注册表。",
                "改用强制卸载"))
            {
                await RunForceUninstallAsync(app);
            }
        }
        else if (!string.IsNullOrEmpty(summaryMessage))
        {
            ActionDialog.Info(this, "卸载结果", summaryMessage);
        }
    }

    private async void OnForceUninstall(object sender, RoutedEventArgs e)
    {
        var app = GetSelectedInstalledApp();
        if (busy || app == null) return;
        await RunForceUninstallAsync(app);
    }

    private async Task RunForceUninstallAsync(InstalledApp app)
    {
        if (app.Kind == AppKind.StorePackage)
        {
            ActionDialog.Info(this, "提示", "微软商店应用受系统沙箱管理，请直接使用「卸载软件」或「仅扫残留」清理其数据目录。");
            return;
        }

        var lockers = await Task.Run(() => ForceUninstallService.DetectRunningProcesses(app));
        var lockSummary = lockers.Count > 0
            ? "\n\n检测到以下正在运行并可能锁定文件锁的进程（将在确认后自动结束）：\n" +
              string.Join("\n", lockers.Take(8).Select(p => $"• {p.ProcessName} (PID {p.Pid})"))
            : "\n\n未检测到锁定该目录的运行中进程。";

        var locationDesc = string.IsNullOrWhiteSpace(app.Location) ? "（未定位到独占安装目录，将仅清理注册表与相关残留）" : app.Location;
        var confirmText = $"即将跳过官方卸载程序，对「{app.Name}」执行强制拔除：\n\n• 安装目录：{locationDesc}\n• 卸载登记项：{app.RegistryPath}{lockSummary}\n\n所有注册表更改都会完整备份（可撤回），残留文件夹将移入回收站。确定继续吗？";
        if (!ActionDialog.Confirm(this, $"强制卸载 {app.Name}", confirmText, "开始强制清扫"))
            return;

        if (lockers.Count > 0)
        {
            SetBusy(true, $"正在结束「{app.Name}」相关占用进程…");
            try
            {
                var (terminated, termErrors) = await Task.Run(() => ForceUninstallService.TerminateProcesses(lockers));
                if (termErrors.Count > 0)
                {
                    ActionDialog.Info(this, "部分进程未能结束",
                        $"已结束 {terminated} 个进程，但仍有部分进程拒绝关闭（可能需要管理员权限或受内核自保护）：\n" +
                        string.Join("\n", termErrors.Take(5)) + "\n\n接下来将继续扫描可用残留项。");
                }
            }
            finally { SetBusy(false, "进程处理完成"); }
        }

        await RunResidueScanAndCleanAsync(
            app,
            fromUninstall: true,
            forceMode: true,
            baseUninstallMessage: $"已启动「{app.Name}」强制卸载全量清扫模式。");
    }

    private async Task RunResidueScanAndCleanAsync(
        InstalledApp app,
        bool fromUninstall,
        bool forceMode,
        string? baseUninstallMessage = null,
        string? pendingRecordId = null)
    {
        SetBusy(true, $"正在深度扫描「{app.Name}」十大域注册表与文件残留…");
        cancellation.Dispose(); cancellation = new();
        var token = cancellation.Token;
        IReadOnlyList<UninstallResidueItem> found = [];
        try
        {
            var currentInventory = apps;
            var env = forceMode ? new UninstallScanEnvironment(ForceMode: true) : null;
            found = await Task.Run(() => UninstallResidueScanner.Scan(app, currentInventory, token, env), token);
        }
        catch (OperationCanceledException) { AppDetail.Text = "残留扫描已停止。"; return; }
        catch (Exception ex) { ShowError(ex); return; }
        finally { SetBusy(false, "残留扫描结束"); }

        if (found.Count == 0)
        {
            if (pendingRecordId != null)
            {
                pendingResidueStore.Remove(pendingRecordId);
                RefreshPendingResidues();
            }
            else if (fromUninstall)
            {
                pendingResidueStore.RemoveByApp(app);
                RefreshPendingResidues();
            }

            var msg = fromUninstall
                ? ((string.IsNullOrEmpty(baseUninstallMessage) ? "" : baseUninstallMessage + "\n\n") +
                   "深度检查十大域未发现多余注册表或目录残留，非常干净。")
                : $"未检测到「{app.Name}」的明显独立残留项。";
            AppDetail.Text = msg;
            ActionDialog.Info(this, fromUninstall ? "卸载完成" : "扫描结果", msg);
            return;
        }

        var fileBytes = found
            .Where(i => i.Kind is ResidueKind.Directory or ResidueKind.ShortcutFile)
            .Sum(i => i.Bytes);

        if (fromUninstall || pendingRecordId != null)
        {
            var saved = pendingResidueStore.Upsert(app, found.Count, fileBytes, forceMode);
            pendingRecordId = saved.Id;
        }

        var promptResult = UninstallLeftoversDialog.Prompt(this, app, found);
        if (promptResult == null || promptResult.SelectedItems.Count == 0)
        {
            if (fromUninstall || pendingRecordId != null)
            {
                RefreshPendingResidues();
                AppDetail.Text = $"已暂缓清理「{app.Name}」的 {found.Count} 项残留，随时可点击上方「立即清理残留」或「待清残留」再次清理。";
            }
            return;
        }

        SetBusy(true, promptResult.NeedsElevation
            ? $"正在通过管理员权限清理「{app.Name}」选中的 {promptResult.SelectedItems.Count} 项残留…"
            : $"正在清理「{app.Name}」选中的 {promptResult.SelectedItems.Count} 项残留…");
        try
        {
            var cleanup = promptResult.NeedsElevation
                ? await ElevatedCleanWorker.RunElevatedAsync(app, promptResult.SelectedItems, token: cancellation.Token)
                : await Task.Run(() => UninstallResidueScanner.Clean(app, promptResult.SelectedItems));

            bool allSelected = promptResult.SelectedItems.Count == found.Count;
            bool fullyCleaned = allSelected && cleanup.Skipped == 0;
            if (pendingRecordId != null || fromUninstall)
            {
                if (fullyCleaned)
                {
                    if (pendingRecordId != null) pendingResidueStore.Remove(pendingRecordId);
                    else pendingResidueStore.RemoveByApp(app);
                }
                else
                {
                    var remaining = Math.Max(1, (found.Count - promptResult.SelectedItems.Count) + cleanup.Skipped);
                    var remainingBytes = found
                        .Except(promptResult.SelectedItems)
                        .Where(i => i.Kind is ResidueKind.Directory or ResidueKind.ShortcutFile)
                        .Sum(i => i.Bytes);
                    pendingResidueStore.Upsert(app, remaining, remainingBytes, forceMode, "部分残留尚待清理");
                }
                RefreshPendingResidues();
            }

            RefreshUnifiedBackups();
            RefreshDrive();
            await RefreshAppsAsync();

            var detail = $"已清理 {cleanup.RegistryCleaned} 项注册表/启动项/任务残留，将 {cleanup.DirectoriesRecycled} 个残留目录或快捷方式移入回收站。" +
                         (cleanup.Skipped > 0 ? $"\n跳过 {cleanup.Skipped} 项（可能是权限不足或文件正被占用）：\n" + string.Join("\n", cleanup.Errors.Take(5)) : "") +
                         (cleanup.BackupFiles.Count > 0 ? "\n\n全部注册表修改已自动备份，可在「还原与工具」随时一键撤回。" : "");
            AppDetail.Text = detail;
            ActionDialog.Info(this, "残留清理完成", (fromUninstall && !string.IsNullOrEmpty(baseUninstallMessage) ? baseUninstallMessage + "\n\n" : "") + detail);
        }
        catch (OperationCanceledException ex)
        {
            AppDetail.Text = ex.Message;
            ActionDialog.Info(this, "已取消", ex.Message);
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, "残留清理完成"); }
    }

    private void OnOpenAppLocation(object sender, RoutedEventArgs e)
    {
        var app = GetSelectedInstalledApp();
        if (app == null || string.IsNullOrWhiteSpace(app.Location) || !Directory.Exists(app.Location)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { app.Location }, UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void OnOpenAppRegistry(object sender, RoutedEventArgs e)
    {
        var app = GetSelectedInstalledApp();
        if (app == null || app.Kind != AppKind.Win32 || string.IsNullOrWhiteSpace(app.RegistryPath)) return;
        try { RegeditNavigator.OpenKey(app.Hive, app.View, app.RegistryPath); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void OnSearchAppWeb(object sender, RoutedEventArgs e)
    {
        var app = GetSelectedInstalledApp();
        if (app == null) return;
        var q = Uri.EscapeDataString($"{app.Name} {app.Publisher} 是什么软件");
        try { Process.Start(new ProcessStartInfo($"https://www.bing.com/search?q={q}") { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex); }
    }
}
