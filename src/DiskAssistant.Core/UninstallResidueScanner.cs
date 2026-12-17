using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DiskAssistant.Core;

public enum ResidueKind
{
    RegistryKey,
    RegistryRunValue,
    RegistryValue,
    Directory,
    ShortcutFile,
    ScheduledTask
}

public enum ResidueGroupKind
{
    FilesAndShortcuts,
    RegistryConfigAndAssoc,
    StartupAndSystemTraces
}

public enum ResidueConfidence
{
    High,
    Medium
}

public sealed class UninstallResidueItem : INotifyPropertyChanged
{
    private bool isSelected;

    public UninstallResidueItem(
        ResidueKind kind,
        string displayTitle,
        string targetPath,
        string reason,
        bool requiresAdmin = false,
        RegistryHive hive = RegistryHive.CurrentUser,
        RegistryView view = RegistryView.Default,
        string? registrySubKey = null,
        string? valueName = null,
        long bytes = 0,
        int itemCount = 0,
        bool defaultSelected = true,
        ResidueGroupKind? group = null,
        ResidueConfidence confidence = ResidueConfidence.High)
    {
        Kind = kind;
        DisplayTitle = displayTitle;
        TargetPath = targetPath;
        Reason = reason;
        RequiresAdmin = requiresAdmin;
        Hive = hive;
        View = view;
        RegistrySubKey = registrySubKey;
        ValueName = valueName;
        Bytes = bytes;
        ItemCount = itemCount;
        Confidence = confidence;
        Group = group ?? InferGroup(kind);
        isSelected = defaultSelected;
    }

    public ResidueKind Kind { get; }
    public ResidueGroupKind Group { get; }
    public ResidueConfidence Confidence { get; }
    public string DisplayTitle { get; }
    public string TargetPath { get; }
    public string Reason { get; }
    public bool RequiresAdmin { get; }
    public RegistryHive Hive { get; }
    public RegistryView View { get; }
    public string? RegistrySubKey { get; }
    public string? ValueName { get; }
    public long Bytes { get; }
    public int ItemCount { get; }

    public string GroupTitle => Group switch
    {
        ResidueGroupKind.FilesAndShortcuts => "文件、目录与快捷方式",
        ResidueGroupKind.RegistryConfigAndAssoc => "注册表配置与文件关联",
        _ => "启动项、计划任务与系统痕迹"
    };

    public string ConfidenceLabel => Confidence == ResidueConfidence.High ? "高确定性" : "疑似关联";
    public string ConfidenceBadgeKind => Confidence == ResidueConfidence.High ? "safe" : "warn";

    public string TypeLabel => Kind switch
    {
        ResidueKind.RegistryKey => "注册表键",
        ResidueKind.RegistryRunValue => "启动项",
        ResidueKind.RegistryValue => "系统痕迹",
        ResidueKind.ShortcutFile => "快捷方式",
        ResidueKind.ScheduledTask => "计划任务",
        _ => "文件夹"
    };

    public string BadgeKind => Kind switch
    {
        ResidueKind.RegistryKey => "info",
        ResidueKind.RegistryRunValue => "warn",
        ResidueKind.RegistryValue => "info",
        ResidueKind.ScheduledTask => "warn",
        _ => "safe"
    };

    public string SizeOrCountText => Kind switch
    {
        ResidueKind.Directory => Bytes > 0 ? Format.Bytes(Bytes) : "空目录",
        ResidueKind.ShortcutFile => Bytes > 0 ? Format.Bytes(Bytes) : "快捷方式",
        ResidueKind.ScheduledTask => RequiresAdmin ? "任务（需管理员）" : "计划任务",
        ResidueKind.RegistryRunValue => RequiresAdmin ? "1 项（需管理员）" : "1 个启动值",
        ResidueKind.RegistryValue => RequiresAdmin ? "1 项（需管理员）" : "1 个痕迹值",
        _ => RequiresAdmin ? $"{Math.Max(1, ItemCount)} 项（需管理员）" : $"共 {Math.Max(1, ItemCount)} 个键值"
    };

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isSelected == value) return;
            isSelected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static ResidueGroupKind InferGroup(ResidueKind kind) => kind switch
    {
        ResidueKind.Directory or ResidueKind.ShortcutFile => ResidueGroupKind.FilesAndShortcuts,
        ResidueKind.RegistryKey => ResidueGroupKind.RegistryConfigAndAssoc,
        _ => ResidueGroupKind.StartupAndSystemTraces
    };
}

public record ResidueCleanupSummary(
    int RegistryCleaned,
    int DirectoriesRecycled,
    int Skipped,
    IReadOnlyList<string> BackupFiles,
    IReadOnlyList<string> Errors);

public sealed record UninstallScanEnvironment(
    IReadOnlyList<string>? SoftwareRoots = null,
    IReadOnlyList<string>? RunRoots = null,
    IReadOnlyList<string>? DirectoryRoots = null,
    bool? IsAdminOverride = null,
    IReadOnlyList<string>? ClassesRoots = null,
    IReadOnlyList<string>? TraceValueRoots = null,
    string? FirewallRoot = null,
    string? InstallerFoldersRoot = null,
    IReadOnlyList<string>? ShortcutRoots = null,
    string? UserProfileRoot = null,
    string? TasksDirectory = null,
    bool ForceMode = false);

