using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace DiskAssistant.Core;

public sealed class CacheService
{
    public static bool IsRunning(string process)
    {
        var processes = Process.GetProcessesByName(process);
        foreach (var item in processes) item.Dispose();
        return processes.Length > 0;
    }

    public static IEnumerable<CacheRule> Discover()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var part in new[] { "http-v2", "http", "wheels" })
        {
            var pip = Path.Combine(local, "pip", "Cache", part);
            if (Directory.Exists(pip)) yield return new("pip-" + part, "Python 安装下载缓存", pip, "python", "之后安装 Python 包时可能需要重新下载。已安装的 Python 包保持可用。") { SkipWholeRuleIfRunning = false };
        }
        var dumps = Path.Combine(local, "CrashDumps");
        if (Directory.Exists(dumps)) yield return new("crash-dumps", "应用崩溃诊断残留", dumps, "DiskAssistant-no-process", "清理超过 7 天的 .dmp 诊断文件，之后无法用这些文件分析当时的崩溃。", "*.dmp", 7) { SkipWholeRuleIfRunning = false };
        foreach (var browser in new[] { ("Microsoft\\Edge", "Edge", "msedge"), ("Google\\Chrome", "Chrome", "chrome") })
        {
            var userData = Path.Combine(local, browser.Item1, "User Data");
            if (!Directory.Exists(userData)) continue;
            string[] profiles;
            try { profiles = Directory.GetDirectories(userData); } catch (UnauthorizedAccessException) { continue; }
            foreach (var profile in profiles.Where(p => Path.GetFileName(p) == "Default" || Path.GetFileName(p).StartsWith("Profile ", StringComparison.Ordinal)))
                foreach (var cache in new[] { "Cache\\Cache_Data", "Code Cache", "GPUCache" })
                {
                    var root = Path.Combine(profile, cache);
                    if (Directory.Exists(root)) yield return new CacheRule(browser.Item3 + root, browser.Item2 + " 网页缓存", root, browser.Item3,
                        "下次访问网页时会重新下载缓存，首次加载可能稍慢。保留密码、登录信息和历史记录。");
                }
        }
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var nvidiaDxCache = Path.Combine(local, "NVIDIA", "DXCache");
        if (Directory.Exists(nvidiaDxCache))
            yield return new("nvidia-dxcache", "NVIDIA 着色器缓存", nvidiaDxCache, "DiskAssistant-no-process",
                "清理 DirectX 着色器编译缓存。下次运行游戏或图形应用时会按需重新编译，使用中的文件会自动跳过。") { SkipWholeRuleIfRunning = false };
        var nvidiaOta = Path.Combine(programData, "NVIDIA Corporation", "NVIDIA App", "UpdateFramework", "ota-artifacts");
        if (Directory.Exists(nvidiaOta))
            yield return new("nvidia-ota", "NVIDIA 驱动更新残留", nvidiaOta, "DiskAssistant-no-process",
                "清理 NVIDIA App 已下载的旧版驱动与应用更新安装包。不影响当前已安装的显卡驱动。") { SkipWholeRuleIfRunning = false };
        var userTemp = Path.Combine(local, "Temp");
        if (Directory.Exists(userTemp))
            yield return new("user-temp", "用户临时文件缓存", userTemp, "DiskAssistant-no-process",
                "清理超过 1 天的用户临时文件与安装解压残留。正在占用或 24 小时内新建的文件会自动保留。", "*", 1) { SkipWholeRuleIfRunning = false };
        var npmCache = Path.Combine(local, "npm-cache");
        if (Directory.Exists(npmCache))
            yield return new("npm-cache", "Node.js npm 下载缓存", npmCache, "npm",
                "之后安装 npm 包时可能需要重新下载。已安装的依赖不受影响。") { SkipWholeRuleIfRunning = false };
        var jianyingCache = Path.Combine(local, "JianyingPro", "User Data", "Cache");
        if (Directory.Exists(jianyingCache))
            yield return new("jianying-cache", "剪映预览与渲染缓存", jianyingCache, "JianyingPro",
                "清理剪映生成的预览与渲染缓存。保留草稿箱、工程文件和个人素材，重新打开工程时会按需重建缓存。");
        var autodeskWi = Path.Combine(systemDrive, "Autodesk", "WI");
        if (Directory.Exists(autodeskWi))
            yield return new("autodesk-wi", "Autodesk 安装解压残留", autodeskWi, "DiskAssistant-no-process",
                "清理 Autodesk 联网安装器解压留下的临时安装文件。不影响已安装完成的 Autodesk 软件。") { SkipWholeRuleIfRunning = false };
        var googleUpdaterCrx = Path.Combine(local, "Google", "GoogleUpdater", "crx_cache");
        if (Directory.Exists(googleUpdaterCrx))
            yield return new("google-updater-crx", "Google 更新包缓存", googleUpdaterCrx, "DiskAssistant-no-process",
                "清理 Google 更新器已下载的离线安装包缓存（仅清理超过 1 天文件），不影响已安装的浏览器与组件。", "*", 1) { SkipWholeRuleIfRunning = false };
        var electronCache = Path.Combine(local, "electron", "Cache");
        if (Directory.Exists(electronCache))
            yield return new("electron-cache", "Electron 内核下载缓存", electronCache, "DiskAssistant-no-process",
                "清理本地 Electron 框架运行环境下载缓存（仅清理超过 1 天文件），不影响桌面应用运行。", "*", 1) { SkipWholeRuleIfRunning = false };

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var recorder in new[] { ("openscreen", "Openscreen", "Openscreen"), ("Recordly", "Recordly", "Recordly") })
        {
            var appRoot = Path.Combine(roaming, recorder.Item1);
            if (!Directory.Exists(appRoot)) continue;
            foreach (var sub in new[] { "Cache\\Cache_Data", "Code Cache", "GPUCache" })
            {
                var cacheDir = Path.Combine(appRoot, sub);
                if (Directory.Exists(cacheDir))
                    yield return new(recorder.Item1 + "-" + sub, recorder.Item2 + " 内核缓存", cacheDir, recorder.Item3,
                        "仅清理界面浏览器内核缓存，完整保留所有录屏视频原片（recordings）和工程文件。");
            }
        }
    }

    public CacheCandidate Scan(CacheRule rule, CancellationToken token)
    {
        if (rule.SkipWholeRuleIfRunning && (IsRunning(rule.Process) || rule.BlockedProcesses.Any(IsRunning))) return new(rule, [], "应用正在运行，本次跳过");
        var files = new List<CacheFile>();
        var errors = 0;
        var pending = new Stack<string>();
        pending.Push(rule.Root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { errors++; continue; }
                foreach (var path in Directory.EnumerateFiles(directory, rule.Pattern))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (!PathGuard.IsAllowedFile(path, rule.Root)) { errors++; continue; }
                        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var modified = File.GetLastWriteTimeUtc(handle);
                        if (rule.MinimumAgeDays > 0 && modified > DateTime.UtcNow.AddDays(-rule.MinimumAgeDays)) continue;
                        files.Add(new(path, RandomAccess.GetLength(handle), modified, Identity(handle)));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { errors++; }
                }
                foreach (var child in Directory.EnumerateDirectories(directory)) pending.Push(child);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { errors++; }
        }
        return new(rule, files, errors == 0 ? "可清理" : $"部分位置不可读取，跳过 {errors} 项");
    }

    public CleanupResult Clean(IReadOnlyList<CacheCandidate> candidates, CancellationToken token)
    {
        int deleted = 0, skipped = 0;
        long bytes = 0;
        var errors = new List<string>();
        foreach (var candidate in candidates)
        {
            if (DateTime.UtcNow - candidate.ScannedUtc > TimeSpan.FromMinutes(10))
            {
                skipped += candidate.Files.Count; errors.Add("检查结果超过 10 分钟，请重新检查"); continue;
            }
            foreach (var file in candidate.Files)
            {
                if (token.IsCancellationRequested) return new(deleted, skipped, bytes, errors.Append("已停止，已清理的缓存不会恢复").ToArray());
                try
                {
                    if (candidate.Rule.SkipWholeRuleIfRunning && (IsRunning(candidate.Rule.Process) || candidate.Rule.BlockedProcesses.Any(IsRunning))) throw new IOException("应用正在运行");
                    DeleteVerified(file, candidate.Rule.Root);
                    deleted++; bytes += file.Size;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    skipped++;
                    if (errors.Count < 100) errors.Add(Path.GetFileName(file.Path) + " — " + e.Message);
                }
            }
        }
        return new(deleted, skipped, bytes, errors);
    }

    private static void DeleteVerified(CacheFile file, string root)
    {
        if (!PathGuard.IsAllowedFile(file.Path, root)) throw new IOException("路径验证失败");
        // Hold an exclusive handle to the exact file during verification and deletion.
        using var handle = CreateFile(file.Path, 0x80010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var final = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
        if (length == 0 || length >= final.Capacity) throw new IOException("无法核对文件位置");
        var actual = final.ToString();
        if (actual.StartsWith(@"\\?\")) actual = actual[4..];
        if (!string.Equals(actual, Path.GetFullPath(file.Path), StringComparison.OrdinalIgnoreCase) || !PathGuard.IsAllowedFile(actual, root))
            throw new IOException("文件位置已改变");
        if (Identity(handle) != file.Identity || RandomAccess.GetLength(handle) != file.Size || File.GetLastWriteTimeUtc(handle) != file.ModifiedUtc) throw new IOException("检查后文件发生变化");
        var delete = new Disposition { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, 4, ref delete, Marshal.SizeOf<Disposition>())) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)] private struct Disposition { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }
    [StructLayout(LayoutKind.Sequential)] private struct FileId { public ulong Volume; public Guid Id; }
    private static string Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out var id, Marshal.SizeOf<FileId>())) throw new IOException("无法读取文件身份");
        return id.Volume.ToString("X") + id.Id.ToString("N");
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileId info, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref Disposition info, int size);
}
