using System.ComponentModel;

namespace DiskAssistant.Core;

public enum EnvGuardStatus
{
    AlreadyOnOtherDrive,
    Unset,
    PointsToSystemDrive
}

public record EnvGuardRule(
    string Id,
    string Category,
    string VariableName,
    string DisplayName,
    string DefaultCNote,
    string TargetSubFolder,
    string Note);

public record DriveHealthInfo(
    string Root,
    string Label,
    long FreeBytes,
    long TotalBytes,
    double UsedPercent,
    bool IsHighLoad,
    string SummaryText);

public record EnvApplyResult(int Applied, int Skipped, IReadOnlyList<string> Details);

public sealed class EnvGuardItem : INotifyPropertyChanged
{
    private bool isSelected;

    public EnvGuardItem(
        EnvGuardRule rule,
        EnvGuardStatus status,
        string? currentValue,
        string plannedTargetPath,
        bool isDetectedLocally = true)
    {
        Rule = rule;
        Status = status;
        CurrentValue = currentValue;
        PlannedTargetPath = plannedTargetPath;
        IsDetectedLocally = isDetectedLocally;
        CanSelect = status != EnvGuardStatus.AlreadyOnOtherDrive;
        isSelected = CanSelect;
    }

    public EnvGuardRule Rule { get; }
    public EnvGuardStatus Status { get; }
    public string? CurrentValue { get; }
    public string PlannedTargetPath { get; }
    public bool IsDetectedLocally { get; }
    public bool CanSelect { get; }
    public string VariableName => Rule.VariableName;
    public string Category => Rule.Category;
    public string DisplayName => Rule.DisplayName;
    public string Note => Rule.Note;
    public string StatusText => Status switch
    {
        EnvGuardStatus.AlreadyOnOtherDrive => "已改道（保留原配置）",
        EnvGuardStatus.PointsToSystemDrive => "仍指向 C 盘",
        _ => "默认落 C 盘"
    };
    public string TargetOrCurrentText => Status == EnvGuardStatus.AlreadyOnOtherDrive
        ? CurrentValue ?? ""
        : "→ " + PlannedTargetPath;

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            var next = CanSelect && value;
            if (isSelected == next) return;
            isSelected = next;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class EnvGuardService
{
    private readonly Func<string, string?> getUserEnv;
    private readonly Action<string, string?> setUserEnv;
    private readonly Func<EnvGuardRule, bool> toolDetector;
    private readonly string systemDriveRoot;

    public static IReadOnlyList<EnvGuardRule> Rules { get; } =
    [
        new("hf-home", "AI 模型", "HF_HOME", "HuggingFace 模型与数据集缓存", @"%USERPROFILE%\.cache\huggingface", @"env\huggingface", "控制 transformers / huggingface_hub 默认下载目录。"),
        new("modelscope-cache", "AI 模型", "MODELSCOPE_CACHE", "魔搭 ModelScope 模型缓存", @"%USERPROFILE%\.cache\modelscope", @"env\modelscope", "控制阿里魔搭模型库下载缓存目录。"),
        new("ollama-models", "AI 模型", "OLLAMA_MODELS", "Ollama 本地大模型权重", @"%USERPROFILE%\.ollama\models", @"env\ollama-models", "控制 Ollama 拉取的 GGUF 大模型存放路径。"),
        new("torch-home", "AI 模型", "TORCH_HOME", "PyTorch 预训练权重缓存", @"%USERPROFILE%\.cache\torch", @"env\torch", "控制 torch.hub 等预训练模型权重下载位置。"),
        new("pip-cache", "开发包缓存", "PIP_CACHE_DIR", "Python pip 下载缓存", @"%LOCALAPPDATA%\pip\Cache", @"env\pip-cache", "控制 pip install 下载的 wheel 与源码包缓存目录。"),
        new("npm-cache", "开发包缓存", "NPM_CONFIG_CACHE", "Node.js npm 下载缓存", @"%LOCALAPPDATA%\npm-cache", @"env\npm-cache", "控制 npm 下载与打包缓存目录。"),
        new("nuget-packages", "开发包缓存", "NUGET_PACKAGES", ".NET NuGet 全局包缓存", @"%USERPROFILE%\.nuget\packages", @"env\nuget-packages", "控制 .NET / Visual Studio 恢复的 NuGet 包存放路径。"),
        new("cargo-home", "开发工具", "CARGO_HOME", "Rust Cargo 依赖与索引", @"%USERPROFILE%\.cargo", @"env\cargo", "控制 Rust crates 依赖源码与缓存目录。"),
        new("rustup-home", "开发工具", "RUSTUP_HOME", "Rustup 工具链目录", @"%USERPROFILE%\.rustup", @"env\rustup", "控制 Rust 编译器工具链下载安装位置。"),
        new("playwright-browsers", "开发工具", "PLAYWRIGHT_BROWSERS_PATH", "Playwright 浏览器内核", @"%LOCALAPPDATA%\ms-playwright", @"env\playwright", "控制 Playwright 下载的 Chromium 等测试浏览器内核位置。"),
        new("conda-pkgs", "开发包缓存", "CONDA_PKGS_DIRS", "Conda 包下载缓存", @"%USERPROFILE%\.conda\pkgs", @"env\conda-pkgs", "控制 Anaconda / Miniconda 解压前的安装包缓存位置。")
    ];

    public EnvGuardService(
        Func<string, string?>? getUserEnv = null,
        Action<string, string?>? setUserEnv = null,
        string? systemDriveRoot = null,
        Func<EnvGuardRule, bool>? toolDetector = null)
    {
        this.getUserEnv = getUserEnv ?? (name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User));
        this.setUserEnv = setUserEnv ?? ((name, value) => Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User));
        this.systemDriveRoot = NormalizeRoot(systemDriveRoot ?? Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        this.toolDetector = toolDetector ?? DefaultDetectTool;
    }