public static class UninstallResidueScanner
{
    private static readonly HashSet<string> GenericTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "google", "tencent", "adobe", "nvidia", "intel", "amd",
        "python", "java", "oracle", "visual", "runtime", "redistributable", "dotnet", ".net",
        "common", "shared", "app", "apps", "application", "setup", "install", "installer",
        "uninstall", "update", "updater", "helper", "service", "services", "driver", "drivers",
        "client", "tool", "tools", "utility", "utilities", "data", "files", "program", "programs",
        "bin", "core", "sdk", "framework", "system", "local", "roaming", "desktop", "studio",
        "edition", "professional", "enterprise", "community", "standard", "home", "pro", "free",
        "software", "unknown", "未知发布者"
    };

    private static readonly string[] DefaultTraceRoots =
    [
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache",
        @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store",
        @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers",
        @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs"
    ];

    private const string DefaultFirewallRoot =
        @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    private const string DefaultInstallerFoldersRoot =
        @"Software\Microsoft\Windows\CurrentVersion\Installer\Folders";

    public static IReadOnlyList<string> ExtractAppTokens(InstalledApp app)
    {
        var tokens = new List<string>();
        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var cleaned = raw.Trim();
            if (cleaned.Length < 3 || GenericTokens.Contains(cleaned)) return;
            if (!tokens.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                tokens.Add(cleaned);
        }

        var nameBase = Regex.Replace(app.Name ?? "", @"\s*[\(\[（【][^)\]）】]*[\)\]）】]", " ").Trim();
        nameBase = Regex.Replace(nameBase, @"\s+v?\d+(?:\.\d+)+(?:[-.\w]*)?$", "", RegexOptions.IgnoreCase).Trim();
        nameBase = Regex.Replace(nameBase, @"\s+(?:64-bit|32-bit|x64|x86|amd64)$", "", RegexOptions.IgnoreCase).Trim();
        TryAdd(app.Name);
        TryAdd(nameBase);
        if (nameBase.Contains(' '))
            TryAdd(nameBase.Replace(" ", ""));

        if (!string.IsNullOrWhiteSpace(app.Location))
        {
            try
            {
                var fullLoc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app.Location));
                var leaf = Path.GetFileName(fullLoc);
                TryAdd(leaf);
            }
            catch (ArgumentException) { }
        }

        return tokens;
    }

    public static string? ExtractPublisherToken(string? publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return null;
        var clean = Regex.Replace(publisher.Trim(), @",?\s*(?:Inc\.?|Corp\.?|Corporation|Ltd\.?|Limited|Co\.?,?\s*Ltd\.?|LLC|GmbH)\s*$", "", RegexOptions.IgnoreCase).Trim();
        if (clean.Length < 3 || GenericTokens.Contains(clean)) return null;
        return clean;
    }

    public static IReadOnlyList<UninstallResidueItem> Scan(
        InstalledApp app,
        IReadOnlyList<InstalledApp>? remainingApps = null,
        CancellationToken token = default,
        UninstallScanEnvironment? env = null)
    {
        bool liveMode = env == null;
        bool forceMode = env?.ForceMode ?? false;
        var isAdmin = env?.IsAdminOverride ?? IsProcessAdmin();

        var items = new List<UninstallResidueItem>();
        var seenRegistry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var otherApps = (remainingApps ?? AppInventory.Read())
            .Where(a => !(a.Name.Equals(app.Name, StringComparison.OrdinalIgnoreCase) &&
                          a.RegistryPath.Equals(app.RegistryPath, StringComparison.OrdinalIgnoreCase) &&
                          a.Hive == app.Hive &&
                          a.View == app.View))
            .ToArray();

        var tokens = ExtractAppTokens(app);
        var publisherToken = ExtractPublisherToken(app.Publisher);
        var otherTokens = otherApps.SelectMany(ExtractAppTokens).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var otherPublishers = otherApps
            .Select(a => ExtractPublisherToken(a.Publisher))
            .Where(p => !string.IsNullOrEmpty(p))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var normalizedInstallLoc = NormalizePath(app.Location);

        var hives = liveMode
            ? new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine }
            : [RegistryHive.CurrentUser];
        var views = liveMode
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
            : [RegistryView.Registry64];

        // Domain 1: Known settings key & own Uninstall registry entry (when stale, orphaned, or forceMode)
        var knownKey = KnownApps.SettingsKey(app);
        if (!string.IsNullOrEmpty(knownKey) && !otherApps.Any(o => KnownApps.SettingsKey(o) == knownKey))
        {
            TryAddRegistryKey(items, seenRegistry, RegistryHive.CurrentUser, app.View == 0 ? RegistryView.Registry64 : app.View,
                knownKey, "软件专属设置键", isAdmin, ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
        }

        if (app.Kind == AppKind.Win32 && !string.IsNullOrWhiteSpace(app.RegistryPath) &&
            (forceMode || app.IsOrphaned || (!string.IsNullOrWhiteSpace(normalizedInstallLoc) && !Directory.Exists(normalizedInstallLoc))))
        {
            var uninstallView = app.View == 0 ? RegistryView.Registry64 : app.View;
            TryAddRegistryKey(items, seenRegistry, app.Hive, uninstallView, app.RegistryPath,
                forceMode ? "软件卸载登记项（强制卸载移除）" : "失效的软件卸载登记项",
                isAdmin, ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
        }

        // Domain 2: Software\<Token>, Software\<Publisher>\<Token>, and empty publisher parent key
        if (liveMode || env?.SoftwareRoots != null)
        {
            var softwareRoots = env?.SoftwareRoots ?? ["Software"];
            ScanSoftwareKeys(items, seenRegistry, hives, views, softwareRoots, tokens, otherTokens, publisherToken, otherPublishers, isAdmin, token);
        }

        // Domain 3: Software\Classes (ProgIDs, Shell context menu verbs, CLSID servers anchored to install location)
        if (liveMode || env?.ClassesRoots != null)
        {
            var classesRoots = env?.ClassesRoots ?? [@"Software\Classes"];
            if (!string.IsNullOrEmpty(normalizedInstallLoc))
            {
                ScanClassesResidues(items, seenRegistry, hives, views, classesRoots, normalizedInstallLoc, tokens, otherTokens, isAdmin, token);
            }
        }

        // Domain 4: Startup Run / RunOnce / StartupApproved\Run + Startup folder .lnk
        if ((liveMode || env?.RunRoots != null) && !string.IsNullOrEmpty(normalizedInstallLoc))
        {
            var runRoots = env?.RunRoots ??
            [
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\RunOnce",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
            ];
            ScanRunAndStartupValues(items, seenRegistry, hives, views, runRoots, normalizedInstallLoc, tokens, otherTokens, isAdmin, token);
        }

        // Domain 5: Explorer / Compat traces (MuiCache, AppCompatFlags, SharedDLLs) & Installer\Folders
        if ((liveMode || env?.TraceValueRoots != null) && !string.IsNullOrEmpty(normalizedInstallLoc))
        {
            var traceRoots = env?.TraceValueRoots ?? DefaultTraceRoots;
            ScanPathAnchoredTraceValues(items, seenRegistry, hives, views, traceRoots, normalizedInstallLoc, isAdmin, token);
        }

        if ((liveMode || env?.InstallerFoldersRoot != null) && !string.IsNullOrEmpty(normalizedInstallLoc))
        {
            var instRoot = env?.InstallerFoldersRoot ?? DefaultInstallerFoldersRoot;
            var instHives = liveMode ? new[] { RegistryHive.LocalMachine } : hives;
            ScanPathAnchoredTraceValues(items, seenRegistry, instHives, views, [instRoot], normalizedInstallLoc, isAdmin, token, "Windows Installer 目录登记残留");
        }

        // Domain 6: FirewallRules single values referencing app.Location
        if ((liveMode || env?.FirewallRoot != null) && !string.IsNullOrEmpty(normalizedInstallLoc))
        {
            var fwRoot = env?.FirewallRoot ?? DefaultFirewallRoot;
            var fwHive = liveMode ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            ScanFirewallRules(items, seenRegistry, fwHive, fwRoot, normalizedInstallLoc, isAdmin, token);
        }

        // Domain 7: Windows Scheduled Tasks referencing app.Location
        if ((liveMode || env?.TasksDirectory != null) && !string.IsNullOrEmpty(normalizedInstallLoc))
        {
            var tasksDir = env?.TasksDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
            ScanScheduledTasks(items, seenFiles, tasksDir, normalizedInstallLoc, isAdmin, token);
        }

        // Domain 8: Desktop, Start Menu & Startup folder .lnk/.url shortcuts pointing to app.Location
        if ((liveMode || env?.ShortcutRoots != null) && !string.IsNullOrEmpty(normalizedInstallLoc))
        {
            var shortcutRoots = env?.ShortcutRoots ?? GetDefaultShortcutRoots();
            ScanShortcutFiles(items, seenFiles, seenDirs, shortcutRoots, normalizedInstallLoc, tokens, otherApps, isAdmin, token);
        }

        // Domain 9: InstallLocation + AppData/LocalAppData/LocalLow/ProgramData (plus Store Packages folder)
        if (liveMode || env?.DirectoryRoots != null)
        {
            ScanStandardDirectories(items, seenDirs, app, otherApps, tokens, otherTokens, publisherToken, env?.DirectoryRoots, isAdmin, token);
        }

        // Domain 10: UserProfile dot-folders (%USERPROFILE%\.<token>) and fuzzy derivative folders (Medium confidence)
        if (liveMode || env?.UserProfileRoot != null)
        {
            var profileRoot = env?.UserProfileRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localAppRoot = env?.DirectoryRoots?.FirstOrDefault() ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            ScanMediumConfidenceDirectories(items, seenDirs, app, otherApps, tokens, otherTokens, profileRoot, localAppRoot, token);
        }

        return items;
    }

    private static void ScanSoftwareKeys(
        List<UninstallResidueItem> items,
        HashSet<string> seenRegistry,
        RegistryHive[] hives,
        RegistryView[] views,
        IReadOnlyList<string> softwareRoots,
        IReadOnlyList<string> tokens,
        HashSet<string> otherTokens,
        string? publisherToken,
        HashSet<string> otherPublishers,
        bool isAdmin,
        CancellationToken token)
    {
        foreach (var hiveKind in hives)
        foreach (var view in views)
        foreach (var swRoot in softwareRoots)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hiveKind, view);
                using var parent = baseKey.OpenSubKey(swRoot);
                if (parent == null) continue;
                var subNames = parent.GetSubKeyNames();

                foreach (var sub in subNames)
                {
                    if (tokens.Contains(sub, StringComparer.OrdinalIgnoreCase) && !otherTokens.Contains(sub))
                    {
                        var fullSubKey = swRoot + "\\" + sub;
                        if (RegistryBackup.IsSafeTargetKey(fullSubKey, null))
                        {
                            TryAddRegistryKey(items, seenRegistry, hiveKind, view, fullSubKey,
                                $"匹配软件名称「{sub}」的注册表残留", isAdmin,
                                ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
                        }
                    }
                }

                if (publisherToken != null)
                {
                    var matchedPub = subNames.FirstOrDefault(s => s.Equals(publisherToken, StringComparison.OrdinalIgnoreCase));
                    if (matchedPub != null)
                    {
                        using var pubKey = parent.OpenSubKey(matchedPub);
                        if (pubKey != null)
                        {
                            var pubChildren = pubKey.GetSubKeyNames();
                            int matchedChildren = 0;
                            foreach (var child in pubChildren)
                            {
                                if (tokens.Contains(child, StringComparer.OrdinalIgnoreCase) && !otherTokens.Contains(child))
                                {
                                    matchedChildren++;
                                    var fullSubKey = swRoot + "\\" + matchedPub + "\\" + child;
                                    if (RegistryBackup.IsSafeTargetKey(fullSubKey, null))
                                    {
                                        TryAddRegistryKey(items, seenRegistry, hiveKind, view, fullSubKey,
                                            $"匹配厂商「{matchedPub}」下软件注册表残留", isAdmin,
                                            ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
                                    }
                                }
                            }

                            // Check if publisher parent becomes empty and no other remaining app shares this publisher
                            if (matchedChildren > 0 &&
                                pubChildren.Length == matchedChildren &&
                                pubKey.ValueCount == 0 &&
                                !otherPublishers.Contains(matchedPub))
                            {
                                var pubFullKey = swRoot + "\\" + matchedPub;
                                if (RegistryBackup.IsSafeTargetKey(pubFullKey, null))
                                {
                                    TryAddRegistryKey(items, seenRegistry, hiveKind, view, pubFullKey,
                                        $"厂商「{matchedPub}」已无其他关联子项（空壳父键，按需勾选）", isAdmin,
                                        ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.Medium);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private static void ScanClassesResidues(
        List<UninstallResidueItem> items,
        HashSet<string> seenRegistry,
        RegistryHive[] hives,
        RegistryView[] views,
        IReadOnlyList<string> classesRoots,
        string installLoc,
        IReadOnlyList<string> tokens,
        HashSet<string> otherTokens,
        bool isAdmin,
        CancellationToken token)
    {
        var contextMenuShellParents = new[] { @"*\shell", @"Directory\shell", @"Directory\Background\shell", @"Folder\shell" };

        foreach (var hiveKind in hives)
        foreach (var view in views)
        foreach (var clsRoot in classesRoots)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hiveKind, view);
                using var clsKey = baseKey.OpenSubKey(clsRoot);
                if (clsKey == null) continue;

                // A. Shell context menu verbs (*\shell\<Verb>, Directory\shell\<Verb>, etc.)
                foreach (var shellRel in contextMenuShellParents)
                {
                    token.ThrowIfCancellationRequested();
                    using var shellParent = clsKey.OpenSubKey(shellRel);
                    if (shellParent == null) continue;
                    foreach (var verb in shellParent.GetSubKeyNames())
                    {
                        using var verbKey = shellParent.OpenSubKey(verb);
                        if (verbKey == null) continue;
                        if (RegistrySubtreePointsToInstallDir(verbKey, installLoc))
                        {
                            var fullSubKey = $@"{clsRoot}\{shellRel}\{verb}";
                            if (RegistryBackup.IsSafeTargetKey(fullSubKey, null))
                            {
                                TryAddRegistryKey(items, seenRegistry, hiveKind, view, fullSubKey,
                                    $"右键菜单扩展「{verb}」命令指向已卸载软件目录", isAdmin,
                                    ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
                            }
                        }
                    }
                }

                // B. ProgIDs and custom URL protocols matching app tokens or pointing into installLoc
                foreach (var name in clsKey.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    if (name.StartsWith('.')) continue;

                    bool tokenMatch = tokens.Any(t => name.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                                                      name.StartsWith(t + ".", StringComparison.OrdinalIgnoreCase))
                                      && !otherTokens.Any(ot => name.Equals(ot, StringComparison.OrdinalIgnoreCase) ||
                                                                name.StartsWith(ot + ".", StringComparison.OrdinalIgnoreCase));

                    // Only open key if token looks related or has shell\open\command to avoid scanning 5000+ unrelated ProgIDs blindly
                    if (!tokenMatch) continue;

                    var fullSubKey = $@"{clsRoot}\{name}";
                    if (!RegistryBackup.IsSafeTargetKey(fullSubKey, null)) continue;

                    using var progKey = clsKey.OpenSubKey(name);
                    if (progKey == null) continue;

                    if (RegistrySubtreePointsToInstallDir(progKey, installLoc) || progKey.GetValue("URL Protocol") != null)
                    {
                        TryAddRegistryKey(items, seenRegistry, hiveKind, view, fullSubKey,
                            $"文件关联 / 协议定义「{name}」指向软件目录", isAdmin,
                            ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
                    }
                }

                // C. CLSID\{GUID} COM servers (InprocServer32 / LocalServer32) pointing to installLoc
                using var clsidRoot = clsKey.OpenSubKey("CLSID");
                if (clsidRoot != null)
                {
                    foreach (var guidName in clsidRoot.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        if (!guidName.StartsWith('{') || !guidName.EndsWith('}')) continue;
                        using var guidKey = clsidRoot.OpenSubKey(guidName);
                        if (guidKey == null) continue;

                        if (ClsidPointsToInstallDir(guidKey, installLoc))
                        {
                            var fullClsid = $@"{clsRoot}\CLSID\{guidName}";
                            if (RegistryBackup.IsSafeTargetKey(fullClsid, null))
                            {
                                TryAddRegistryKey(items, seenRegistry, hiveKind, view, fullClsid,
                                    $"COM 组件 / 外壳扩展 {guidName} DLL/EXE 指向已卸载目录", isAdmin,
                                    ResidueGroupKind.RegistryConfigAndAssoc, ResidueConfidence.High);
                            }
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private static void ScanRunAndStartupValues(
        List<UninstallResidueItem> items,
        HashSet<string> seenRegistry,
        RegistryHive[] hives,
        RegistryView[] views,
        IReadOnlyList<string> runRoots,
        string installLoc,
        IReadOnlyList<string> tokens,
        HashSet<string> otherTokens,
        bool isAdmin,
        CancellationToken token)
    {
        foreach (var hiveKind in hives)
        foreach (var view in views)
        foreach (var runPath in runRoots)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hiveKind, view);
                using var runKey = baseKey.OpenSubKey(runPath);
                if (runKey == null) continue;
                bool isStartupApproved = runPath.EndsWith("StartupApproved\\Run", StringComparison.OrdinalIgnoreCase);

                foreach (var valName in runKey.GetValueNames())
                {
                    if (string.IsNullOrEmpty(valName)) continue;
                    bool matched = false;
                    if (isStartupApproved)
                    {
                        matched = tokens.Contains(valName, StringComparer.OrdinalIgnoreCase) && !otherTokens.Contains(valName);
                    }
                    else
                    {
                        var cmd = runKey.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        if (!string.IsNullOrWhiteSpace(cmd))
                            matched = CommandPointsIntoInstallDir(cmd, installLoc);
                    }

                    if (!matched) continue;

                    var needsAdmin = hiveKind == RegistryHive.LocalMachine && !isAdmin;
                    var id = $"{hiveKind}|{view}|{runPath}|{valName}";
                    if (seenRegistry.Add(id))
                    {
                        var displayHive = hiveKind == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        items.Add(new(
                            ResidueKind.RegistryRunValue,
                            $"开机启动残留：{valName}",
                            $@"{displayHive}\{runPath} [{valName}]",
                            "指向已卸载软件安装路径，清理前自动备份。",
                            requiresAdmin: needsAdmin,
                            hive: hiveKind,
                            view: view,
                            registrySubKey: runPath,
                            valueName: valName,
                            itemCount: 1,
                            defaultSelected: true,
                            group: ResidueGroupKind.StartupAndSystemTraces,
                            confidence: ResidueConfidence.High));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private static void ScanPathAnchoredTraceValues(
        List<UninstallResidueItem> items,
        HashSet<string> seenRegistry,
        RegistryHive[] hives,
        RegistryView[] views,
        IReadOnlyList<string> traceRoots,
        string installLoc,
        bool isAdmin,
        CancellationToken token,
        string customReason = "系统兼容性/缓存记录中指向已卸载安装目录")
    {
        foreach (var hiveKind in hives)
        foreach (var view in views)
        foreach (var tracePath in traceRoots)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hiveKind, view);
                using var key = baseKey.OpenSubKey(tracePath);
                if (key == null) continue;

                foreach (var valName in key.GetValueNames())
                {
                    if (string.IsNullOrEmpty(valName)) continue;
                    // MuiCache, AppCompatFlags, SharedDLLs, Installer\Folders store file/dir path directly as valueName
                    var valNameCandidate = Regex.Replace(valName, @"\.(FriendlyAppName|ApplicationCompany)$", "", RegexOptions.IgnoreCase);
                    bool hit = PathReferencesInstallDir(valNameCandidate, installLoc);
                    if (!hit && key.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string strVal)
                        hit = PathReferencesInstallDir(strVal, installLoc);

                    if (!hit) continue;
                    if (!RegistryBackup.IsSafeTargetKey(tracePath, valName)) continue;

                    var needsAdmin = hiveKind == RegistryHive.LocalMachine && !isAdmin;
                    var id = $"{hiveKind}|{view}|{tracePath}|{valName}";
                    if (seenRegistry.Add(id))
                    {
                        var displayHive = hiveKind == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        var shortName = Path.GetFileName(valNameCandidate);
                        items.Add(new(
                            ResidueKind.RegistryValue,
                            $"系统痕迹：{(string.IsNullOrEmpty(shortName) ? valName : shortName)}",
                            $@"{displayHive}\{tracePath} [{valName}]",
                            customReason + " · 清理前自动备份。",
                            requiresAdmin: needsAdmin,
                            hive: hiveKind,
                            view: view,
                            registrySubKey: tracePath,
                            valueName: valName,
                            itemCount: 1,
                            defaultSelected: true,
                            group: ResidueGroupKind.StartupAndSystemTraces,
                            confidence: ResidueConfidence.High));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private static void ScanFirewallRules(
        List<UninstallResidueItem> items,
        HashSet<string> seenRegistry,
        RegistryHive hiveKind,
        string firewallPath,
        string installLoc,
        bool isAdmin,
        CancellationToken token)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hiveKind, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(firewallPath);
            if (key == null) return;

            foreach (var valName in key.GetValueNames())
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(valName)) continue;
                var ruleVal = key.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (string.IsNullOrWhiteSpace(ruleVal)) continue;

                var m = Regex.Match(ruleVal, @"\|App=([^|]+)", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                var appExe = Environment.ExpandEnvironmentVariables(m.Groups[1].Value.Trim());
                if (!PathReferencesInstallDir(appExe, installLoc)) continue;
                if (!RegistryBackup.IsSafeTargetKey(firewallPath, valName)) continue;

                var needsAdmin = hiveKind == RegistryHive.LocalMachine && !isAdmin;
                var id = $"{hiveKind}|Registry64|{firewallPath}|{valName}";
                if (seenRegistry.Add(id))
                {
                    var ruleNameMatch = Regex.Match(ruleVal, @"\|Name=([^|]+)", RegexOptions.IgnoreCase);
                    var ruleTitle = ruleNameMatch.Success ? ruleNameMatch.Groups[1].Value : valName;
                    var displayHive = hiveKind == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                    items.Add(new(
                        ResidueKind.RegistryValue,
                        $"防火墙规则：{ruleTitle}",
                        $@"{displayHive}\{firewallPath} [{valName}]",
                        $"关联可执行文件位于已卸载目录（{Path.GetFileName(appExe)}）· 清理前自动备份。",
                        requiresAdmin: needsAdmin,
                        hive: hiveKind,
                        view: RegistryView.Registry64,
                        registrySubKey: firewallPath,
                        valueName: valName,
                        itemCount: 1,
                        defaultSelected: true,
                        group: ResidueGroupKind.StartupAndSystemTraces,
                        confidence: ResidueConfidence.High));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static void ScanScheduledTasks(
        List<UninstallResidueItem> items,
        HashSet<string> seenFiles,
        string tasksRoot,
        string installLoc,
        bool isAdmin,
        CancellationToken token)
    {
        if (!Directory.Exists(tasksRoot)) return;
        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tasksRoot));
        var pending = new Stack<string>();
        pending.Push(normRoot);

        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (current.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(sub).Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
                        continue;
                    pending.Push(sub);
                }

                foreach (var file in Directory.EnumerateFiles(current))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var doc = XDocument.Load(file);
                        var commands = doc.Descendants().Where(e => e.Name.LocalName == "Command").Select(e => e.Value);
                        if (commands.Any(c => CommandPointsIntoInstallDir(c, installLoc)))
                        {
                            var full = Path.GetFullPath(file);
                            if (!seenFiles.Add(full)) continue;
                            var relTaskName = "\\" + Path.GetRelativePath(normRoot, full);
                            items.Add(new(
                                ResidueKind.ScheduledTask,
                                $"计划任务：{Path.GetFileName(full)}",
                                full,
                                $"任务执行路径指向已卸载软件目录（任务名 {relTaskName}）· 清理前备份 XML。",
                                requiresAdmin: !isAdmin,
                                valueName: relTaskName,
                                itemCount: 1,
                                defaultSelected: true,
                                group: ResidueGroupKind.StartupAndSystemTraces,
                                confidence: ResidueConfidence.High));
                        }
                    }
                    catch { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void ScanShortcutFiles(
        List<UninstallResidueItem> items,
        HashSet<string> seenFiles,
        HashSet<string> seenDirs,
        IReadOnlyList<string> shortcutRoots,
        string installLoc,
        IReadOnlyList<string> tokens,
        IReadOnlyList<InstalledApp> otherApps,
        bool isAdmin,
        CancellationToken token)
    {
        var commonPrefix = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        var commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        foreach (var root in shortcutRoots.Where(Directory.Exists))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                bool rootNeedsAdmin = !isAdmin &&
                    ((!string.IsNullOrEmpty(commonPrefix) && AtOrUnder(root, commonPrefix)) ||
                     (!string.IsNullOrEmpty(commonDesktop) && AtOrUnder(root, commonDesktop)));

                foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var target = ShortcutLinkParser.TryResolveTargetPath(file);
                    if (string.IsNullOrWhiteSpace(target)) continue;

                    if (PathReferencesInstallDir(target, installLoc))
                    {
                        var fullFile = Path.GetFullPath(file);
                        if (!seenFiles.Add(fullFile)) continue;
                        var len = 0L;
                        try { len = new FileInfo(fullFile).Length; } catch { }

                        items.Add(new(
                            ResidueKind.ShortcutFile,
                            Path.GetFileName(fullFile),
                            fullFile,
                            "快捷方式目标指向已卸载软件目录 · 将安全移入回收站。",
                            requiresAdmin: rootNeedsAdmin,
                            bytes: len,
                            defaultSelected: true,
                            group: ResidueGroupKind.FilesAndShortcuts,
                            confidence: ResidueConfidence.High));
                    }
                }

                // Also check dedicated Start Menu Programs\<Token> folder if all shortcuts inside belong to app or it's empty
                foreach (var subDir in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
                {
                    var leaf = Path.GetFileName(subDir);
                    if (!tokens.Contains(leaf, StringComparer.OrdinalIgnoreCase)) continue;
                    var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(subDir));
                    if (!seenDirs.Add(fullDir)) continue;
                    var check = SafetyGuard.CanCleanUninstallDirectory(fullDir, installLoc, otherApps);
                    if (!check.Allowed) continue;

                    var bytes = FolderMigrationService.ComputeDirectorySize(fullDir, token);
                    items.Add(new(
                        ResidueKind.Directory,
                        $"开始菜单文件夹：{leaf}",
                        fullDir,
                        "软件专属快捷方式目录残留 · 将安全移入回收站。",
                        requiresAdmin: rootNeedsAdmin,
                        bytes: bytes,
                        defaultSelected: true,
                        group: ResidueGroupKind.FilesAndShortcuts,
                        confidence: ResidueConfidence.High));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void ScanStandardDirectories(
        List<UninstallResidueItem> items,
        HashSet<string> seenDirs,
        InstalledApp app,
        IReadOnlyList<InstalledApp> otherApps,
        IReadOnlyList<string> tokens,
        HashSet<string> otherTokens,
        string? publisherToken,
        IReadOnlyList<string>? overrideDirectoryRoots,
        bool isAdmin,
        CancellationToken token)
    {
        var candidateDirs = new List<(string Path, string Reason)>();
        if (!string.IsNullOrWhiteSpace(app.Location) && app.Kind != AppKind.StorePackage)
            candidateDirs.Add((app.Location, "原软件安装目录残留"));

        if (app.Kind == AppKind.StorePackage && !string.IsNullOrWhiteSpace(app.RegistryPath))
        {
            var pkgData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", app.RegistryPath);
            if (Directory.Exists(pkgData))
                candidateDirs.Add((pkgData, "微软商店应用沙箱数据目录"));
        }

        var localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
        var appDataRoots = overrideDirectoryRoots ??
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            localLow,
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        ];

        foreach (var root in appDataRoots.Where(Directory.Exists))
        {
            token.ThrowIfCancellationRequested();
            foreach (var tok in tokens)
            {
                if (otherTokens.Contains(tok)) continue;
                var direct = Path.Combine(root, tok);
                if (Directory.Exists(direct))
                    candidateDirs.Add((direct, $"应用配置与数据目录残留（{tok}）"));

                if (publisherToken != null)
                {
                    var underPub = Path.Combine(root, publisherToken, tok);
                    if (Directory.Exists(underPub))
                        candidateDirs.Add((underPub, $"厂商子目录下应用数据残留（{publisherToken}\\{tok}）"));
                }
            }
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        foreach (var (dir, reason) in candidateDirs)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                if (!seenDirs.Add(full)) continue;
                var check = SafetyGuard.CanCleanUninstallDirectory(full, app.Location, otherApps);
                if (!check.Allowed) continue;

                bool needsAdmin = !isAdmin && (AtOrUnder(full, pf) || AtOrUnder(full, pf86) || AtOrUnder(full, programData));
                var bytes = FolderMigrationService.ComputeDirectorySize(full, token);
                items.Add(new(
                    ResidueKind.Directory,
                    Path.GetFileName(full),
                    full,
                    reason + " · 将安全移入 Windows 回收站。",
                    requiresAdmin: needsAdmin,
                    bytes: bytes,
                    defaultSelected: true,
                    group: ResidueGroupKind.FilesAndShortcuts,
                    confidence: ResidueConfidence.High));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    private static void ScanMediumConfidenceDirectories(
        List<UninstallResidueItem> items,
        HashSet<string> seenDirs,
        InstalledApp app,
        IReadOnlyList<InstalledApp> otherApps,
        IReadOnlyList<string> tokens,
        HashSet<string> otherTokens,
        string userProfileRoot,
        string localAppDataRoot,
        CancellationToken token)
    {
        var candidates = new List<(string Path, string Reason)>();

        if (Directory.Exists(userProfileRoot))
        {
            foreach (var tok in tokens)
            {
                if (otherTokens.Contains(tok)) continue;
                var dotDir = Path.Combine(userProfileRoot, "." + tok.ToLowerInvariant());
                if (Directory.Exists(dotDir))
                    candidates.Add((dotDir, $"用户主目录隐藏配置（.{tok.ToLowerInvariant()}）· 可能含个人设置，请按需勾选"));
            }
        }

        if (Directory.Exists(localAppDataRoot))
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(localAppDataRoot))
                {
                    var name = Path.GetFileName(sub);
                    foreach (var tok in tokens)
                    {
                        if (otherTokens.Contains(tok)) continue;
                        if (name.Equals(tok + "-updater", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(tok + "Updater", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(tok + "Cache", StringComparison.OrdinalIgnoreCase))
                        {
                            candidates.Add((sub, $"疑似衍生更新/缓存目录（{name}）· 请按需勾选"));
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        foreach (var (dir, reason) in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                if (!seenDirs.Add(full)) continue;
                var check = SafetyGuard.CanCleanUninstallDirectory(full, app.Location, otherApps);
                if (!check.Allowed) continue;
                var bytes = FolderMigrationService.ComputeDirectorySize(full, token);
                items.Add(new(
                    ResidueKind.Directory,
                    Path.GetFileName(full),
                    full,
                    reason,
                    requiresAdmin: false,
                    bytes: bytes,
                    defaultSelected: false,
                    group: ResidueGroupKind.FilesAndShortcuts,
                    confidence: ResidueConfidence.Medium));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    public static ResidueCleanupSummary Clean(
        InstalledApp app,
        IEnumerable<UninstallResidueItem> selectedItems,
        string? backupDir = null)
    {
        int regCleaned = 0, dirRecycled = 0, skipped = 0;
        var backups = new List<string>();
        var errors = new List<string>();

        foreach (var item in selectedItems.Where(i => i.IsSelected))
        {
            try
            {
                switch (item.Kind)
                {
                    case ResidueKind.RegistryKey when !string.IsNullOrWhiteSpace(item.RegistrySubKey):
                        var keyBak = RegistryBackup.BackupAndDeleteKey(app.Name, item.Hive, item.View, item.RegistrySubKey, backupDir);
                        if (keyBak != null)
                        {
                            regCleaned++;
                            backups.Add(keyBak);
                        }
                        break;

                    case ResidueKind.RegistryRunValue or ResidueKind.RegistryValue
                        when !string.IsNullOrWhiteSpace(item.RegistrySubKey) && !string.IsNullOrWhiteSpace(item.ValueName):
                        var valBak = RegistryBackup.BackupAndDeleteValue(app.Name, item.Hive, item.View, item.RegistrySubKey, item.ValueName, backupDir);
                        if (valBak != null)
                        {
                            regCleaned++;
                            backups.Add(valBak);
                        }
                        break;

                    case ResidueKind.Directory:
                        var check = SafetyGuard.CanCleanUninstallDirectory(item.TargetPath, app.Location);
                        if (!check.Allowed) throw new InvalidOperationException(check.Reason);
                        RecycleBinService.MoveToRecycleBin(item.TargetPath);
                        OperationLog.TryWrite("uninstall-residue-recycled", new { app.Name, item.TargetPath, item.Bytes });
                        dirRecycled++;
                        break;

                    case ResidueKind.ShortcutFile:
                        var ext = Path.GetExtension(item.TargetPath);
                        if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("仅允许清理 .lnk 或 .url 快捷方式文件。");
                        RecycleBinService.MoveToRecycleBin(item.TargetPath);
                        OperationLog.TryWrite("uninstall-shortcut-recycled", new { app.Name, item.TargetPath });
                        dirRecycled++;
                        break;

                    case ResidueKind.ScheduledTask:
                        var taskName = item.ValueName ?? "";
                        if (string.IsNullOrWhiteSpace(taskName) || !File.Exists(item.TargetPath))
                            throw new InvalidOperationException("计划任务不存在或标识无效。");
                        var bakDir = backupDir ?? Path.Combine(OperationLog.DataDirectory, "backups", "tasks");
                        Directory.CreateDirectory(bakDir);
                        var taskBak = Path.Combine(bakDir, Guid.NewGuid().ToString("N") + ".task.xml");
                        File.Copy(item.TargetPath, taskBak, overwrite: true);
                        DeleteScheduledTask(taskName);
                        OperationLog.TryWrite("uninstall-task-removed", new { app.Name, taskName, taskBak });
                        backups.Add(taskBak);
                        regCleaned++;
                        break;
                }
            }
            catch (Exception ex)
            {
                skipped++;
                errors.Add($"{item.DisplayTitle} — {ex.Message}");
            }
        }

        return new(regCleaned, dirRecycled, skipped, backups, errors);
    }

    private static void DeleteScheduledTask(string taskName)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("/Delete");
        psi.ArgumentList.Add("/TN");
        psi.ArgumentList.Add(taskName);
        psi.ArgumentList.Add("/F");

        using var proc = Process.Start(psi) ?? throw new IOException("无法启动 schtasks.exe");
        var err = proc.StandardError.ReadToEnd();
        proc.WaitForExit(8000);
        if (proc.ExitCode != 0)
            throw new IOException(string.IsNullOrWhiteSpace(err) ? $"schtasks 退出码 {proc.ExitCode}" : err.Trim());
    }

    private static IReadOnlyList<string> GetDefaultShortcutRoots() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)
    ];

    private static bool RegistrySubtreePointsToInstallDir(RegistryKey key, string installLoc)
    {
        foreach (var valName in key.GetValueNames())
        {
            if (key.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string s &&
                (PathReferencesInstallDir(s, installLoc) || CommandPointsIntoInstallDir(s, installLoc)))
                return true;
        }
        foreach (var sub in key.GetSubKeyNames().Take(8))
        {
            try
            {
                using var child = key.OpenSubKey(sub);
                if (child != null && RegistrySubtreePointsToInstallDir(child, installLoc))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static bool ClsidPointsToInstallDir(RegistryKey clsidKey, string installLoc)
    {
        foreach (var serverName in new[] { "InprocServer32", "LocalServer32", "DefaultIcon" })
        {
            try
            {
                using var serverKey = clsidKey.OpenSubKey(serverName);
                if (serverKey == null) continue;
                if (serverKey.GetValue("") is string val &&
                    (PathReferencesInstallDir(val, installLoc) || CommandPointsIntoInstallDir(val, installLoc)))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static bool PathReferencesInstallDir(string rawPath, string installLoc)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(installLoc)) return false;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            var comma = expanded.LastIndexOf(',');
            if (comma > 2 && int.TryParse(expanded[(comma + 1)..].Trim(), out _))
                expanded = expanded[..comma].Trim();
            if (!Path.IsPathFullyQualified(expanded)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            return full.Equals(installLoc, StringComparison.OrdinalIgnoreCase) ||
                   full.StartsWith(installLoc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool CommandPointsIntoInstallDir(string command, string installLoc)
    {
        if (string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(installLoc)) return false;
        var exe = AppLocationResolver.TryExtractExecutablePath(command);
        if (exe != null && PathReferencesInstallDir(exe, installLoc)) return true;
        return PathReferencesInstallDir(command, installLoc);
    }

    private static void TryAddRegistryKey(
        List<UninstallResidueItem> items,
        HashSet<string> seen,
        RegistryHive hiveKind,
        RegistryView view,
        string subKeyPath,
        string reason,
        bool isAdmin,
        ResidueGroupKind group,
        ResidueConfidence confidence)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hiveKind, view);
            using var key = baseKey.OpenSubKey(subKeyPath);
            if (key == null) return;

            var id = $"{hiveKind}|{view}|{subKeyPath}";
            if (!seen.Add(id)) return;

            var count = CountRegistryEntries(key, 200);
            var needsAdmin = hiveKind == RegistryHive.LocalMachine && !isAdmin;
            var hiveLabel = hiveKind == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
            var viewSuffix = view == RegistryView.Registry32 ? " (32位)" : "";

            items.Add(new(
                ResidueKind.RegistryKey,
                Path.GetFileName(subKeyPath) + viewSuffix,
                $@"{hiveLabel}\{subKeyPath}",
                reason + " · 删除前自动备份，可还原。",
                requiresAdmin: needsAdmin,
                hive: hiveKind,
                view: view,
                registrySubKey: subKeyPath,
                itemCount: count,
                defaultSelected: confidence == ResidueConfidence.High,
                group: group,
                confidence: confidence));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static int CountRegistryEntries(RegistryKey key, int cap)
    {
        int total = key.ValueCount;
        if (total >= cap) return cap;
        foreach (var subName in key.GetSubKeyNames())
        {
            total++;
            if (total >= cap) return cap;
            try
            {
                using var sub = key.OpenSubKey(subName);
                if (sub != null) total += CountRegistryEntries(sub, cap - total);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            if (total >= cap) return cap;
        }
        return total;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"'))); }
        catch { return null; }
    }

    private static bool AtOrUnder(string path, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        return path.Equals(norm, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(norm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProcessAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
