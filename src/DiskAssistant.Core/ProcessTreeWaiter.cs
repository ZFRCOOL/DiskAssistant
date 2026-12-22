using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DiskAssistant.Core;

public record ProcessWaitResult(int ExitCode, bool TimedOut, bool SkippedByUser, bool ExemptedBrowserLeftover);

public static class ProcessTreeWaiter
{
    private static readonly HashSet<string> ExemptRemainingProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "firefox", "brave", "opera", "vivaldi",
        "iexplore", "explorer", "360se", "360chrome", "qqbrowser", "sogouexplorer"
    };

    public static bool AreOnlyExemptProcesses(IEnumerable<string> processNames)
    {
        bool any = false;
        foreach (var name in processNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            any = true;
            var stem = Path.GetFileNameWithoutExtension(name.Trim());
            if (!ExemptRemainingProcessNames.Contains(stem))
                return false;
        }
        return any;
    }

    public static async Task<ProcessWaitResult> WaitForUninstallCompletionAsync(
        Process rootProcess,
        InstalledApp app,
        bool usedRunAs,
        CancellationToken cancelToken,
        CancellationToken skipWaitToken = default)
    {
        SafeFileHandle? jobHandle = null;
        bool jobAssigned = false;

        if (!usedRunAs)
        {
            try
            {
                jobHandle = CreateJobObjectW(IntPtr.Zero, null);
                if (!jobHandle.IsInvalid)
                    jobAssigned = AssignProcessToJobObject(jobHandle, rootProcess.Handle);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                jobAssigned = false;
            }
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancelToken, skipWaitToken);
            bool hadRegistryEntry = !string.IsNullOrWhiteSpace(app.RegistryPath) && IsUninstallEntryPresent(app);
            DateTime launchUtc = DateTime.UtcNow;
            try { launchUtc = rootProcess.StartTime.ToUniversalTime().AddSeconds(-2); } catch { }

            try
            {
                await rootProcess.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (skipWaitToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
            {
                return new(0, false, true, false);
            }

            int exitCode = rootProcess.ExitCode;
            if (exitCode != 0 && exitCode is not 3010 and not 1641)
                return new(exitCode, false, false, false);

            // Wait for spawned child uninstallers (NSIS / Inno Setup / bootstrapper patterns)
            if (jobAssigned && jobHandle != null)
            {
                var deadline = DateTime.UtcNow.AddMinutes(10);
                while (DateTime.UtcNow < deadline)
                {
                    cancelToken.ThrowIfCancellationRequested();
                    if (skipWaitToken.IsCancellationRequested)
                        return new(exitCode, false, true, false);

                    var pids = GetActiveJobProcessIds(jobHandle);
                    if (pids.Count == 0)
                        return new(exitCode, false, false, false);

                    var names = new List<string>(pids.Count);
                    foreach (var pid in pids)
                    {
                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            if (!p.HasExited) names.Add(p.ProcessName);
                        }
                        catch { }
                    }

                    if (names.Count == 0)
                        return new(exitCode, false, false, false);

                    if (AreOnlyExemptProcesses(names))
                        return new(exitCode, false, false, true);

                    if (hadRegistryEntry && !IsUninstallEntryPresent(app) && !HasActiveUninstallerChild(app, launchUtc))
                    {
                        try
                        {
                            await Task.Delay(1200, linked.Token);
                        }
                        catch (OperationCanceledException) when (skipWaitToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
                        {
                            return new(exitCode, false, true, false);
                        }
                        return new(exitCode, false, false, false);
                    }

                    try
                    {
                        await Task.Delay(300, linked.Token);
                    }
                    catch (OperationCanceledException) when (skipWaitToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
                    {
                        return new(exitCode, false, true, false);
                    }
                }
                return new(exitCode, true, false, false);
            }

            // Fallback / elevated runas dual-signal tracking:
            // If registry entry is already removed and no active temp/app uninstaller child is alive, return immediately.
            if (!IsUninstallEntryPresent(app) && !HasActiveUninstallerChild(app, launchUtc))
                return new(exitCode, false, false, false);

            var fallbackDeadline = DateTime.UtcNow.AddSeconds(usedRunAs ? 120 : 60);
            while (DateTime.UtcNow < fallbackDeadline)
            {
                cancelToken.ThrowIfCancellationRequested();
                if (skipWaitToken.IsCancellationRequested)
                    return new(exitCode, false, true, false);

                if (!IsUninstallEntryPresent(app) && !HasActiveUninstallerChild(app, launchUtc))
                    return new(exitCode, false, false, false);

                try
                {
                    await Task.Delay(500, linked.Token);
                }
                catch (OperationCanceledException) when (skipWaitToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
                {
                    return new(exitCode, false, true, false);
                }
            }

            return new(exitCode, true, false, false);
        }
        finally
        {
            jobHandle?.Dispose();
        }
    }

    private static bool IsUninstallEntryPresent(InstalledApp app)
    {
        if (string.IsNullOrWhiteSpace(app.RegistryPath)) return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(app.Hive, app.View);
            using var sub = baseKey.OpenSubKey(app.RegistryPath);
            return sub != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasActiveUninstallerChild(InstalledApp app, DateTime launchUtc)
    {
        var tempDir = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
        var installDir = string.IsNullOrWhiteSpace(app.Location) ? null : Path.GetFullPath(app.Location).TrimEnd('\\');

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == Environment.ProcessId) continue;
                var name = proc.ProcessName;
                if (ExemptRemainingProcessNames.Contains(name)) continue;

                DateTime startUtc;
                try { startUtc = proc.StartTime.ToUniversalTime(); }
                catch { continue; }
                if (startUtc < launchUtc) continue;

                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; }
                catch { }

                if (exePath != null)
                {
                    var fullExe = Path.GetFullPath(exePath);
                    if (installDir != null && fullExe.StartsWith(installDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (fullExe.StartsWith(tempDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                        (name.StartsWith("Au_", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("_iu", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
                else if (name.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("Au_", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return false;
    }

    private static List<int> GetActiveJobProcessIds(SafeFileHandle jobHandle)
    {
        var result = new List<int>();
        const int JobObjectBasicProcessIdList = 3;
        const int maxIds = 64;
        int headerSize = sizeof(uint) * 2;
        int bufSize = headerSize + IntPtr.Size * maxIds;
        var ptr = Marshal.AllocHGlobal(bufSize);
        try
        {
            if (!QueryInformationJobObject(jobHandle, JobObjectBasicProcessIdList, ptr, (uint)bufSize, out _))
                return result;

            uint inList = (uint)Marshal.ReadInt32(ptr, sizeof(uint));
            int count = (int)Math.Min(inList, maxIds);
            for (int i = 0; i < count; i++)
            {
                nint pidVal = Marshal.ReadIntPtr(ptr, headerSize + i * IntPtr.Size);
                if (pidVal > 0) result.Add((int)pidVal);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return result;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        SafeFileHandle hJob,
        int jobObjectInformationClass,
        IntPtr lpJobObjectInformation,
        uint cbJobObjectInformationLength,
        out uint lpReturnLength);
}
