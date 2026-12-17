using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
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

        public InstalledApp App { get; }
        public string Name => App.Name;
        public string Publisher => App.Publisher;
        public string Version => App.Version;
        public string InstallDateText => string.IsNullOrEmpty(App.InstallDateText) ? "—" : App.InstallDateText;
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

        public string SizeText
        {
            get
            {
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
            PropertyChanged?.Invoke(this, new(nameof(SizeText)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private enum AppFilterMode { AllDesktop, Store, Large, Recent, Orphan }

    private IReadOnlyList<InstalledApp> storeApps = [];
    private IReadOnlyList<AppRowItem> desktopRows = [];
    private IReadOnlyList<AppRowItem> storeRows = [];
    private bool storeAppsLoaded;
    private bool storeAppsLoading;
    private CancellationTokenSource? appEnrichCts;
    private CancellationTokenSource? skipUninstallWaitCts;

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

        // Stream 2: background directory size measurement
        _ = Task.Run(async () =>
        {
            var semaphore = new SemaphoreSlim(4);
            var tasks = prioritized.Select(async row =>
            {
                if (token.IsCancellationRequested) return;
                if (row.App.EstimatedBytes > 0 || string.IsNullOrWhiteSpace(row.App.Location) || !Directory.Exists(row.App.Location))
                    return;

                await semaphore.WaitAsync(token);
                try
                {
                    if (token.IsCancellationRequested) return;
                    var bytes = TryLookupSizeFromDiskScan(row.App.Location)
                                ?? FolderMigrationService.ComputeDirectorySize(row.App.Location, token);

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested) row.SetMeasuredBytes(bytes);
                    });
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    semaphore.Release();
                }
            });

            try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
            await Dispatcher.InvokeAsync(UpdateAppInventorySummary);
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
        return AppFilterMode.AllDesktop;
    }

    private void FilterApps()
    {
        if (AppsGrid == null || Search == null) return;
        var mode = GetCurrentAppFilterMode();
        var query = Search.Text.Trim();

        IEnumerable<AppRowItem> source = mode == AppFilterMode.Store ? storeRows : desktopRows;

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

        var sortIndex = AppSortCombo?.SelectedIndex ?? 0;
        var ordered = sortIndex switch
        {
            0 => source.OrderByDescending(r => r.EffectiveBytes).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            1 => source.OrderByDescending(r => r.App.InstallDateText, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            _ => source.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
        };

        var result = ordered.ToArray();
        AppsGrid.ItemsSource = result;
        UpdateAppInventorySummary();
    }

    private void UpdateAppInventorySummary()
    {
        if (AppInventorySummary == null || AppsGrid == null) return;
        var shown = AppsGrid.ItemsSource as IReadOnlyList<AppRowItem> ?? [];
        var totalBytes = shown.Sum(r => r.EffectiveBytes);
        var orphanCount = desktopRows.Count(r => r.App.IsOrphaned);
        AppInventorySummary.Text = orphanCount > 0
            ? $"当前显示 {shown.Count} 款（约 {Format.Bytes(totalBytes)}）· 发现 {orphanCount} 个失效项"
            : $"当前显示 {shown.Count} 款软件 · 合计占用约 {Format.Bytes(totalBytes)}";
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
    private void OnAppSortChanged(object sender, SelectionChangedEventArgs e) => FilterApps();

    private async void OnAppFilterChanged(object sender, RoutedEventArgs e)
    {
        if (AppFilterStoreButton?.IsChecked == true && !storeAppsLoaded)
            await EnsureStoreAppsLoadedAsync();
        FilterApps();
    }

    private void OnAppSelected(object sender, SelectionChangedEventArgs e)
    {
        var app = GetSelectedInstalledApp();
        if (app == null)
        {
            UninstallButton.IsEnabled = false;
            if (ScanResidueButton != null) ScanResidueButton.IsEnabled = false;
            if (ForceUninstallButton != null) ForceUninstallButton.IsEnabled = false;
            if (QuietUninstallButton != null)
            {
                QuietUninstallButton.IsEnabled = false;
                QuietUninstallButton.Visibility = Visibility.Collapsed;
            }
            return;
        }

        var pathHint = string.IsNullOrWhiteSpace(app.Location) ? "未检测到本地目录" : app.Location;
        AppDetail.Text = app.IsOrphaned
            ? $"[失效残留项] {pathHint} — 原卸载程序已丢失，建议直接点击「强制卸载」或「仅扫残留」连根清除。"
            : $"{app.Description}  安装位置：{pathHint}";

        UninstallButton.IsEnabled = !busy;
        if (ScanResidueButton != null) ScanResidueButton.IsEnabled = !busy;
        if (ForceUninstallButton != null) ForceUninstallButton.IsEnabled = !busy;
        if (QuietUninstallButton != null)
        {
            var canQuiet = app.CanQuietUninstall && app.Kind != AppKind.StorePackage;
            QuietUninstallButton.Visibility = canQuiet ? Visibility.Visible : Visibility.Collapsed;
            QuietUninstallButton.IsEnabled = !busy && canQuiet;
        }
        if (CtxQuietUninstall != null) CtxQuietUninstall.IsEnabled = app.CanQuietUninstall;
        if (CtxOpenLocation != null) CtxOpenLocation.IsEnabled = !string.IsNullOrWhiteSpace(app.Location) && Directory.Exists(app.Location);
        if (CtxOpenRegistry != null) CtxOpenRegistry.IsEnabled = app.Kind == AppKind.Win32 && !string.IsNullOrWhiteSpace(app.RegistryPath);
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

        bool scanLeftovers = ScanLeftoversCheck?.IsChecked == true;
        var modeTitle = quiet ? "静默卸载 " + app.Name : "卸载 " + app.Name;
        var modeDesc = quiet
            ? "将使用静默参数自动完成卸载（不弹出或尽量少弹出向导窗口）。"
            : "将调用官方卸载程序并追踪全部派生子进程（自动忽略卸载后弹出的调查网页）。";

        if (!ActionDialog.Confirm(this, modeTitle,
            $"{app.Description}\n\n{modeDesc}\n卸载前请保存正在编辑的内容。" +
            (scanLeftovers ? "\n完成后将自动深度扫描十大域注册表与残留目录（删除前全量备份）。" : ""),
            quiet ? "开始静默卸载" : "确认卸载"))
            return;

        SetBusy(true, quiet ? $"正在静默卸载「{app.Name}」…" : $"正在追踪「{app.Name}」官方卸载程序…");
        cancellation.Dispose(); cancellation = new();
        skipUninstallWaitCts?.Dispose();
        skipUninstallWaitCts = new();
        if (SkipWaitButton != null) SkipWaitButton.Visibility = Visibility.Visible;

        bool verified = false;
        bool restartRequired = false;
        string summaryMessage = "";
        try
        {
            OperationLog.Write("uninstall-start", new { app.Name, app.Version, quiet });
            var result = await Task.Run(() =>
                UninstallService.RunAsync(app, cancellation.Token, quiet, skipUninstallWaitCts.Token));
            verified = result.Verified;
            restartRequired = result.RestartRequired;
            summaryMessage = result.Message;
            if (!OperationLog.TryWrite("uninstall-result", new { app.Name, result, summaryMessage }))
                summaryMessage += "\n操作记录未能写入。";
            AppDetail.Text = summaryMessage;
            await RefreshAppsAsync();
        }
        catch (OperationCanceledException)
        {
            summaryMessage = "已停止等待。若卸载程序仍在运行，请在完成后刷新列表。";
            AppDetail.Text = summaryMessage;
        }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            if (SkipWaitButton != null) SkipWaitButton.Visibility = Visibility.Collapsed;
            SetBusy(false, "卸载结束");
        }

        if (verified && scanLeftovers)
        {
            await RunResidueScanAndCleanAsync(app, fromUninstall: true, forceMode: false, baseUninstallMessage: summaryMessage);
        }
        else if (!verified && !restartRequired && !string.IsNullOrEmpty(summaryMessage) && app.Kind == AppKind.Win32)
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
        string? baseUninstallMessage = null)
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
            var msg = fromUninstall
                ? (baseUninstallMessage + "\n\n深度检查十大域未发现多余注册表或目录残留，非常干净。")
                : $"未检测到「{app.Name}」的明显独立残留项。";
            AppDetail.Text = msg;
            ActionDialog.Info(this, fromUninstall ? "卸载完成" : "扫描结果", msg);
            return;
        }

        var promptResult = UninstallLeftoversDialog.Prompt(this, app, found);
        if (promptResult == null || promptResult.SelectedItems.Count == 0)
        {
            if (fromUninstall && !string.IsNullOrEmpty(baseUninstallMessage))
                ActionDialog.Info(this, "卸载结果", baseUninstallMessage + "\n\n已保留扫描到的残留项。");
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

            RefreshUnifiedBackups();
            RefreshDrive();
            await RefreshAppsAsync();

            var detail = $"已清理 {cleanup.RegistryCleaned} 项注册表/启动项/任务残留，将 {cleanup.DirectoriesRecycled} 个残留目录或快捷方式移入回收站。" +
                         (cleanup.Skipped > 0 ? $"\n跳过 {cleanup.Skipped} 项（可能是权限不足或文件正被占用）：\n" + string.Join("\n", cleanup.Errors.Take(5)) : "") +
                         (cleanup.BackupFiles.Count > 0 ? "\n\n全部注册表修改已自动备份，可在「还原与工具」随时一键撤回。" : "");
            AppDetail.Text = detail;
            ActionDialog.Info(this, "残留清理完成", (fromUninstall ? baseUninstallMessage + "\n\n" : "") + detail);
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
