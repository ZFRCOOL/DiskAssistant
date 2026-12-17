using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DiskAssistant.Core;

public static class StoreAppService
{
    private sealed record AppxJsonItem(
        string? Name,
        string? PackageFullName,
        string? PackageFamilyName,
        string? Publisher,
        string? Version,
        string? InstallLocation);

    public static IReadOnlyList<InstalledApp> ReadStoreApps(CancellationToken token = default)
    {
        var list = new List<InstalledApp>();
        try
        {
            var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(ps)) return list;

            const string script =
                "$ProgressPreference='SilentlyContinue'; " +
                "@(Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.NonRemovable -and $_.SignatureKind -ne 'System' -and $_.InstallLocation } | " +
                "Select-Object Name,PackageFullName,PackageFamilyName,Publisher,Version,InstallLocation) | ConvertTo-Json -Compress";

            var psi = new ProcessStartInfo(ps)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);

            using var proc = Process.Start(psi);
            if (proc == null) return list;

            var outputTask = proc.StandardOutput.ReadToEndAsync(token);
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return list;
            }
            var json = outputTask.GetAwaiter().GetResult().Trim();
            if (string.IsNullOrWhiteSpace(json)) return list;

            var items = ParseAppxJson(json);
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(item.PackageFullName) || string.IsNullOrWhiteSpace(item.InstallLocation))
                    continue;
                if (!Directory.Exists(item.InstallLocation))
                    continue;

                var (displayName, publisherName, logoPath) = ReadManifestDetails(item.InstallLocation, item.PackageFullName, item.Name);
                var cleanName = string.IsNullOrWhiteSpace(displayName) ? (item.Name ?? item.PackageFullName) : displayName;
                var cleanPub = !string.IsNullOrWhiteSpace(publisherName)
                    ? publisherName
                    : ExtractCnFromPublisher(item.Publisher) ?? "Microsoft Store";

                string installDate = "";
                try
                {
                    var created = Directory.GetCreationTime(item.InstallLocation);
                    if (created.Year is >= 2012 and <= 2099)
                        installDate = created.ToString("yyyy-MM-dd");
                }
                catch (IOException) { }

                list.Add(new InstalledApp(
                    Name: cleanName,
                    Publisher: cleanPub,
                    Version: item.Version ?? "",
                    Location: item.InstallLocation,
                    Command: "",
                    RegistryPath: item.PackageFamilyName ?? item.PackageFullName,
                    Hive: RegistryHive.CurrentUser,
                    View: RegistryView.Default,
                    EstimatedBytes: 0,
                    InstallDateText: installDate,
                    DisplayIconPath: logoPath ?? "",
                    QuietCommand: "",
                    Kind: AppKind.StorePackage,
                    Installer: InstallerKind.Store,
                    IsOrphaned: false,
                    PackageFullName: item.PackageFullName,
                    IsLocationInferred: false));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }

        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task<UninstallOutcome> UninstallStoreAppAsync(InstalledApp app, CancellationToken token = default)
    {
        if (app.Kind != AppKind.StorePackage || string.IsNullOrWhiteSpace(app.PackageFullName))
            return new(false, false, "无效的商店应用包标识。");

        if (!Regex.IsMatch(app.PackageFullName, @"^[A-Za-z0-9._-]+$"))
            return new(false, false, "商店应用包名包含不支持的字符，已拒绝执行。");

        var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(ps))
            return new(false, false, "找不到 PowerShell，无法卸载商店应用。");

        var psi = new ProcessStartInfo(ps)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add($"Remove-AppxPackage -Package '{app.PackageFullName}' -ErrorAction Stop");

        using var proc = Process.Start(psi);
        if (proc == null) return new(false, false, "无法启动商店应用卸载任务。");

        var errTask = proc.StandardError.ReadToEndAsync(token);
        await proc.WaitForExitAsync(token);
        var err = (await errTask).Trim();

        if (proc.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(err) ? $"退出码 {proc.ExitCode}" : err.Split('\n')[0].Trim();
            return new(false, false, $"微软商店应用卸载失败：{reason}");
        }

        return new(true, false, $"商店应用「{app.Name}」已卸载完成。");
    }

    private static List<AppxJsonItem> ParseAppxJson(string json)
    {
        var result = new List<AppxJsonItem>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var item = JsonSerializer.Deserialize<AppxJsonItem>(el.GetRawText());
                if (item != null) result.Add(item);
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var item = JsonSerializer.Deserialize<AppxJsonItem>(doc.RootElement.GetRawText());
            if (item != null) result.Add(item);
        }
        return result;
    }

    private static (string? DisplayName, string? PublisherName, string? LogoPath) ReadManifestDetails(
        string installLocation,
        string packageFullName,
        string? fallbackName)
    {
        try
        {
            var manifestPath = Path.Combine(installLocation, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) return (fallbackName, null, null);

            var doc = XDocument.Load(manifestPath);
            var props = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties");
            var displayName = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value?.Trim();
            var publisherName = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value?.Trim();
            var logoRel = props?.Elements().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value?.Trim();

            if (!string.IsNullOrWhiteSpace(displayName) && displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = TryResolveMsResource(packageFullName, displayName, fallbackName);
                displayName = !string.IsNullOrWhiteSpace(resolved) ? resolved : fallbackName;
            }
            if (!string.IsNullOrWhiteSpace(publisherName) && publisherName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                publisherName = null;
            }

            string? logoPath = null;
            if (!string.IsNullOrWhiteSpace(logoRel))
            {
                logoPath = ResolveScaledAssetPath(installLocation, logoRel);
            }

            return (displayName, publisherName, logoPath);
        }
        catch
        {
            return (fallbackName, null, null);
        }
    }

    private static string? TryResolveMsResource(string packageFullName, string resourceUri, string? fallbackName)
    {
        var key = resourceUri["ms-resource:".Length..].TrimStart('/');
        var attempts = new[]
        {
            $"@{{{packageFullName}?{resourceUri}}}",
            $"@{{{packageFullName}?ms-resource://Resources/{key}}}",
            fallbackName != null ? $"@{{{packageFullName}?ms-resource://{fallbackName}/Resources/{key}}}" : ""
        };

        foreach (var src in attempts)
        {
            if (string.IsNullOrEmpty(src)) continue;
            var sb = new StringBuilder(512);
            if (SHLoadIndirectString(src, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                return sb.ToString();
        }
        return null;
    }

    private static string? ResolveScaledAssetPath(string installLocation, string relativeLogo)
    {
        var normalized = relativeLogo.Replace('/', '\\').TrimStart('\\');
        var direct = Path.Combine(installLocation, normalized);
        if (File.Exists(direct)) return direct;

        var dir = Path.GetDirectoryName(direct);
        var stem = Path.GetFileNameWithoutExtension(direct);
        var ext = Path.GetExtension(direct);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

        try
        {
            return Directory.EnumerateFiles(dir, $"{stem}.scale-*{ext}", SearchOption.TopDirectoryOnly)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()
                ?? Directory.EnumerateFiles(dir, $"{stem}*{ext}", SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? ExtractCnFromPublisher(string? rawPublisher)
    {
        if (string.IsNullOrWhiteSpace(rawPublisher)) return null;
        var m = Regex.Match(rawPublisher, @"CN=([^,]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim().Trim('"') : rawPublisher;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);
}