    public IReadOnlyList<DriveHealthInfo> InspectTargetDrives()
    {
        var drives = new List<DriveHealthInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                var root = NormalizeRoot(drive.Name);
                if (root.Equals(systemDriveRoot, StringComparison.OrdinalIgnoreCase)) continue;
                var free = drive.AvailableFreeSpace;
                var total = drive.TotalSize;
                var usedPct = total > 0 ? 100d * (total - free) / total : 0;
                var highLoad = free < 50L * 1024 * 1024 * 1024 || usedPct >= 90.0;
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel;
                var summary = $"{root.TrimEnd('\\')} ({label}) · 可用 {Format.Bytes(free)} / {Format.Bytes(total)}（已用 {usedPct:F1}%）" +
                    (highLoad ? " [剩余偏紧]" : "");
                drives.Add(new(root, label, free, total, usedPct, highLoad, summary));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return drives.OrderByDescending(d => d.FreeBytes).ToArray();
    }

    public IReadOnlyList<EnvGuardItem> InspectAll(string guardRoot)
    {
        var normalizedGuard = string.IsNullOrWhiteSpace(guardRoot) ? "" : Path.GetFullPath(guardRoot);
        var items = new List<EnvGuardItem>(Rules.Count);
        foreach (var rule in Rules)
        {
            var current = getUserEnv(rule.VariableName);
            var status = ClassifyValue(current);
            var planned = string.IsNullOrEmpty(normalizedGuard) ? rule.TargetSubFolder : Path.Combine(normalizedGuard, rule.TargetSubFolder);
            var detected = status == EnvGuardStatus.AlreadyOnOtherDrive ||
                !string.IsNullOrWhiteSpace(current) ||
                toolDetector(rule);
            items.Add(new(rule, status, current, planned, detected));
        }
        return items;
    }

