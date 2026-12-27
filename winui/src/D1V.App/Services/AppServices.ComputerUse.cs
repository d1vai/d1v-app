using D1V.Platform.Activation;
using D1V.Platform.Daemon;
using D1V.Platform.Security;
using D1V.Workbench.Common;
using D1V.Workbench.ComputerUse;
using Microsoft.UI.Dispatching;

namespace D1V.App.Services;

public static partial class AppServices
{
    /// <summary>Null in demo mode and screenshot runs: there is nothing to offer a daemon.</summary>
    public static ComputerUseController? ComputerUse { get; private set; }

    /// <summary>Called on the UI thread when the workbench is created.</summary>
    internal static void StartComputerUse(WorkbenchServices workbench)
    {
        if (ComputerUse is not null || workbench.IsDemo || Get<LaunchOptions>().ScreenshotPath is not null) return;
        try
        {
            var daemon = Get<IDaemonService>();
            var store = workbench.Store;
            ComputerUse = new ComputerUseController(DispatcherQueue.GetForCurrentThread(), daemon.ConnectTransportAsync, Get<ISecretStore>(),
                id => store.Session(id)?.State, store.Interrupt, ClientVersion, message => Diagnostics.Log(message));
        }
        catch (Exception e) { Diagnostics.Log($"computer use: {e.Message}"); }
    }
}
