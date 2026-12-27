using System.Runtime.CompilerServices;
using D1V.Core.Account;
using D1V.Core.Cloud.Shells;
using D1V.Core.Store;
using D1V.Platform.Terminal;

namespace D1V.Workbench.Cloud.Areas.Terminal;

/// <summary>The shells and their screens of one account, shared by every window's terminal pages.</summary>
internal sealed class TerminalHub
{
    private static readonly ConditionalWeakTable<AccountStore, TerminalHub> Hubs = [];
    private readonly Dictionary<RemoteShell, TerminalSession> _screens = [];

    private TerminalHub(AccountStore account)
    {
        var sessions = new ShellSessionsApi(account.Api);
        var ui = new SynchronizationContextDispatcher(SynchronizationContext.Current!);
        var userAgent = AccountApiClient.UserAgent;
        Store = new TerminalStore((projectId, name) =>
        {
            var shell = new RemoteShell(sessions, () => new ClientTerminalSocket(userAgent), ui, projectId, name,
                allowLocalhost: account.Api.BaseUrl.IsLoopback);
            _screens[shell] = RemotePty.Screen(shell);
            return shell;
        });
        Store.Removed += shell =>
        {
            if (_screens.Remove(shell, out var screen)) screen.Dispose();
        };
        account.SessionEnded += _ => Store.Reset();
    }

    public TerminalStore Store { get; }

    public TerminalSession Screen(RemoteShell shell) => _screens[shell];

    /// <summary>Call on the UI thread.</summary>
    public static TerminalHub For(AccountStore account) => Hubs.GetValue(account, a => new TerminalHub(a));
}
