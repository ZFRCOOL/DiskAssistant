using Microsoft.Win32;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;

namespace DiskAssistant.Core;

public record RegistryValueBackup(string Name, RegistryValueKind Kind, JsonElement Data);
public record RegistryNodeBackup(string Path, RegistryValueBackup[] Values);
public record RegistryBackupRecord(
    string Product,
    RegistryView View,
    string KeyPath,
    RegistryNodeBackup[] Nodes,
    RegistryHive Hive = RegistryHive.CurrentUser,
    string? SingleValueName = null);

public static class RegistryBackup
{
    private static readonly HashSet<string> ProtectedRegistryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        @"Software\Microsoft",
        @"Software\Microsoft\Windows",
        @"Software\Microsoft\Windows\CurrentVersion",
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
        @"Software\Microsoft\Windows\CurrentVersion\Run",
        @"Software\Microsoft\Windows\CurrentVersion\RunOnce",
        @"Software\Microsoft\Windows NT",
        @"Software\Classes",
        @"Software\Policies",
        @"Software\Clients",
        @"Software\RegisteredApplications",
        @"Software\WOW6432Node",
        @"Software\WOW6432Node\Microsoft",
        @"Software\Google",
        @"Software\Mozilla",
        @"Software\Tencent",
        @"Software\Adobe",
        @"Software\Oracle",
        @"Software\Intel",
        @"Software\AMD",
        @"Software\NVIDIA Corporation",
        @"Software\Python",
        @"Software\JavaSoft",
        @"Software\JetBrains"
    };

    private static readonly HashSet<string> ProtectedClassesRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "Directory", "Drive", "Folder", "AllFilesystemObjects", "Unknown",
        "CLSID", "AppID", "Interface", "TypeLib", "Installer", "Local Settings", "WOW6432Node",
        "Applications", "SystemFileAssociations", "MIME", "PROTOCOLS"
    };

    private static readonly string FirewallRulesKeyPath =
        @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    public static bool IsSafeTargetKey(string? keyPath, string? singleValueName = null)
    {
        if (string.IsNullOrWhiteSpace(keyPath)) return false;
        var norm = keyPath.Trim().Trim('\\');
        if (norm.Contains('/') || norm.Contains("..")) return false;
        var parts = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        if (!string.IsNullOrWhiteSpace(singleValueName))
        {
            if (norm.Equals(FirewallRulesKeyPath, StringComparison.OrdinalIgnoreCase))
                return true;
            return parts[0].Equals("Software", StringComparison.OrdinalIgnoreCase);
        }

        if (singleValueName != null)
            return false; // Empty/whitespace singleValueName is invalid

        if (!parts[0].Equals("Software", StringComparison.OrdinalIgnoreCase)) return false;
        if (ProtectedRegistryKeys.Contains(norm)) return false;

        // Allow deleting a specific Uninstall\<Entry> only (exact depth 6)
        if (norm.StartsWith(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase))
            return parts.Length == 6;

        if (norm.Equals(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", StringComparison.OrdinalIgnoreCase))
            return false;

        // Protect Software\Classes generic roots & file extension mother keys (.png, .txt, etc.)
        if (parts.Length >= 2 && parts[1].Equals("Classes", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length < 3) return false;
            var classRoot = parts[2];

            // Software\Classes\<ExtOrRoot> directly
            if (parts.Length == 3)
            {
                if (classRoot.StartsWith('.')) return false;
                if (ProtectedClassesRootNames.Contains(classRoot)) return false;
                return true; // Specific ProgID or custom protocol
            }

            // Protect Software\Classes\WOW6432Node\CLSID etc., allow only specific CLSID\{GUID}
            if (classRoot.Equals("CLSID", StringComparison.OrdinalIgnoreCase))
                return parts.Length == 4 && parts[3].StartsWith('{') && parts[3].EndsWith('}');

            if (classRoot.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
                return parts.Length == 5 &&
                       parts[3].Equals("CLSID", StringComparison.OrdinalIgnoreCase) &&
                       parts[4].StartsWith('{') && parts[4].EndsWith('}');

            // Protect Software\Classes\*\shell, Directory\shell, Directory\Background\shell mothers; allow specific verb child
            if (classRoot.Equals("*", StringComparison.OrdinalIgnoreCase) ||
                classRoot.Equals("Directory", StringComparison.OrdinalIgnoreCase) ||
                classRoot.Equals("Folder", StringComparison.OrdinalIgnoreCase) ||
                classRoot.Equals("Drive", StringComparison.OrdinalIgnoreCase) ||
                classRoot.Equals("AllFilesystemObjects", StringComparison.OrdinalIgnoreCase) ||
                classRoot.StartsWith('.'))
            {
                return (parts.Length == 5 && parts[3].Equals("shell", StringComparison.OrdinalIgnoreCase))
                    || (parts.Length == 6 && parts[3].Equals("Background", StringComparison.OrdinalIgnoreCase) && parts[4].Equals("shell", StringComparison.OrdinalIgnoreCase));
            }

            if (ProtectedClassesRootNames.Contains(classRoot))
                return false;
        }

        return true;
    }

    public static string? RemoveSettings(InstalledApp app)
    {
        var path = KnownApps.SettingsKey(app);
        if (path == null) return null;
        if (AppInventory.Read().Any(other => KnownApps.SettingsKey(other) == path)) throw new IOException("仍有软件使用此设置，已保留");
        return BackupAndDeleteKey(app.Name, RegistryHive.CurrentUser, app.View, path);
    }

    public static string? BackupAndDeleteKey(string productName, RegistryHive hiveKind, RegistryView view, string keyPath, string? backupDir = null)
    {
        if (!IsSafeTargetKey(keyPath, null))
            throw new InvalidOperationException("目标注册表位置受保护，拒绝整键删除：" + keyPath);
        using var hive = RegistryKey.OpenBaseKey(hiveKind, view);
        using var key = hive.OpenSubKey(keyPath);
        if (key == null) return null;
        var record = new RegistryBackupRecord(productName, view, keyPath, Capture(key, "").ToArray(), hiveKind, null);
        foreach (var value in record.Nodes.SelectMany(n => n.Values)) _ = Decode(value);
        var backup = WriteBackupFile(record, backupDir);
        RemoveTreeTransactional(hive, record);
        OperationLog.TryWrite("registry-settings-removed", new { productName, hiveKind, view, keyPath, backup });
        return backup;
    }

    public static string? BackupAndDeleteValue(string productName, RegistryHive hiveKind, RegistryView view, string keyPath, string valueName, string? backupDir = null)
    {
        if (!IsSafeTargetKey(keyPath, valueName))
            throw new InvalidOperationException("目标注册表值受保护或参数无效。");
        using var hive = RegistryKey.OpenBaseKey(hiveKind, view);
        using var key = hive.OpenSubKey(keyPath, writable: true);
        if (key == null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase)) return null;

        var actualName = key.GetValueNames().First(n => n.Equals(valueName, StringComparison.OrdinalIgnoreCase));
        var kind = key.GetValueKind(actualName);
        var rawData = key.GetValue(actualName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var valBackup = new RegistryValueBackup(actualName, kind, JsonSerializer.SerializeToElement(rawData));
        _ = Decode(valBackup);

        var record = new RegistryBackupRecord(productName, view, keyPath, [new("", [valBackup])], hiveKind, actualName);
        var backup = WriteBackupFile(record, backupDir);
        key.DeleteValue(actualName, throwOnMissingValue: true);
        OperationLog.TryWrite("registry-value-removed", new { productName, hiveKind, view, keyPath, actualName, backup });
        return backup;
    }

    private static string WriteBackupFile(RegistryBackupRecord record, string? backupDir)
    {
        var dir = backupDir ?? Path.Combine(OperationLog.DataDirectory, "backups");
        Directory.CreateDirectory(dir);
        var backup = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
        var json = JsonSerializer.Serialize(record);
        using (var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            stream.Write(bytes); stream.Flush(true);
        }
        if (File.ReadAllText(backup) != json) throw new IOException("备份复核失败，已保留原注册表配置");
        return backup;
    }

    internal static IEnumerable<RegistryNodeBackup> Capture(RegistryKey key, string path)
    {
        var values = key.GetValueNames().Order().Select(name => new RegistryValueBackup(name, key.GetValueKind(name),
            JsonSerializer.SerializeToElement(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)))).ToArray();
        yield return new(path, values);
        foreach (var name in key.GetSubKeyNames().Order())
        {
            using var child = key.OpenSubKey(name) ?? throw new IOException("设置读取失败");
            foreach (var node in Capture(child, path.Length == 0 ? name : path + "\\" + name)) yield return node;
        }
    }

    public static void Restore(string backup)
    {
        var record = JsonSerializer.Deserialize<RegistryBackupRecord>(File.ReadAllText(backup)) ?? throw new IOException("无效备份");
        if (!IsSafeTargetKey(record.KeyPath, record.SingleValueName))
            throw new IOException("备份目标不在受支持的软件设置范围内：" + record.KeyPath);
        var hiveKind = record.Hive == 0 ? RegistryHive.CurrentUser : record.Hive;
        using var hive = RegistryKey.OpenBaseKey(hiveKind, record.View);
        if (!string.IsNullOrEmpty(record.SingleValueName))
        {
            var valueNode = record.Nodes.FirstOrDefault()?.Values.FirstOrDefault() ?? throw new IOException("备份值缺失");
            var decoded = Decode(valueNode);
            using var targetKey = hive.CreateSubKey(record.KeyPath, true) ?? throw new IOException("无法打开目标注册表键");
            if (targetKey.GetValue(record.SingleValueName, null) != null)
                throw new IOException("当前已经存在同名注册表项，为避免覆盖，恢复已停止");
            targetKey.SetValue(record.SingleValueName, decoded, valueNode.Kind);
        }
        else
        {
            RestoreInto(hive, record);
        }
        OperationLog.TryWrite("registry-settings-restored", new { backup });
    }

    internal static void RestoreInto(RegistryKey hive, RegistryBackupRecord record)
    {
        if (record.Nodes.Any(n => n.Path.Split('\\', '/').Any(s => s == ".." || s == ".") || n.Path.StartsWith('\\') || n.Path.Contains('/'))) throw new IOException("无效备份路径");
        // Convert every value before creating any key, so malformed data cannot cause a partial restore.
        var converted = record.Nodes.Select(n => (n.Path, Values: n.Values.Select(v => (v.Name, v.Kind, Data: Decode(v))).ToArray())).ToArray();
        using (var exists = hive.OpenSubKey(record.KeyPath))
            if (exists != null) throw new IOException("当前已经存在此软件设置，为避免覆盖，恢复已停止");
        var separator = record.KeyPath.LastIndexOf('\\');
        if (separator < 1) throw new IOException("无效备份目标");
        using var parent = hive.CreateSubKey(record.KeyPath[..separator], true) ?? throw new IOException("无法创建或打开备份的父级位置");
        var staging = "DiskAssistantRestore_" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stagingRoot = parent.CreateSubKey(staging))
            {
                foreach (var node in converted)
                {
                    using var key = stagingRoot.CreateSubKey(node.Path);
                    foreach (var value in node.Values) key.SetValue(value.Name, value.Data, value.Kind);
                }
                stagingRoot.Flush();
            }
            var result = RegRenameKey(parent.Handle, staging, record.KeyPath[(separator + 1)..]);
            if (result != 0) throw new Win32Exception(result, "恢复遇到冲突或权限不足，当前设置已保留");
        }
        finally { parent.DeleteSubKeyTree(staging, false); }
    }

    private static object Decode(RegistryValueBackup value) => value.Kind switch
    {
        RegistryValueKind.Binary or RegistryValueKind.None => value.Data.GetBytesFromBase64(),
        RegistryValueKind.DWord => value.Data.GetInt32(),
        RegistryValueKind.QWord => value.Data.GetInt64(),
        RegistryValueKind.MultiString => value.Data.Deserialize<string[]>()!,
        RegistryValueKind.String or RegistryValueKind.ExpandString => value.Data.GetString()!,
        _ => throw new IOException("备份包含不受支持的值类型")
    };
    internal static void RemoveTreeTransactional(RegistryKey hive, RegistryBackupRecord record)
    {
        foreach (var value in record.Nodes.SelectMany(n => n.Values)) _ = Decode(value);
        using var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, "DiskAssistant registry cleanup");
        if (transaction.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建注册表事务，设置已保留");
        var result = RegOpenKeyTransacted(hive.Handle, record.KeyPath, 0, 0xF003F | (int)record.View, out var opened, transaction, IntPtr.Zero);
        if (result != 0) throw new Win32Exception(result);
        using (var key = RegistryKey.FromHandle(opened, record.View))
        {
            if (JsonSerializer.Serialize(Capture(key, "").ToArray()) != JsonSerializer.Serialize(record.Nodes)) throw new IOException("设置发生变化，已保留");
            result = RegDeleteTree(key.Handle, null);
            if (result != 0) throw new Win32Exception(result);
        }
        result = RegDeleteKeyTransacted(hive.Handle, record.KeyPath, (int)record.View, 0, transaction, IntPtr.Zero);
        if (result != 0) throw new Win32Exception(result);
        if (!CommitTransaction(transaction)) throw new Win32Exception(Marshal.GetLastWin32Error(), "注册表发生并发变化或事务失败，设置已保留");
    }
    [DllImport("ktmw32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(IntPtr security, IntPtr uow, uint options, uint isolationLevel, uint isolationFlags, uint timeout, string description);
    [DllImport("ktmw32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegOpenKeyTransactedW")]
    private static extern int RegOpenKeyTransacted(SafeRegistryHandle key, string subkey, int options, int access, out SafeRegistryHandle result, SafeFileHandle transaction, IntPtr extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegDeleteKeyTransactedW")]
    private static extern int RegDeleteKeyTransacted(SafeRegistryHandle key, string subkey, int view, int reserved, SafeFileHandle transaction, IntPtr extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegDeleteTreeW")]
    private static extern int RegDeleteTree(SafeRegistryHandle key, string? subkey);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegRenameKey(SafeRegistryHandle key, string oldName, string newName);
}