    public EnvApplyResult Apply(IEnumerable<EnvGuardItem> items, string guardRoot, RecoveryStore store)
    {
        if (string.IsNullOrWhiteSpace(guardRoot) || !Path.IsPathFullyQualified(guardRoot) || guardRoot.StartsWith(@"\\"))
            throw new ArgumentException("外置总目录必须是有效的本地绝对路径。", nameof(guardRoot));

        var normalizedGuard = Path.GetFullPath(guardRoot);
        var targetRoot = NormalizeRoot(Path.GetPathRoot(normalizedGuard)!);
        if (targetRoot.Equals(systemDriveRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能将外置总目录设在系统盘，请选择其他非系统盘。");

        int applied = 0, skipped = 0;
        var details = new List<string>();
        foreach (var item in items)
        {
            if (!item.IsSelected || !item.CanSelect) continue;
            var latest = getUserEnv(item.Rule.VariableName);
            if (ClassifyValue(latest) == EnvGuardStatus.AlreadyOnOtherDrive)
            {
                skipped++;
                details.Add($"{item.Rule.VariableName} 已在外置盘（{latest}），已自动保留。");
                continue;
            }
            var destination = Path.Combine(normalizedGuard, item.Rule.TargetSubFolder);
            Directory.CreateDirectory(destination);
            var record = new EnvBackupRecord(
                DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + item.Rule.Id,
                DateTimeOffset.UtcNow,
                item.Rule.VariableName,
                item.Rule.DisplayName,
                latest,
                destination);
            store.SaveEnvBackup(record);
            setUserEnv(item.Rule.VariableName, destination);
            applied++;
            details.Add($"{item.Rule.VariableName} → {destination}");
        }
        return new(applied, skipped, details);
    }

    public void Rollback(EnvBackupRecord record, RecoveryStore store)
    {
        setUserEnv(record.VariableName, record.PreviousValue);
        store.RemoveEnvBackup(record.Id);
    }

    private EnvGuardStatus ClassifyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return EnvGuardStatus.Unset;
        var firstEntry = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(firstEntry)) return EnvGuardStatus.Unset;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(firstEntry);
            if (!Path.IsPathFullyQualified(expanded)) return EnvGuardStatus.PointsToSystemDrive;
            var root = NormalizeRoot(Path.GetPathRoot(expanded)!);
            return root.Equals(systemDriveRoot, StringComparison.OrdinalIgnoreCase)
                ? EnvGuardStatus.PointsToSystemDrive
                : EnvGuardStatus.AlreadyOnOtherDrive;
        }
        catch (ArgumentException)
        {
            return EnvGuardStatus.PointsToSystemDrive;
        }
    }

    private static bool DefaultDetectTool(EnvGuardRule rule)
    {
        var expandedDefault = Environment.ExpandEnvironmentVariables(rule.DefaultCNote);
        if (Directory.Exists(expandedDefault)) return true;

        string[] commands = rule.Id switch
        {
            "hf-home" => ["huggingface-cli.exe", "hf.exe"],
            "modelscope-cache" => ["modelscope.exe"],
            "ollama-models" => ["ollama.exe"],
            "torch-home" => ["torchrun.exe"],
            "pip-cache" => ["pip.exe", "pip3.exe", "python.exe"],
            "npm-cache" => ["npm.cmd", "node.exe"],
            "nuget-packages" => ["dotnet.exe"],
            "cargo-home" => ["cargo.exe"],
            "rustup-home" => ["rustup.exe"],
            "playwright-browsers" => ["playwright.cmd", "playwright.exe"],
            "conda-pkgs" => ["conda.exe"],
            _ => []
        };
        if (commands.Length == 0) return false;
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in dirs)
        {
            foreach (var cmd in commands)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, cmd))) return true;
                }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
            }
        }
        return false;
    }

    private static string NormalizeRoot(string root)
    {
        var trimmed = root.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 2 && trimmed[1] == ':'
            ? trimmed + Path.DirectorySeparatorChar
            : Path.GetPathRoot(Path.GetFullPath(root)) ?? root;
    }
}
