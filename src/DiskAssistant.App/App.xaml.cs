using System.Windows;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        var idx = Array.IndexOf(e.Args, "--elevated-clean");
        if (idx >= 0 && idx + 1 < e.Args.Length)
        {
            var code = ElevatedCleanWorker.ExecuteRequestFile(e.Args[idx + 1]);
            Shutdown(code);
            return;
        }

        ThemeManager.Initialize();
        base.OnStartup(e);
    }
}
