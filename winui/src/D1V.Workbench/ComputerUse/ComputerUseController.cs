using D1V.Core.Client;
using D1V.Core.ComputerUse;
using D1V.Core.Protocol;
using D1V.Core.Transport;
using D1V.Platform.ComputerUse;
using D1V.Platform.Security;
using Microsoft.UI.Dispatching;

namespace D1V.Workbench.ComputerUse;

/// <summary>
/// Computer use in the app: off until turned on in Settings; while on, a connection of its own
/// (client <c>app-computer</c>) registers the <c>computer_*</c> tools with the daemon, the access
/// question and the overlay are windows of D1V, and Esc stops. Create and use it on the UI thread.
/// </summary>
public sealed class ComputerUseController : IComputerUseSurface
{
    private const string Setting = "computer-use";

    private readonly DispatcherQueue _ui;
    private readonly Func<CancellationToken, Task<ILocalTransport>> _connector;
    private readonly ISecretStore _secrets;
    private readonly Func<string, LocalSessionState?> _state;
    private readonly string _clientVersion;
    private readonly Action<string> _log;
    private readonly WindowsComputerDriver _driver = new();
    private readonly ComputerUseProvider _provider;
    private readonly HashSet<string> _sessions = new(StringComparer.Ordinal);
    private readonly DispatcherQueueTimer _timer;
    private ComputerUseOverlay? _overlay;
    private LocalClient? _client;

    public ComputerUseController(DispatcherQueue ui, Func<CancellationToken, Task<ILocalTransport>> connector, ISecretStore secrets,
        Func<string, LocalSessionState?> state, Action<string> interrupt, string clientVersion, Action<string> log)
    {
        (_ui, _connector, _secrets, _state, _clientVersion, _log) = (ui, connector, secrets, state, clientVersion, log);
        _provider = new(_driver, this);
        _provider.Interrupt += session => _ui.TryEnqueue(() => interrupt(session));
        _provider.Activity.Changed += () => _ui.TryEnqueue(() => Guard(() => Sync()));
        // Turns end: their runs, the overlay and the Esc key go with them.
        _timer = ui.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => Guard(Refresh);
        if (Enabled) Start();
    }

    /// <summary>Kept in the app's protected store, so editing the settings file does not turn it on.</summary>
    public bool Enabled
    {
        get => _secrets.Get(Setting) == "on";
        set
        {
            if (value) _secrets.Set(Setting, "on");
            else _secrets.Delete(Setting);
            if (value) Start();
            else Stop();
        }
    }

    private void Start()
    {
        if (_client is not null) return;
        _provider.Enabled = true;
        var client = new LocalClient(token => _connector(token), clientName: "app-computer", clientVersion: _clientVersion);
        _client = client;
        client.SetProviderHandler((call, cancellationToken) =>
        {
            lock (_sessions) _sessions.Add(call.SessionId);
            return _provider.AnswerAsync(call, cancellationToken);
        });
        // Remembered by the client and sent again on every connection.
        _ = RegisterAsync(client);
        client.Start();
        _ = DrainAsync(client);
        _timer.Start();
    }

    private async Task RegisterAsync(LocalClient client)
    {
        try { await client.RegisterProviderAsync(ComputerUseRules.Registration); }
        catch (Exception e) { _log($"computer use: registration waits for the daemon ({e.GetType().Name})"); }
    }

    private async Task DrainAsync(LocalClient client)
    {
        try
        {
            await foreach (var note in client.Notifications.ReadAllAsync())
            {
                if (ReferenceEquals(client, _client) && client.State.Kind == LocalConnectionKind.Reconnecting) _provider.Activity.EndAll();
            }
        }
        catch (Exception e) { _log($"computer use: {e.Message}"); }
    }

    private void Stop()
    {
        _timer.Stop();
        _provider.Enabled = false;
        _client?.Stop();
        _client = null;
        Sync();
        _driver.Release();
    }

    private void Refresh()
    {
        string[] sessions;
        lock (_sessions) sessions = [.. _sessions];
        foreach (var session in sessions)
        {
            if (_state(session) is { } state) _provider.SessionChanged(session, state);
        }
        if (_client is { State.IsConnected: false }) _provider.Activity.EndAll();
    }

    /// <summary>The overlay and the Esc key exist exactly while something is in progress.</summary>
    private bool Sync()
    {
        var runs = _provider.Activity.Runs;
        if (runs.Count == 0 || _client is null)
        {
            _driver.ArmStopKey(null);
            var overlay = _overlay;
            _overlay = null;
            overlay?.Close();
            return false;
        }
        var armed = _driver.ArmStopKey(() => _ui.TryEnqueue(() => Guard(_provider.StopAll)));
        if (_overlay is null)
        {
            var created = new ComputerUseOverlay(_provider.Stop, _provider.Activity.Answer);
            // An overlay closed by anything but this class takes the work with it.
            created.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_overlay, created)) return;
                _overlay = null;
                _provider.StopAll();
            };
            _overlay = created;
        }
        _overlay.Show(runs, _driver.Window(runs[^1].Window));
        return armed;
    }

    public Task<bool> ArmAsync(CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ui.TryEnqueue(() =>
        {
            try { result.TrySetResult(Sync()); }
            catch (Exception e)
            {
                _log($"computer use overlay: {e.Message}");
                result.TrySetResult(false);
            }
        })) result.TrySetResult(false);
        return result.Task.WaitAsync(cancellationToken);
    }

    public Task<bool> AskAccessAsync(ComputerAccessRequest request, CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ComputerUseAccessWindow? window = null;
        var registration = cancellationToken.Register(() =>
        {
            result.TrySetResult(false);
            _ui.TryEnqueue(() => Guard(() => window?.Close()));
        });
        if (!_ui.TryEnqueue(() =>
        {
            try
            {
                if (result.Task.IsCompleted) return;
                window = new ComputerUseAccessWindow(request, allowed => result.TrySetResult(allowed));
                window.Activate();
            }
            catch (Exception e)
            {
                _log($"computer use access window: {e.Message}");
                result.TrySetResult(false);
            }
        })) result.TrySetResult(false);
        return Done();

        async Task<bool> Done()
        {
            using (registration) return await result.Task.ConfigureAwait(false);
        }
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception e) { _log($"computer use: {e.Message}"); }
    }
}
