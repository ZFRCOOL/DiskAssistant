using Microsoft.Win32;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DiskAssistant.Core;

public enum AppKind { Win32, StorePackage }
public enum InstallerKind { Unknown, Msi, InnoSetup, Nsis, Squirrel, Store }

public record InstalledApp(
    string Name,
    string Publisher,
    string Version,
    string Location,
    string Command,
    string RegistryPath,
    RegistryHive Hive,
    RegistryView View,
    long EstimatedBytes,
    string InstallDateText = "",
    string DisplayIconPath = "",
    string QuietCommand = "",
    AppKind Kind = AppKind.Win32,
    InstallerKind Installer = InstallerKind.Unknown,
    bool IsOrphaned = false,
    string PackageFullName = "",
    bool IsLocationInferred = false)
{
    public string SizeText => EstimatedBytes > 0
        ? Format.Bytes(EstimatedBytes)
        : (!string.IsNullOrWhiteSpace(Location) ? "测算中…" : "未提供");

    public string Description => KnownApps.Description(Name);

    public bool CanQuietUninstall => Kind == AppKind.StorePackage
        || !string.IsNullOrWhiteSpace(QuietCommand)
        || Installer is InstallerKind.Msi or InstallerKind.InnoSetup or InstallerKind.Nsis or InstallerKind.Squirrel;

    public string ArchitectureText => Kind == AppKind.StorePackage
        ? "商店应用"
        : View == RegistryView.Registry32 ? "32 位" : "64 位";
}
public static class KnownApps
{
    public static string Description(string name)
    {
        if (name.Contains("Python", StringComparison.OrdinalIgnoreCase)) return "Python 编程环境，部分 AI 和开发工具可能依赖它。";
        if (name.Contains("Visual C++", StringComparison.OrdinalIgnoreCase) || name.Contains(".NET", StringComparison.OrdinalIgnoreCase)) return "应用运行组件，其他软件可能依赖它，建议保留。";
        if (name.Contains("7-Zip", StringComparison.OrdinalIgnoreCase)) return "压缩和解压缩工具。";
        if (name.Contains("Notepad++", StringComparison.OrdinalIgnoreCase)) return "代码和文本编辑器。";
        if (name.Contains("Chrome", StringComparison.OrdinalIgnoreCase) || name.Contains("Edge", StringComparison.OrdinalIgnoreCase)) return "网页浏览器。";
        if (name.Contains("Ollama", StringComparison.OrdinalIgnoreCase)) return "本地 AI 模型运行工具，模型文件可能单独占用空间。";
        return "用途尚未识别，请结合软件名称和发布者确认是否需要保留。";
    }

    public static string? SettingsKey(InstalledApp app)
    {
        if (Regex.IsMatch(app.Name, @"^7-Zip \d", RegexOptions.IgnoreCase) && app.Publisher.Contains("Igor Pavlov", StringComparison.OrdinalIgnoreCase)) return @"Software\7-Zip";
        if (app.Name.Equals("Notepad++", StringComparison.OrdinalIgnoreCase) && app.Publisher.Contains("Notepad++", StringComparison.OrdinalIgnoreCase)) return @"Software\Notepad++";
        return null;
    }
}

public static class AppInventory
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    public static IReadOnlyList<InstalledApp> Read()
    {
        var apps = new List<InstalledApp>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var parent = RegistryKey.OpenBaseKey(hive, view).OpenSubKey(Uninstall);
            if (parent == null) continue;
            foreach (var name in parent.GetSubKeyNames())
            {
                try
                {
                    using var key = parent.OpenSubKey(name);
                    if (key == null || Convert.ToInt32(key.GetValue("SystemComponent", 0)) == 1) continue;
                    var display = key.GetValue("DisplayName") as string;
                    var command = key.GetValue("UninstallString") as string;
                    var quietCommand = key.GetValue("QuietUninstallString") as string ?? "";
                    if (string.IsNullOrWhiteSpace(display) || (string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(quietCommand))) continue;

                    var effectiveCmd = !string.IsNullOrWhiteSpace(command) ? command : quietCommand;
                    var rawLocation = key.GetValue("InstallLocation") as string ?? "";
                    var innoAppPath = key.GetValue("Inno Setup: App Path") as string ?? "";
                    var displayIconRaw = key.GetValue("DisplayIcon") as string ?? "";
                    var windowsInstaller = Convert.ToInt32(key.GetValue("WindowsInstaller", 0)) == 1;
                    var msiCode = AppLocationResolver.TryExtractMsiProductCode(effectiveCmd)
                        ?? AppLocationResolver.TryExtractMsiProductCode(quietCommand);

                    var (resolvedLocation, inferred) = AppLocationResolver.ResolveInstallLocation(
                        rawLocation, innoAppPath, effectiveCmd, quietCommand, displayIconRaw, msiCode, display);
                    var installer = AppLocationResolver.DetectInstallerKind(
                        effectiveCmd, quietCommand, windowsInstaller, !string.IsNullOrWhiteSpace(innoAppPath), resolvedLocation);
                    var installDate = AppLocationResolver.ResolveInstallDate(key.GetValue("InstallDate") as string, key);
                    var iconPath = AppLocationResolver.TryExtractDisplayIconPath(displayIconRaw) ?? "";
                    var isOrphaned = AppLocationResolver.CheckOrphaned(installer, effectiveCmd, resolvedLocation);

                    apps.Add(new InstalledApp(
                        Name: display.Trim(),
                        Publisher: key.GetValue("Publisher") as string ?? "未知发布者",
                        Version: key.GetValue("DisplayVersion") as string ?? "",
                        Location: resolvedLocation,
                        Command: effectiveCmd,
                        RegistryPath: Uninstall + "\\" + name,
                        Hive: hive,
                        View: view,
                        EstimatedBytes: Math.Max(0, Convert.ToInt64(key.GetValue("EstimatedSize", 0))) * 1024,
                        InstallDateText: installDate,
                        DisplayIconPath: iconPath,
                        QuietCommand: quietCommand,
                        Kind: AppKind.Win32,
                        Installer: installer,
                        IsOrphaned: isOrphaned,
                        PackageFullName: "",
                        IsLocationInferred: inferred));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException) { }
            }
        }
        return apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

