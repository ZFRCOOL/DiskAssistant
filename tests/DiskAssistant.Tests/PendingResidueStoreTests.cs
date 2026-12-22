using DiskAssistant.Core;
using Microsoft.Win32;

namespace DiskAssistant.Tests;

internal static class PendingResidueStoreTests
{
    public static void Run(Action<bool, string> check, string sandbox)
    {
        var storeDir = Path.Combine(sandbox, "pending-residues");
        var store = new PendingResidueStore(storeDir);

        var app1 = new InstalledApp(
            Name: "Demo Studio",
            Publisher: "Demo Inc.",
            Version: "2.1.0",
            Location: Path.Combine(sandbox, "DemoStudio"),
            Command: "\"C:\\Program Files\\Demo\\unins000.exe\"",
            RegistryPath: @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DemoStudio_is1",
            Hive: RegistryHive.LocalMachine,
            View: RegistryView.Registry64,
            EstimatedBytes: 1024 * 1024,
            InstallDateText: "2026-12-01",
            Kind: AppKind.Win32,
            Installer: InstallerKind.InnoSetup);

        var first = store.Upsert(app1, residueCount: 8, residueBytes: 4096, forceMode: false, lastNote: "用户暂缓清理");

        var reloadedStore = new PendingResidueStore(storeDir);
        var loaded = reloadedStore.List();
        check(loaded.Count == 1 &&
            loaded[0].Id == first.Id &&
            loaded[0].App.Name == "Demo Studio" &&
            loaded[0].App.Hive == RegistryHive.LocalMachine &&
            loaded[0].App.View == RegistryView.Registry64 &&
            loaded[0].App.Kind == AppKind.Win32 &&
            loaded[0].App.Installer == InstallerKind.InnoSetup &&
            loaded[0].LastResidueCount == 8 &&
            loaded[0].LastResidueBytes == 4096 &&
            !loaded[0].ForceMode,
            "PendingResidueStore 持久化后重建实例可完整还原元数据");

        Thread.Sleep(20);
        var app2 = new InstalledApp(
            Name: "Second Tool",
            Publisher: "Other Corp",
            Version: "1.0",
            Location: Path.Combine(sandbox, "SecondTool"),
            Command: "msiexec /x {11111111-2222-3333-4444-555555555555}",
            RegistryPath: @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{11111111-2222-3333-4444-555555555555}",
            Hive: RegistryHive.CurrentUser,
            View: RegistryView.Registry32,
            EstimatedBytes: 512,
            Kind: AppKind.Win32,
            Installer: InstallerKind.Msi);
        var second = store.Upsert(app2, residueCount: 3, residueBytes: 1024, forceMode: true);

        var ordered = store.List();
        check(ordered.Count == 2 && ordered[0].Id == second.Id && ordered[1].Id == first.Id,
            "PendingResidueStore 多条记录按卸载时间倒序排列");

        Thread.Sleep(20);
        var updatedFirst = store.Upsert(app1, residueCount: 2, residueBytes: 256, forceMode: true, lastNote: "部分残留尚待清理");
        var afterUpsert = store.List();
        check(afterUpsert.Count == 2 &&
            updatedFirst.Id == first.Id &&
            afterUpsert[0].Id == first.Id &&
            afterUpsert[0].LastResidueCount == 2 &&
            afterUpsert[0].LastResidueBytes == 256 &&
            afterUpsert[0].ForceMode,
            "同款软件重复 Upsert 自动去重并更新残留数与强制模式标记");

        File.WriteAllText(Path.Combine(storeDir, "corrupted.json"), "{ invalid json !!!");
        var resilientList = store.List();
        check(resilientList.Count == 2,
            "存在损坏 JSON 文件时 List 安全跳过不抛异常");

        store.Remove(second.Id);
        check(store.List().Count == 1 && store.List()[0].Id == first.Id,
            "Remove 按记录 ID 精准删除对应持久化文件");

        store.RemoveByApp(app1);
        check(store.List().Count == 0,
            "RemoveByApp 按软件匹配移除待清残留记录");
    }
}
