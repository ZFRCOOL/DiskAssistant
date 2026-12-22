using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public sealed record LeftoverPromptResult(IReadOnlyList<UninstallResidueItem> SelectedItems, bool NeedsElevation);

public partial class UninstallLeftoversDialog : Window
{
    private readonly IReadOnlyList<UninstallResidueItem> items;

    private UninstallLeftoversDialog(Window owner, InstalledApp app, IReadOnlyList<UninstallResidueItem> items)
    {
        InitializeComponent();
        Owner = owner;
        this.items = items;
        Title = $"清理 {app.Name} 残留";
        TitleText.Text = $"发现「{app.Name}」的注册表与残留项";

        var highCount = items.Count(i => i.Confidence == ResidueConfidence.High);
        var medCount = items.Count - highCount;
        var fileItems = items.Where(i => i.Kind is ResidueKind.Directory or ResidueKind.ShortcutFile).ToArray();
        var fileBytes = fileItems.Sum(d => d.Bytes);

        SubtitleText.Text = medCount > 0
            ? $"高确定性 {highCount} 项、疑似关联 {medCount} 项 · 涉及残留文件 {Format.Bytes(fileBytes)}"
            : $"共扫描到 {highCount} 项高确定性残留 · 涉及残留文件 {Format.Bytes(fileBytes)}";

        foreach (var item in items)
            item.PropertyChanged += OnItemPropertyChanged;

        var view = CollectionViewSource.GetDefaultView(items);
        view.GroupDescriptions.Clear();
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(UninstallResidueItem.GroupTitle)));
        ResidueGrid.ItemsSource = view;
        UpdateSummaryState();
        Loaded += (_, _) =>
        {
            Topmost = true;
            Activate();
            Focus();
            Topmost = false;
        };
    }

    public static LeftoverPromptResult? Prompt(Window owner, InstalledApp app, IReadOnlyList<UninstallResidueItem> items)
    {
        if (items.Count == 0) return null;
        if (owner.WindowState == WindowState.Minimized)
            owner.WindowState = WindowState.Normal;
        owner.Activate();
        var dialog = new UninstallLeftoversDialog(owner, app, items);
        if (dialog.ShowDialog() != true) return null;
        var selected = items.Where(i => i.IsSelected).ToArray();
        if (selected.Length == 0) return null;
        return new LeftoverPromptResult(selected, selected.Any(i => i.RequiresAdmin));
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UninstallResidueItem.IsSelected))
            UpdateSummaryState();
    }

    private void UpdateSummaryState()
    {
        var selected = items.Where(i => i.IsSelected).ToArray();
        var count = selected.Length;
        var needsElevation = selected.Any(i => i.RequiresAdmin);
        var selectedBytes = selected.Where(i => i.Kind is ResidueKind.Directory or ResidueKind.ShortcutFile).Sum(i => i.Bytes);

        ConfirmCleanButton.IsEnabled = count > 0;
        ConfirmCleanButton.Content = count == 0
            ? "请先勾选要清理的项"
            : needsElevation
                ? $"提权并清理选中 {count} 项残留"
                : $"清理选中 {count} 项残留";

        SelectionHintText.Text = count == 0
            ? "未选中任何项"
            : needsElevation
                ? $"已选 {count} 项（含系统区，点击将单次 UAC 提权执行）"
                : selectedBytes > 0
                    ? $"已选 {count} 项 · 可释放约 {Format.Bytes(selectedBytes)}"
                    : $"已选 {count} 项";
    }

    private void OnSelectHighConfidence(object sender, RoutedEventArgs e)
    {
        foreach (var item in items)
            item.IsSelected = item.Confidence == ResidueConfidence.High;
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in items)
            item.IsSelected = true;
    }

    private void OnSelectNone(object sender, RoutedEventArgs e)
    {
        foreach (var item in items)
            item.IsSelected = false;
    }

    private void OnConfirmClean(object sender, RoutedEventArgs e) => DialogResult = true;

    private UninstallResidueItem? SelectedItem => ResidueGrid.SelectedItem as UninstallResidueItem;

    private void OnGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = SelectedItem;
        if (item == null)
        {
            e.Handled = true;
            return;
        }
        bool isReg = item.Kind is ResidueKind.RegistryKey or ResidueKind.RegistryRunValue or ResidueKind.RegistryValue;
        CtxLocateRegedit.IsEnabled = isReg && !string.IsNullOrWhiteSpace(item.RegistrySubKey);
        CtxLocateFolder.IsEnabled = !isReg && (Directory.Exists(item.TargetPath) || File.Exists(item.TargetPath));
    }

    private void OnLocateRegedit(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null || string.IsNullOrWhiteSpace(item.RegistrySubKey)) return;
        try { RegeditNavigator.OpenKey(item.Hive, item.View, item.RegistrySubKey); }
        catch (Exception ex) { ActionDialog.Info(this, "无法定位注册表", ex.Message); }
    }

    private void OnLocateFolder(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        try
        {
            if (Directory.Exists(item.TargetPath))
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { item.TargetPath }, UseShellExecute = true });
            else if (File.Exists(item.TargetPath))
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { $"/select,\"{item.TargetPath}\"" }, UseShellExecute = true });
        }
        catch (Exception ex) { ActionDialog.Info(this, "无法打开目录", ex.Message); }
    }

    private void OnCopyTargetPath(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        try { Clipboard.SetText(item.TargetPath); } catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var item in items)
            item.PropertyChanged -= OnItemPropertyChanged;
        base.OnClosed(e);
    }
}
