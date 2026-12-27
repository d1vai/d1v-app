using System.ComponentModel;
using D1V.Core.Store;
using D1V.Core.Workbench;

namespace D1V.Core.Account;

/// <summary>
/// Connects the account to the local workbench, as AppEnvironment.swift and RootView.swift do on
/// the Mac: the device's default D1V project is handed to the daemon on sign-in, at launch when
/// already signed in, when the user becomes known, whenever the daemon (re)connects and when the
/// connection comes back; sign-out, an expired session and an account switch clear it on the
/// daemon (and the next account waits for that); a change makes
/// the model catalogues load again so D1V's models appear or disappear. Call it on the UI thread.
/// </summary>
public sealed class AccountWorkbenchLink : IDisposable
{
    private readonly AccountStore _account;
    private readonly LocalAgentStore _store;
    private readonly Func<bool> _isOnline;
    private readonly bool _acceptsDefaultEnvironment;
    private readonly Action? _previousOnConnected;
    private long? _userId;

    /// <param name="acceptsDefaultEnvironment">
    /// False when the daemon must not get the key (a demo account against a real daemon); the
    /// Mac's <c>localAgentAcceptsDefaultEnvironment</c>.
    /// </param>
    public AccountWorkbenchLink(AccountStore account, LocalAgentStore store, IDeviceIdentity device, ISettingsStore settings, Func<bool> isOnline,
        bool acceptsDefaultEnvironment = true, IAccountLog? log = null, TimeProvider? time = null)
    {
        _account = account;
        _store = store;
        _isOnline = isOnline;
        _acceptsDefaultEnvironment = acceptsDefaultEnvironment;
        Bootstrap = new DefaultEnvironmentBootstrap(account.Api, device, settings, Context, isOnline, time: time, log: log);
        Bootstrap.Changed += ReloadCatalogs;
        _previousOnConnected = store.OnConnected;
        store.OnConnected = OnDaemonConnected;
        account.SignedInEvent += EnsureDefaultEnvironment;
        account.SessionEnded += OnSessionEnded;
        account.PropertyChanged += OnAccountChanged;
        _userId = account.User?.Id;

        var remote = store.Remote;
        remote.Settings = settings;
        remote.DeviceName = () => device.DisplayName;
        // A demo account never reaches a real daemon or relay.
        remote.Account = () => _acceptsDefaultEnvironment && account.IsSignedIn && account.User is { Id: > 0 } user
            ? new LocalRemoteAccount(user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), user.Email ?? user.Nickname ?? "D1V")
            : null;
        remote.UserToken = () => account.Api.Token;
        remote.UseAtRelay = hostId => CloudRelay.UseAsync(hostId, account.Api.Token);
    }

    public DefaultEnvironmentBootstrap Bootstrap { get; }

    /// <summary>
    /// Makes sure this device's default project is on the daemon. Does nothing until signed in,
    /// online and connected; called again by each of those events.
    /// </summary>
    public void EnsureDefaultEnvironment()
    {
        if (!_isOnline() || Context() is null) return;
        Bootstrap.Trigger();
    }

    /// <summary>Back online: catch up on the default environment and the plan.</summary>
    public void OnlineChanged(bool online)
    {
        if (!online || !_account.IsSignedIn) return;
        EnsureDefaultEnvironment();
        _ = _account.RefreshOnActivationAsync();
    }

    private DefaultEnvironmentBootstrap.Context? Context()
    {
        if (!_acceptsDefaultEnvironment || !_account.IsSignedIn || _account.User is not { Id: > 0 } user) return null;
        if (_store.Connection is not { IsConnected: true, DaemonVersion: { } version }) return null;
        return new DefaultEnvironmentBootstrap.Context(user.Id, _store.Client, version);
    }

    private void OnDaemonConnected()
    {
        _previousOnConnected?.Invoke();
        // Signed out while the daemon could not be reached: clear what it still has.
        if (_acceptsDefaultEnvironment && !_account.IsSignedIn) _ = Bootstrap.ClearPendingAsync(_store.Client);
        EnsureDefaultEnvironment();
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AccountStore.User) or null)) return;
        var id = _account.User?.Id;
        // The user arrived after the daemon answered: who the computer belongs to is checked again.
        if (id is > 0 && id != _userId && _store.Connection.IsConnected) _ = _store.Remote.RefreshAsync();
        if (id == _userId) return;
        _userId = id;
        if (id is not null) EnsureDefaultEnvironment();
    }

    private void OnSessionEnded(AccountSessionEnd end)
    {
        _userId = null;
        var remote = _acceptsDefaultEnvironment ? _store.Remote.SignOutAsync() : Task.CompletedTask;
        // Clear the daemon's default environment; the project and the device tag stay, so signing in again reuses it.
        var connected = _store.Connection.IsConnected;
        if (_acceptsDefaultEnvironment && !connected) Bootstrap.MarkClearPending();
        var clearing = Bootstrap.SignOutAsync(_acceptsDefaultEnvironment && connected ? _store.Client : null);
        _account.DelayNextSession(Task.WhenAll(remote, clearing));
    }

    /// <summary>The PAI provider's availability may have changed: read the model catalogues again.</summary>
    private void ReloadCatalogs() => _store.Dispatcher.Post(_store.ReloadCatalogs);

    public void Dispose()
    {
        if (_store.OnConnected == OnDaemonConnected) _store.OnConnected = _previousOnConnected;
        _account.SignedInEvent -= EnsureDefaultEnvironment;
        _account.SessionEnded -= OnSessionEnded;
        _account.PropertyChanged -= OnAccountChanged;
        Bootstrap.Changed -= ReloadCatalogs;
    }
}