public record UninstallOutcome(
    bool Verified,
    bool RestartRequired,
    string Message,
    bool SkippedByUser = false,
    bool RegistryEntryStillPresent = false);
public static class UninstallService
{
    private static readonly string[] BlockedShellHosts =
        ["cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "rundll32.exe", "reg.exe"];

    public static (string Program, string Arguments) ParseCommand(string command) =>
        ParseCommand(command, File.Exists);

    internal static (string Program, string Arguments) ParseCommand(string command, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new InvalidOperationException("卸载命令为空");

        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end <= 1) throw new InvalidOperationException("卸载命令格式不完整");
            return Validate(text[1..end], text[(end + 1)..].Trim(), fileExists);
        }

        // Handle unquoted msiexec(.exe)
        var msiMatch = Regex.Match(text, @"^(msiexec(?:\.exe)?)(?:\s+(.*))?$", RegexOptions.IgnoreCase);
        if (msiMatch.Success)
            return Validate(msiMatch.Groups[1].Value, msiMatch.Groups[2].Value, fileExists);

        // Try longest existing .exe prefix to handle unquoted paths containing spaces
        var matches = Regex.Matches(text, @"\.exe(?=\s|$)", RegexOptions.IgnoreCase);
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var endIdx = matches[i].Index + 4;
            var candidate = text[..endIdx].Trim();
            if (Path.IsPathFullyQualified(candidate) && !candidate.StartsWith(@"\\") && fileExists(candidate))
                return Validate(candidate, text[endIdx..].Trim(), fileExists);
        }

        var fallback = Regex.Match(text, @"^(.*?\.exe)(?:\s+(.*))?$", RegexOptions.IgnoreCase);
        if (!fallback.Success) throw new InvalidOperationException("无法识别此软件的官方卸载程序");
        return Validate(fallback.Groups[1].Value, fallback.Groups[2].Value, fileExists);
    }

    private static (string, string) Validate(string program, string arguments, Func<string, bool> fileExists)
    {
        if (program.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) || program.Equals("msiexec", StringComparison.OrdinalIgnoreCase))
            program = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        if (!Path.IsPathFullyQualified(program) || program.StartsWith(@"\\") || !fileExists(program))
            throw new InvalidOperationException("卸载程序位置无效，可使用「强制卸载」或 Windows 设置处理该应用");
        if (BlockedShellHosts.Contains(Path.GetFileName(program), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("该卸载命令属于脚本宿主，可使用「强制卸载」或 Windows 设置处理");
        return (program, arguments);
    }

    public static (string Program, string Arguments) BuildLaunchSpec(InstalledApp app, bool quiet) =>
        BuildLaunchSpec(app, quiet, File.Exists);

    internal static (string Program, string Arguments) BuildLaunchSpec(InstalledApp app, bool quiet, Func<string, bool> fileExists)
    {
        if (quiet && !string.IsNullOrWhiteSpace(app.QuietCommand))
        {
            try
            {
                var quietSpec = ParseCommand(app.QuietCommand, fileExists);
                return NormalizeMsiArguments(quietSpec.Program, quietSpec.Arguments, quiet: true);
            }
            catch (InvalidOperationException) { }
        }

        var (program, arguments) = ParseCommand(app.Command, fileExists);
        if (Path.GetFileName(program).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
            return NormalizeMsiArguments(program, arguments, quiet);

        if (quiet)
        {
            arguments = app.Installer switch
            {
                InstallerKind.InnoSetup when !arguments.Contains("/VERYSILENT", StringComparison.OrdinalIgnoreCase) =>
                    $"{arguments} /VERYSILENT /SUPPRESSMSGBOXES /NORESTART".Trim(),
                InstallerKind.Nsis when !Regex.IsMatch(arguments, @"(?:^|\s)/S(?:\s|$)") =>
                    $"{arguments} /S".Trim(),
                InstallerKind.Squirrel when !Regex.IsMatch(arguments, @"(?:^|\s)(?:-s|--silent)(?:\s|$)", RegexOptions.IgnoreCase) =>
                    $"{arguments} -s".Trim(),
                _ => arguments
            };
        }

        return (program, arguments);
    }

    private static (string Program, string Arguments) NormalizeMsiArguments(string program, string arguments, bool quiet)
    {
        if (!Path.GetFileName(program).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
            return (program, arguments);

        var guidMatch = Regex.Match(arguments, @"(?:/[IX]|/Uninstall)\s*[:=]?\s*(\{[0-9A-F-]{36}\})", RegexOptions.IgnoreCase);
        var productCode = guidMatch.Success
            ? guidMatch.Groups[1].Value
            : AppLocationResolver.TryExtractMsiProductCode(arguments);

        if (string.IsNullOrWhiteSpace(productCode))
            throw new InvalidOperationException("此 MSI 卸载参数缺少产品代码，可使用「强制卸载」或 Windows 设置处理");

        var args = quiet
            ? $"/x {productCode} /qn /norestart"
            : $"/x {productCode} /passive /norestart";
        return (program, args);
    }

    public static async Task<UninstallOutcome> RunAsync(
        InstalledApp app,
        CancellationToken token = default,
        bool quiet = false,
        CancellationToken skipWaitToken = default)
    {
        if (app.Kind == AppKind.StorePackage)
            return await StoreAppService.UninstallStoreAppAsync(app, token);

        var current = AppInventory.Read().FirstOrDefault(a =>
            a.RegistryPath == app.RegistryPath && a.View == app.View && a.Hive == app.Hive);
        if (current == null || current.Command != app.Command)
            return new(false, false, "软件状态已改变，请刷新列表");

        string program, arguments;
        try
        {
            (program, arguments) = BuildLaunchSpec(app, quiet);
        }
        catch (InvalidOperationException ex)
        {
            return new(false, false, ex.Message);
        }

        var isAdmin = IsProcessAdmin();
        var needsRunAs = !isAdmin && app.Hive == RegistryHive.LocalMachine;
        var hadLocationDir = !string.IsNullOrWhiteSpace(app.Location) && Directory.Exists(app.Location);
        var psi = needsRunAs
            ? new ProcessStartInfo(program, arguments) { UseShellExecute = true, Verb = "runas" }
            : new ProcessStartInfo(program, arguments) { UseShellExecute = false };

        using var process = Process.Start(psi);
        if (process == null) return new(false, false, "未能启动官方卸载程序");

        var waitResult = await ProcessTreeWaiter.WaitForUninstallCompletionAsync(process, app, needsRunAs, token, skipWaitToken);
        if (waitResult.ExitCode is 3010 or 1641)
            return new(false, true, "卸载程序要求重启，重启后请再次检查");

        if (waitResult.ExitCode != 0 && !waitResult.SkippedByUser)
            return new(false, false, $"卸载未完成或已取消，退出码 {waitResult.ExitCode}");

        var remains = AppInventory.Read().Any(a =>
            a.RegistryPath == app.RegistryPath && a.Hive == app.Hive && a.View == app.View);
        var exeRemains = !string.IsNullOrWhiteSpace(app.Location) && Directory.Exists(app.Location) &&
                         Directory.EnumerateFiles(app.Location, "*.exe", SearchOption.TopDirectoryOnly).Any();

        if (waitResult.SkippedByUser)
        {
            return new(
                true,
                false,
                remains
                    ? "已结束等待，检测到官方卸载登记项仍在，将立即深度扫描注册表与残留目录。"
                    : "已结束等待，将立即深度扫描注册表与文件残留。",
                SkippedByUser: true,
                RegistryEntryStillPresent: remains);
        }

        if (!remains && !exeRemains)
            return new(true, false, waitResult.ExemptedBrowserLeftover
                ? "卸载已完成（已忽略卸载程序弹出的浏览器页面），应用注册项与主程序已移除。"
                : "卸载已完成，应用注册项与主程序已移除。");

        if (!remains && exeRemains)
            return new(true, false, "应用卸载登记项已移除，安装目录仍残留部分可执行文件，建议在后续窗口中彻底清理。");

        if (remains && hadLocationDir && !Directory.Exists(app.Location))
        {
            return new(
                true,
                false,
                "应用安装目录已移除，但仍残留卸载登记项，即将弹出残留清理窗口。",
                RegistryEntryStillPresent: true);
        }

        return new(false, false, waitResult.TimedOut
            ? "等待官方向导超时，若向导已完成请刷新，或尝试「强制卸载」。"
            : "尚未确认卸载完成，官方向导可能仍在运行或已取消。请完成向导后刷新，或使用「强制卸载」。");
    }

    private static bool IsProcessAdmin()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}
