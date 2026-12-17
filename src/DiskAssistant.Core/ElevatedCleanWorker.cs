using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;

namespace DiskAssistant.Core;

public static class RegeditNavigator
{
    public static void OpenKey(RegistryHive hive, RegistryView view, string? subKey)
    {
        var hiveName = hive switch
        {
            RegistryHive.LocalMachine => "HKEY_LOCAL_MACHINE",
            RegistryHive.ClassesRoot => "HKEY_CLASSES_ROOT",
            _ => "HKEY_CURRENT_USER"
        };

        var normalizedSub = (subKey ?? "").Trim().Trim('\\');
        if (view == RegistryView.Registry32 &&
            hive == RegistryHive.LocalMachine &&
            normalizedSub.StartsWith("Software\\", StringComparison.OrdinalIgnoreCase) &&
            !normalizedSub.StartsWith("Software\\WOW6432Node\\", StringComparison.OrdinalIgnoreCase))
        {
            normalizedSub = @"Software\WOW6432Node\" + normalizedSub["Software\\".Length..];
        }

        var rootPrefix = CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "计算机"
            : "Computer";
        var fullLastKey = string.IsNullOrEmpty(normalizedSub)
            ? $@"{rootPrefix}\{hiveName}"
            : $@"{rootPrefix}\{hiveName}\{normalizedSub}";

        using (var regeditKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit", writable: true))
        {
            regeditKey?.SetValue("LastKey", fullLastKey, RegistryValueKind.String);
        }

        var regeditExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "regedit.exe");
        Process.Start(new ProcessStartInfo(regeditExe, "-m") { UseShellExecute = true });
    }
}

public sealed record ElevatedResidueTarget(
    ResidueKind Kind,
    string DisplayTitle,
    string TargetPath,
    string Reason,
    RegistryHive Hive,
    RegistryView View,
    string? RegistrySubKey,
    string? ValueName,
    long Bytes,
    int ItemCount,
    ResidueGroupKind Group,
    ResidueConfidence Confidence);

public sealed record ElevatedCleanRequest(
    InstalledApp App,
    IReadOnlyList<ElevatedResidueTarget> Items,
    string? BackupDir);

public static class ElevatedCleanWorker
{
    public static async Task<ResidueCleanupSummary> RunElevatedAsync(
        InstalledApp app,
        IReadOnlyList<UninstallResidueItem> selectedItems,
        string? backupDir = null,
        CancellationToken token = default)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new InvalidOperationException("无法定位当前程序路径，无法发起提权清理。");

        var reqDir = Path.Combine(OperationLog.DataDirectory, "elevated-requests");
        Directory.CreateDirectory(reqDir);
        var id = Guid.NewGuid().ToString("N");
        var reqPath = Path.Combine(reqDir, id + ".json");
        var resPath = reqPath + ".result.json";

        var targets = selectedItems
            .Where(i => i.IsSelected)
            .Select(i => new ElevatedResidueTarget(
                i.Kind, i.DisplayTitle, i.TargetPath, i.Reason,
                i.Hive, i.View, i.RegistrySubKey, i.ValueName,
                i.Bytes, i.ItemCount, i.Group, i.Confidence))
            .ToArray();

        var request = new ElevatedCleanRequest(app, targets, backupDir);
        File.WriteAllText(reqPath, JsonSerializer.Serialize(request));

        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            psi.ArgumentList.Add("--elevated-clean");
            psi.ArgumentList.Add(reqPath);

            Process? proc;
            try
            {
                proc = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new OperationCanceledException("已取消管理员授权，未清理需要提权的残留项。");
            }

            if (proc == null)
                throw new IOException("未能启动管理员提权清理进程。");

            using (proc)
            {
                await proc.WaitForExitAsync(token);
            }

            if (!File.Exists(resPath))
                throw new IOException("提权清理未返回结果文件，可能已被中止。");

            var summary = JsonSerializer.Deserialize<ResidueCleanupSummary>(File.ReadAllText(resPath));
            return summary ?? throw new IOException("提权清理结果格式无效。");
        }
        finally
        {
            try { if (File.Exists(reqPath)) File.Delete(reqPath); } catch { }
            try { if (File.Exists(resPath)) File.Delete(resPath); } catch { }
        }
    }

    public static int ExecuteRequestFile(string requestPath)
    {
        if (string.IsNullOrWhiteSpace(requestPath) || !File.Exists(requestPath))
            return 2;

        var resPath = requestPath + ".result.json";
        try
        {
            var req = JsonSerializer.Deserialize<ElevatedCleanRequest>(File.ReadAllText(requestPath));
            if (req == null) return 3;

            var items = req.Items.Select(t => new UninstallResidueItem(
                kind: t.Kind,
                displayTitle: t.DisplayTitle,
                targetPath: t.TargetPath,
                reason: t.Reason,
                requiresAdmin: false,
                hive: t.Hive,
                view: t.View,
                registrySubKey: t.RegistrySubKey,
                valueName: t.ValueName,
                bytes: t.Bytes,
                itemCount: t.ItemCount,
                defaultSelected: true,
                group: t.Group,
                confidence: t.Confidence)).ToArray();

            var summary = UninstallResidueScanner.Clean(req.App, items, req.BackupDir);
            var temp = resPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(summary));
            File.Move(temp, resPath, overwrite: true);
            return 0;
        }
        catch (Exception ex)
        {
            var errSummary = new ResidueCleanupSummary(0, 0, 1, [], [ex.Message]);
            try { File.WriteAllText(resPath, JsonSerializer.Serialize(errSummary)); } catch { }
            return 1;
        }
    }
}
