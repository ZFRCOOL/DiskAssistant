using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DiskAssistant.Core;

public static class AppLocationResolver
{
    private static readonly HashSet<string> SharedContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Common Files", "WindowsPowerShell", "Windows NT", "Internet Explorer",
        "Google", "NVIDIA", "NVIDIA Corporation", "Intel", "AMD", "Tencent", "kingsoft", "Adobe",
        "Oracle", "Python", "Java", "JavaSoft", "JetBrains", "Mozilla",
        "Programs", "Packages", "Temp", "Local", "Roaming", "LocalLow", "MicrosoftEdge",
        "InstallShield Installation Information", "InstallShield", "WindowsApps"
    };

    private static readonly HashSet<string> UninstallerSubfolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Uninstall", "Uninstaller", "uninst", "Setup", "Installer"
    };

    public static bool IsValidExclusiveInstallDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\") || trimmed.Split('\\', '/').Contains(".."))
            return false;

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!Directory.Exists(full)) return false;
        if (SafetyGuard.IsReparsePoint(full)) return false;

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root) || full.Length <= 3 || full.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            return false;

        var leaf = Path.GetFileName(full);
        if (SharedContainerNames.Contains(leaf)) return false;

        // Reject Windows and anything inside Windows
        var windows = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (AtOrUnder(full, windows)) return false;

        // Reject Program Files / Program Files (x86) / Common Files / InstallShield Installation Information roots
        var pf = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var pf86 = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var pfCommon = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles));
        var pfCommon86 = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86));
        var programData = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

        if (Same(full, pf) || Same(full, pf86) || Same(full, pfCommon) || Same(full, pfCommon86) || Same(full, programData))
            return false;

        if (AtOrUnder(full, pfCommon) || AtOrUnder(full, pfCommon86))
            return false;

        if (!string.IsNullOrEmpty(pf) && full.Equals(Path.Combine(pf, "InstallShield Installation Information"), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(pf86) && full.Equals(Path.Combine(pf86, "InstallShield Installation Information"), StringComparison.OrdinalIgnoreCase))
            return false;

        // Reject user root folders and top-level AppData containers
        var userProfile = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "";
        var usersRoot = Normalize(Path.GetDirectoryName(userProfile));
        var appDataRoot = Normalize(Path.Combine(userProfile, "AppData"));
        var localAppData = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) ?? "";
        var roamingAppData = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        var localLow = Normalize(Path.Combine(appDataRoot ?? "", "LocalLow"));
        var localPrograms = Normalize(Path.Combine(localAppData, "Programs"));
        var localTemp = Normalize(Path.Combine(localAppData, "Temp"));
        var desktop = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var documents = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        var downloads = Normalize(Path.Combine(userProfile, "Downloads"));

        if (Same(full, userProfile) || Same(full, usersRoot) || Same(full, appDataRoot) ||
            Same(full, localAppData) || Same(full, roamingAppData) || Same(full, localLow) ||
            Same(full, localPrograms) || Same(full, desktop) || Same(full, documents) || Same(full, downloads))
            return false;

        if (AtOrUnder(full, localTemp)) return false;

        if (AtOrUnder(full, Normalize(OperationLog.DataDirectory))) return false;

        // If directly under Program Files\<Vendor>, check leaf isn't shared vendor root (already checked via SharedContainerNames),
        // and also reject direct children of CommonProgramFiles (checked above).
        return true;
    }

    public static (string Location, bool Inferred) ResolveInstallLocation(
        string? rawInstallLocation,
        string? innoAppPath,
        string? uninstallCommand,
        string? quietCommand,
        string? displayIcon,
        string? msiProductCode,
        string appName)
    {
        // Level 1: Explicit InstallLocation or Inno Setup: App Path
        if (IsValidExclusiveInstallDirectory(rawInstallLocation))
            return (Normalize(rawInstallLocation)!, false);
        if (IsValidExclusiveInstallDirectory(innoAppPath))
            return (Normalize(innoAppPath)!, true);

        // Level 2: Non-msiexec executable parent from UninstallString / QuietUninstallString
        foreach (var cmd in new[] { uninstallCommand, quietCommand })
        {
            var dir = TryResolveDirectoryFromCommand(cmd);
            if (dir != null) return (dir, true);
        }

        // Level 3: DisplayIcon executable / icon parent directory
        var iconDir = TryResolveDirectoryFromDisplayIcon(displayIcon);
        if (iconDir != null) return (iconDir, true);

        // Level 4: Windows Installer MsiGetProductInfoW("InstallLocation")
        if (!string.IsNullOrWhiteSpace(msiProductCode))
        {
            var msiDir = TryGetMsiInstallLocation(msiProductCode);
            if (IsValidExclusiveInstallDirectory(msiDir))
                return (Normalize(msiDir)!, true);
        }

        // Level 5: %LocalAppData%\Programs\<Token>
        var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        if (Directory.Exists(localPrograms))
        {
            var dummy = new InstalledApp(appName, "", "", "", "", "", RegistryHive.CurrentUser, RegistryView.Registry64, 0);
            foreach (var tok in UninstallResidueScanner.ExtractAppTokens(dummy))
            {
                var candidate = Path.Combine(localPrograms, tok);
                if (IsValidExclusiveInstallDirectory(candidate) && ContainsExecutable(candidate))
                    return (Normalize(candidate)!, true);
            }
        }

        return ("", false);
    }

    public static string ResolveInstallDate(string? rawInstallDate, RegistryKey key)
    {
        if (!string.IsNullOrWhiteSpace(rawInstallDate))
        {
            var trimmed = rawInstallDate.Trim();
            if (Regex.IsMatch(trimmed, @"^(199\d|20\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])$"))
                return $"{trimmed[..4]}-{trimmed[4..6]}-{trimmed[6..8]}";
            if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) &&
                parsed.Year is >= 1995 and <= 2099)
                return parsed.ToString("yyyy-MM-dd");
        }

        try
        {
            if (RegQueryInfoKeyW(
                    key.Handle,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    out var ft) == 0)
            {
                long rawTime = ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
                if (rawTime > 0)
                {
                    var local = DateTimeOffset.FromFileTime(rawTime).ToLocalTime();
                    if (local.Year is >= 1995 and <= 2099)
                        return local.ToString("yyyy-MM-dd");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }

        return "";
    }

    public static string? TryExtractMsiProductCode(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var match = Regex.Match(command, @"\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\}", RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    public static InstallerKind DetectInstallerKind(
        string? command,
        string? quietCommand,
        bool windowsInstaller,
        bool hasInnoAppPath,
        string? location)
    {
        var combined = $"{command} {quietCommand}";
        if (windowsInstaller ||
            combined.Contains("msiexec", StringComparison.OrdinalIgnoreCase) && TryExtractMsiProductCode(combined) != null)
            return InstallerKind.Msi;

        if (hasInnoAppPath || Regex.IsMatch(combined, @"unins\d{3}\.exe", RegexOptions.IgnoreCase))
            return InstallerKind.InnoSetup;

        if (combined.Contains("Update.exe", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("--uninstall", StringComparison.OrdinalIgnoreCase))
            return InstallerKind.Squirrel;

        if (!string.IsNullOrWhiteSpace(location) && Directory.Exists(location))
        {
            try
            {
                if (File.Exists(Path.Combine(location, "unins000.exe")) ||
                    File.Exists(Path.Combine(location, "unins000.dat")))
                    return InstallerKind.InnoSetup;
            }
            catch (IOException) { }
        }

        var exe = TryExtractExecutablePath(command);
        if (exe != null && File.Exists(exe) && HasNsisSignature(exe))
            return InstallerKind.Nsis;

        return InstallerKind.Unknown;
    }

    public static bool CheckOrphaned(InstallerKind installer, string command, string resolvedLocation)
    {
        if (installer is InstallerKind.Msi or InstallerKind.Store) return false;
        var exe = TryExtractExecutablePath(command);
        if (string.IsNullOrWhiteSpace(exe)) return false;
        if (File.Exists(exe)) return false;

        if (string.IsNullOrWhiteSpace(resolvedLocation) || !Directory.Exists(resolvedLocation))
            return true;

        try
        {
            return !Directory.EnumerateFileSystemEntries(resolvedLocation).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string? TryExtractDisplayIconPath(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        var text = Environment.ExpandEnvironmentVariables(displayIcon.Trim());
        string candidate;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end <= 1) return null;
            candidate = text[1..end];
        }
        else
        {
            var comma = text.LastIndexOf(',');
            candidate = comma > 2 && int.TryParse(text[(comma + 1)..].Trim(), out _)
                ? text[..comma].Trim()
                : text;
        }
        if (!Path.IsPathFullyQualified(candidate) || candidate.StartsWith(@"\\")) return null;
        return File.Exists(candidate) ? candidate : null;
    }

    public static string? TryExtractExecutablePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end <= 1) return null;
            var inside = text[1..end].Trim();
            return Path.IsPathFullyQualified(inside) ? inside : null;
        }

        // Match longest existing .exe prefix to support unquoted paths with spaces
        var matches = Regex.Matches(text, @"\.exe(?=\s|$)", RegexOptions.IgnoreCase);
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var endIdx = matches[i].Index + 4;
            var candidate = text[..endIdx].Trim();
            if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate))
                return candidate;
        }

        var fallback = Regex.Match(text, @"^(.*?\.exe)(?:\s+.*)?$", RegexOptions.IgnoreCase);
        if (fallback.Success)
        {
            var candidate = fallback.Groups[1].Value.Trim();
            if (Path.IsPathFullyQualified(candidate)) return candidate;
        }
        return null;
    }

    private static string? TryResolveDirectoryFromCommand(string? command)
    {
        var exe = TryExtractExecutablePath(command);
        if (exe == null || !File.Exists(exe)) return null;
        var fileName = Path.GetFileName(exe);
        if (fileName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        var dir = Path.GetDirectoryName(exe);
        if (string.IsNullOrWhiteSpace(dir)) return null;

        // If uninstaller lives in a dedicated "Uninstall" subfolder, promote to parent if valid
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        if (UninstallerSubfolderNames.Contains(leaf))
        {
            var parent = Path.GetDirectoryName(dir);
            if (IsValidExclusiveInstallDirectory(parent) && ContainsExecutable(parent!))
                return Normalize(parent)!;
        }

        return IsValidExclusiveInstallDirectory(dir) ? Normalize(dir) : null;
    }

    private static string? TryResolveDirectoryFromDisplayIcon(string? displayIcon)
    {
        var iconPath = TryExtractDisplayIconPath(displayIcon);
        if (iconPath == null) return null;
        var dir = Path.GetDirectoryName(iconPath);
        return IsValidExclusiveInstallDirectory(dir) ? Normalize(dir) : null;
    }

    private static string? TryGetMsiInstallLocation(string productCode)
    {
        try
        {
            int len = 512;
            var sb = new StringBuilder(len);
            var rc = MsiGetProductInfoW(productCode, "InstallLocation", sb, ref len);
            if (rc == 234 && len > 0) // ERROR_MORE_DATA
            {
                len++;
                sb = new StringBuilder(len);
                rc = MsiGetProductInfoW(productCode, "InstallLocation", sb, ref len);
            }
            return rc == 0 ? sb.ToString() : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool ContainsExecutable(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasNsisSignature(string exePath)
    {
        try
        {
            var name = Path.GetFileName(exePath);
            if (!name.Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                !name.Contains("uninst", StringComparison.OrdinalIgnoreCase))
                return false;

            const int maxRead = 128 * 1024;
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = (int)Math.Min(fs.Length, maxRead);
            var buf = new byte[len];
            var read = fs.Read(buf, 0, len);
            var ascii = Encoding.ASCII.GetString(buf, 0, read);
            return ascii.Contains("Nullsoft", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"'))); }
        catch { return null; }
    }

    private static bool Same(string a, string? b) =>
        !string.IsNullOrEmpty(b) && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static bool AtOrUnder(string path, string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        return path.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(candidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiGetProductInfoW(string szProduct, string szAttribute, StringBuilder? lpValueBuf, ref int pcchValueBuf);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryInfoKeyW(
        SafeRegistryHandle hKey,
        IntPtr lpClass,
        IntPtr lpcchClass,
        IntPtr lpReserved,
        IntPtr lpcSubKeys,
        IntPtr lpcbMaxSubKeyLen,
        IntPtr lpcbMaxClassLen,
        IntPtr lpcValues,
        IntPtr lpcbMaxValueNameLen,
        IntPtr lpcbMaxValueLen,
        IntPtr lpcbSecurityDescriptor,
        out FILETIME lpftLastWriteTime);
}
