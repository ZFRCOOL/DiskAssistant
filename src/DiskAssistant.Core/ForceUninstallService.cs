using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiskAssistant.Core;

public record LockingProcessInfo(int Pid, string ProcessName, string ExecutablePath, string WindowTitle);

public static class ForceUninstallService
{
    public static IReadOnlyList<LockingProcessInfo> DetectRunningProcesses(InstalledApp app)
    {
        if (string.IsNullOrWhiteSpace(app.Location) || !Directory.Exists(app.Location))
            return [];

        var installDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app.Location));
        var windowsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        var found = new Dictionary<int, LockingProcessInfo>();

        // 1. Query Windows Restart Manager against up to 32 executables/libraries in installDir
        var resources = EnumerateLockProbeFiles(installDir, 32);
        if (resources.Length > 0)
        {
            foreach (var rm in QueryRestartManager(resources))
            {
                if (rm.Pid == Environment.ProcessId) continue;
                found.TryAdd(rm.Pid, rm);
            }
        }

        // 2. Scan running processes whose executable resides inside app.Location
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == Environment.ProcessId || proc.Id <= 4) continue;
                string? exe = null;
                try { exe = proc.MainModule?.FileName; } catch { }
                if (string.IsNullOrWhiteSpace(exe)) continue;

                var fullExe = Path.GetFullPath(exe);
                if (fullExe.StartsWith(windowsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (fullExe.StartsWith(installDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    fullExe.Equals(installDir, StringComparison.OrdinalIgnoreCase))
                {
                    found[proc.Id] = new LockingProcessInfo(proc.Id, proc.ProcessName, fullExe, proc.MainWindowTitle ?? "");
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        return found.Values.OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static (int Terminated, IReadOnlyList<string> Errors) TerminateProcesses(IEnumerable<LockingProcessInfo> processes)
    {
        int terminated = 0;
        var errors = new List<string>();

        foreach (var info in processes)
        {
            if (info.Pid == Environment.ProcessId || info.Pid <= 4) continue;
            try
            {
                using var proc = Process.GetProcessById(info.Pid);
                if (proc.HasExited) continue;

                try
                {
                    if (proc.MainWindowHandle != IntPtr.Zero && proc.CloseMainWindow())
                    {
                        if (proc.WaitForExit(1500))
                        {
                            terminated++;
                            continue;
                        }
                    }
                }
                catch { }

                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    terminated++;
                }
            }
            catch (ArgumentException)
            {
                // Process already exited
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                errors.Add($"{info.ProcessName} (PID {info.Pid})：{ex.Message}");
            }
        }

        return (terminated, errors);
    }

    private static string[] EnumerateLockProbeFiles(string installDir, int limit)
    {
        var files = new List<string>(limit);
        try
        {
            foreach (var file in Directory.EnumerateFiles(installDir, "*.*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(file);
                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(file);
                    if (files.Count >= limit) break;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return files.ToArray();
    }

    private static List<LockingProcessInfo> QueryRestartManager(string[] resources)
    {
        var result = new List<LockingProcessInfo>();
        uint handle = 0;
        var sessionKey = Guid.NewGuid().ToString("N");
        try
        {
            if (RmStartSession(out handle, 0, sessionKey) != 0)
                return result;

            if (RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null) != 0)
                return result;

            uint needed = 0, count = 0, reasons = 0;
            int rc = RmGetList(handle, out needed, ref count, null, ref reasons);
            if (rc != 234 || needed == 0) // ERROR_MORE_DATA
                return result;

            var infos = new RM_PROCESS_INFO[needed];
            count = needed;
            rc = RmGetList(handle, out needed, ref count, infos, ref reasons);
            if (rc != 0) return result;

            for (int i = 0; i < count; i++)
            {
                var p = infos[i];
                int pid = p.Process.dwProcessId;
                if (pid <= 4) continue;
                string exePath = "";
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    exePath = proc.MainModule?.FileName ?? "";
                }
                catch { }
                result.Add(new LockingProcessInfo(pid, p.strAppName ?? $"PID {pid}", exePath, ""));
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        finally
        {
            if (handle != 0)
            {
                try { RmEndSession(handle); } catch { }
            }
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint dwSessionHandle,
        uint nFiles,
        string[] rgsFileNames,
        uint nApplications,
        [In] RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint dwSessionHandle);
}
