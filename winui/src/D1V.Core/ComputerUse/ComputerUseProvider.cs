using D1V.Core.Json;
using D1V.Core.Localization;
using D1V.Core.Protocol;

namespace D1V.Core.ComputerUse;

/// <summary>A question only the person at this PC can answer: may this session use an app?</summary>
public sealed record ComputerAccessRequest(string SessionId, string AppName, string Program, string? ReadOnlyReason, string Reason);

/// <summary>The app's own UI. Nothing remote and no toast answers through it.</summary>
public interface IComputerUseSurface
{
    /// <summary>Shows the dialog on this PC and waits; cancelled means no.</summary>
    Task<bool> AskAccessAsync(ComputerAccessRequest request, CancellationToken cancellationToken);
    /// <summary>Makes sure the overlay with Stop is up and Esc is caught; false means nothing may be sent.</summary>
    Task<bool> ArmAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Answers the daemon's <c>computer_*</c> calls (ComputerUseProvider.swift). Off until
/// <see cref="Enabled"/>. Access is per app and per session: <c>computer_request_access</c> asks the
/// user on this PC, and every other tool refuses an app the session was not granted.
/// </summary>
public sealed class ComputerUseProvider
{
    /// <summary>The daemon gives up on a call after 120 s.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(100);
    private const string Stopped = "Stopped by the user.";
    private const string Off = "Computer use is turned off in D1V Settings on this PC.";

    private readonly IComputerDriver _driver;
    private readonly IComputerUseSurface _surface;
    private readonly TimeSpan _budget;
    private readonly ComputerUseEngine _engine;
    private readonly object _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _cancel = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _working = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _acting = new(1, 1);
    private readonly SemaphoreSlim _asking = new(1, 1);
    private bool _enabled;

    public ComputerUseProvider(IComputerDriver driver, IComputerUseSurface surface, ComputerTiming? timing = null, TimeSpan? budget = null)
    {
        _driver = driver;
        _surface = surface;
        _budget = budget ?? CallBudget;
        _engine = new(driver, Grants, timing);
    }

    public ComputerGrants Grants { get; } = new();
    public ComputerActivity Activity { get; } = new();

    /// <summary>The user stopped a session: the app interrupts its turn.</summary>
    public event Action<string>? Interrupt;

    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            lock (_gate)
            {
                if (_enabled == value) return;
                _enabled = value;
            }
            if (value) return;
            CancelCalls(null);
            Activity.EndAll();
            Grants.Clear();
        }
    }

    // MARK: Stop

    /// <summary>Stops one session's work here: the running call, the queued ones and the turn.</summary>
    public void Stop(string session)
    {
        lock (_gate) _stopped.Add(session);
        CancelCalls(session);
        Activity.End(session);
        Interrupt?.Invoke(session);
    }

    /// <summary>Esc: everything.</summary>
    public void StopAll()
    {
        string[] sessions;
        lock (_gate) sessions = _cancel.Keys.Union(Activity.Runs.Select(r => r.SessionId)).ToArray();
        foreach (var session in sessions) Stop(session);
    }

    private void CancelCalls(string? session)
    {
        CancellationTokenSource[] sources;
        lock (_gate)
        {
            var keys = session is null ? _cancel.Keys.ToArray() : [session];
            sources = keys.Select(k => _cancel.Remove(k, out var s) ? s : null).OfType<CancellationTokenSource>().ToArray();
        }
        foreach (var source in sources) source.Cancel();
    }

    /// <summary>The daemon's view of a session: an ended turn ends the runs; an archived session loses its grants.</summary>
    public void SessionChanged(string session, LocalSessionState state)
    {
        var working = state is LocalSessionState.Running or LocalSessionState.Waiting;
        lock (_gate)
        {
            if (!working || (_working.TryGetValue(session, out var was) && !was)) _stopped.Remove(session);
            _working[session] = working;
        }
        if (working) return;
        Activity.End(session);
        if (state != LocalSessionState.Archived) return;
        Grants.Forget(session);
        _engine.Forget(session);
    }

    // MARK: Calls

    public async Task<LocalProviderResult> AnswerAsync(LocalProviderCall call, CancellationToken cancellationToken)
    {
        CancellationToken session;
        lock (_gate)
        {
            if (!_enabled) return new(false, Off);
            if (_stopped.Contains(call.SessionId)) return new(false, Stopped);
            if (!_cancel.TryGetValue(call.SessionId, out var source)) _cancel[call.SessionId] = source = new();
            session = source.Token;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return call.Tool switch
            {
                ComputerUseRules.ListApps => ListApps(call),
                ComputerUseRules.RequestAccess => await RequestAccessAsync(call, linked.Token).ConfigureAwait(false),
                ComputerUseRules.Snapshot => await SnapshotAsync(call, linked.Token).ConfigureAwait(false),
                ComputerUseRules.Screenshot => await ScreenshotAsync(call, linked.Token).ConfigureAwait(false),
                ComputerUseRules.Act => await ActAsync(call, linked.Token).ConfigureAwait(false),
                _ => new(false, $"Unknown tool {call.Tool}."),
            };
        }
        catch (ComputerUseException e) { return new(false, e.Message); }
        catch (OperationCanceledException) { return new(false, Stopped); }
        catch (Exception e) { return new(false, $"{call.Tool} failed: {e.Message}"); }
    }

    private sealed record App(ComputerAppIdentity Identity, IReadOnlyList<ComputerWindow> Windows);

    private List<App> RunningApps() => _driver.Windows()
        .GroupBy(w => w.App.GrantKey, StringComparer.Ordinal)
        .Select(g => new App(g.First().App, g.ToList()))
        .ToList();

    private static App? Find(List<App> apps, string name)
    {
        var wanted = name.Trim();
        bool Exe(App a, string value) => a.Identity.ExeName.Equals(value, StringComparison.OrdinalIgnoreCase);
        return apps.FirstOrDefault(a => Exe(a, wanted) || Exe(a, wanted + ".exe"))
            ?? apps.FirstOrDefault(a => a.Identity.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            ?? (wanted.Length >= 3 ? apps.FirstOrDefault(a => a.Identity.Name.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)) : null);
    }

    private LocalProviderResult ListApps(LocalProviderCall call)
    {
        var lines = new List<string>();
        if (_driver.SecureDesktop) lines.Add("A Windows security prompt or the lock screen is showing; nothing can be used until it is closed.");
        lines.Add("Apps running on this PC:");
        var front = _driver.ForegroundWindow;
        foreach (var app in RunningApps())
        {
            var policy = ComputerAppPolicy.Of(app.Identity);
            var granted = Grants.Allows(call.SessionId, app.Identity);
            var access = policy.Access switch
            {
                ComputerAccess.Blocked => $"not available: {policy.Reason}",
                ComputerAccess.ReadOnly => granted ? $"granted, read only ({policy.Reason})" : $"read only once granted ({policy.Reason})",
                _ => granted ? "granted" : "needs computer_request_access",
            };
            var line = $"- {app.Identity.Name} ({app.Identity.ExeName}) — {access}";
            if (app.Windows.Any(w => w.Handle == front)) line += " — in front";
            // Titles of apps that are never read (a password manager's) stay on this PC.
            if (policy.Access != ComputerAccess.Blocked)
                line += "\n  windows: " + string.Join(", ", app.Windows.Select((w, i) =>
                    ComputerAppPolicy.Of(w).Access == ComputerAccess.Blocked ? $"{i}: (not available)" : $"{i}: “{w.Title}”"));
            lines.Add(line);
        }
        lines.Add("Apps that are installed but not running can be granted by name and started with computer_act action \"launch\".");
        return new(true, string.Join("\n", lines));
    }

    private async Task<LocalProviderResult> RequestAccessAsync(LocalProviderCall call, CancellationToken cancellationToken)
    {
        var names = call.Arguments["apps"]?.ArrayValue?.Select(v => v.StringValue).OfType<string>().ToList()
            ?? (call.Arguments["app"]?.StringValue is { } one ? [one] : []);
        if (names.Count == 0) throw ComputerUseException.Invalid("Give `apps`, a list of app names or program names.");
        var reason = call.Arguments["reason"]?.StringValue ?? "";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_budget);
        var lines = new List<string>();
        foreach (var name in names)
        {
            var app = Find(RunningApps(), name)?.Identity ?? _driver.FindInstalled(name.Trim())?.App;
            if (app is null) { lines.Add($"- {name}: no such app is running or installed."); continue; }
            var policy = ComputerAppPolicy.Of(app);
            if (policy.Access == ComputerAccess.Blocked) { lines.Add($"- {app.Name}: not available. {policy.Reason}"); continue; }
            var readOnly = policy.Access == ComputerAccess.ReadOnly ? policy.Reason : null;
            if (!Grants.Allows(call.SessionId, app))
            {
                var allowed = false;
                try
                {
                    await _asking.WaitAsync(deadline.Token).ConfigureAwait(false);
                    try
                    {
                        allowed = await _surface.AskAccessAsync(new(call.SessionId, app.Name, app.ExePath, readOnly, reason), deadline.Token)
                            .ConfigureAwait(false);
                        // An answer that comes after Stop or after the call ran out grants nothing.
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                    finally { _asking.Release(); }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { allowed = false; }
                if (!allowed) { lines.Add($"- {app.Name}: the user did not allow it. Do not try it another way; ask them."); continue; }
                Grants.Grant(call.SessionId, app);
            }
            lines.Add(readOnly is null ? $"- {app.Name}: granted for this session." : $"- {app.Name}: granted to read only. {readOnly}");
        }
        return new(true, string.Join("\n", lines));
    }

    private static string AppName(LocalProviderCall call) =>
        call.Arguments["app"]?.StringValue?.Trim() is { Length: > 0 } name
            ? name
            : throw ComputerUseException.Invalid("Give `app`: a name from computer_list_apps or a program name.");

    private void RequireGrant(string session, ComputerAppIdentity app)
    {
        var policy = ComputerAppPolicy.Of(app);
        if (policy.Access == ComputerAccess.Blocked) throw ComputerUseException.Refused(policy.Reason);
        if (!Grants.Allows(session, app))
            throw ComputerUseException.Refused($"This session may not use {app.Name} yet. Call computer_request_access with apps [\"{app.Name}\"] first.");
    }

    /// <summary>The running app a call names, after checking it may be used.</summary>
    private App GrantedApp(LocalProviderCall call)
    {
        var name = AppName(call);
        if (Find(RunningApps(), name) is not { } app)
        {
            throw ComputerUseException.Failed(_driver.FindInstalled(name) is not null
                ? $"{name} is not running. Start it with computer_act action \"launch\"."
                : $"No app named “{name}” is running. Use computer_list_apps.");
        }
        RequireGrant(call.SessionId, app.Identity);
        return app;
    }

    /// <summary>The window a call means: by index, by title, else the one in front or the first shown.</summary>
    private ComputerTarget Target(LocalProviderCall call, App app, CancellationToken cancellationToken)
    {
        var selector = call.Arguments["window"]?.StringValue?.Trim();
        var windows = app.Windows;
        ComputerWindow? window;
        if (!string.IsNullOrEmpty(selector))
        {
            window = int.TryParse(selector, out var index) && index >= 0 && index < windows.Count
                ? windows[index]
                : windows.FirstOrDefault(w => w.Title.Equals(selector, StringComparison.OrdinalIgnoreCase))
                    ?? windows.FirstOrDefault(w => w.Title.Contains(selector, StringComparison.OrdinalIgnoreCase));
            if (window is null)
                throw ComputerUseException.Failed($"No window “{selector}”. Windows: {string.Join("; ", windows.Select((w, i) => $"{i}: {w.Title}"))}.");
        }
        else
        {
            window = windows.FirstOrDefault(w => w.Handle == _driver.ForegroundWindow)
                ?? windows.FirstOrDefault(w => !w.IsMinimized) ?? windows.FirstOrDefault()
                ?? throw ComputerUseException.Failed("The app has no open window.");
        }
        return new(call.SessionId, window.Handle, window.ProcessId, window.App, cancellationToken);
    }

    private Guid Begin(ComputerTarget target, string label)
    {
        // A refusal (a blocked window) shows nothing: the run only starts for a window that may be read.
        _engine.Check(target, acting: false);
        return Activity.Step(target.Session, target.App.Name, target.Window, label);
    }

    private static string Describe(ComputerImageGeometry geometry) =>
        $"The picture is {geometry.ImageWidth}×{geometry.ImageHeight} pixels; x,y for computer_act are in these pixels from the window's top-left.";

    private async Task<LocalProviderResult> SnapshotAsync(LocalProviderCall call, CancellationToken cancellationToken)
    {
        var target = Target(call, GrantedApp(call), cancellationToken);
        Begin(target, L.T("Reading the window"));
        var text = _engine.Snapshot(target, call.Arguments["query"]?.StringValue, call.Arguments["full"]?.BoolValue == true);
        var output = ComputerUseRules.Wrap(target.App.Name, text);
        if (call.Arguments["screenshot"]?.BoolValue != true) return new(true, output);
        var shot = await _engine.CaptureAsync(target).ConfigureAwait(false);
        return new(true, output + "\n" + Describe(shot.Geometry), Convert.ToBase64String(shot.Jpeg), "image/jpeg");
    }

    private async Task<LocalProviderResult> ScreenshotAsync(LocalProviderCall call, CancellationToken cancellationToken)
    {
        var target = Target(call, GrantedApp(call), cancellationToken);
        Begin(target, L.T("Looking at the window"));
        var shot = await _engine.CaptureAsync(target).ConfigureAwait(false);
        return new(true, $"Screenshot of {target.App.Name} — “{shot.Title}”. " + Describe(shot.Geometry),
            Convert.ToBase64String(shot.Jpeg), "image/jpeg");
    }

    private async Task<LocalProviderResult> ActAsync(LocalProviderCall call, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _budget;
        var actions = ComputerAction.Parse(call.Arguments);
        // One call at a time has the mouse and keyboard; a stopped one never starts from the queue.
        await _acting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var app = actions[0].Kind == ComputerActionKind.Launch && Find(RunningApps(), AppName(call)) is null
                ? await LaunchAsync(call, cancellationToken).ConfigureAwait(false)
                : GrantedApp(call);
            var policy = ComputerAppPolicy.Of(app.Identity);
            if (policy.Access == ComputerAccess.ReadOnly && actions.Any(a => a.Acts))
                throw ComputerUseException.Refused($"{app.Identity.Name} is only read, not operated. {policy.Reason}");
            var target = Target(call, app, cancellationToken);
            var run = Begin(target, actions[0].Label(null));
            if (actions.Any(a => a.Acts && a.Kind != ComputerActionKind.Launch) && !await _surface.ArmAsync(cancellationToken).ConfigureAwait(false))
            {
                Activity.End(call.SessionId);
                throw ComputerUseException.Refused("D1V could not show its Stop button and Esc key, so nothing was sent.");
            }
            return await RunAsync(actions, target, run, deadline).ConfigureAwait(false);
        }
        finally { _acting.Release(); }
    }

    private async Task<App> LaunchAsync(LocalProviderCall call, CancellationToken cancellationToken)
    {
        var name = AppName(call);
        var installed = _driver.FindInstalled(name)
            ?? throw ComputerUseException.Failed($"No app named “{name}” is installed.");
        RequireGrant(call.SessionId, installed.App);
        cancellationToken.ThrowIfCancellationRequested();
        _driver.Launch(installed);
        // Give it a moment to put up a window.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (RunningApps().FirstOrDefault(a => a.Identity.GrantKey == installed.App.GrantKey) is { } app) return app;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        throw ComputerUseException.Failed($"{installed.App.Name} was started but shows no window yet. Use computer_list_apps.");
    }

    private async Task<LocalProviderResult> RunAsync(IReadOnlyList<ComputerAction> actions, ComputerTarget target, Guid run, DateTime deadline)
    {
        var lines = new List<string>();
        // What was done so far, and why the rest was not: the model must not repeat the first part.
        LocalProviderResult StoppedAt(int index, string reason, bool ok = false)
        {
            var note = actions.Count > 1 && index < actions.Count ? $" Actions {index + 1} to {actions.Count} were not run." : "";
            return new(ok, string.Join("\n", lines.Append(reason + note)));
        }
        for (var index = 0; index < actions.Count; index++)
        {
            var action = actions[index];
            Activity.SetLabel(run, action.Label(null));
            if (!Activity.IsActive(run) || target.Cancellation.IsCancellationRequested) return StoppedAt(index, Stopped);
            if (DateTime.UtcNow >= deadline) return StoppedAt(index, "Out of time for one call.");
            try
            {
                ComputerActionResult result;
                var current = target;
                while (true)
                {
                    try
                    {
                        result = await _engine.PerformAsync(current, action).ConfigureAwait(false);
                        break;
                    }
                    catch (ComputerConfirmationRequired prompt) when (current.Approved != prompt.Identity)
                    {
                        var allowed = await Activity.ConfirmAsync(run, prompt.Action, deadline - DateTime.UtcNow, target.Cancellation).ConfigureAwait(false);
                        if (!allowed || !Activity.IsActive(run))
                            throw ComputerUseException.Refused($"The user did not allow “{prompt.Action}”. Do not try it another way; ask them.");
                        current = target with { Approved = prompt.Identity };
                    }
                }
                if (result.TargetName is { } name) Activity.SetLabel(run, action.Label(name));
                lines.Add(actions.Count == 1 ? result.Output : $"{index + 1}. {result.Output}");
                if (index + 1 < actions.Count && result.State == ComputerResultState.Unconfirmed)
                    return StoppedAt(index + 1, "Paused: take a computer_snapshot to see whether that worked.", ok: true);
            }
            catch (ComputerConfirmationRequired)
            {
                return StoppedAt(index, "The window changed while asking; nothing was done. Take a new computer_snapshot.");
            }
            catch (ComputerUseException e)
            {
                if (actions.Count == 1) return StoppedAt(index, e.Message);
                lines.Add($"{index + 1}. Failed: {e.Message}");
                return StoppedAt(index + 1, "Stopped at the failure.");
            }
            catch (OperationCanceledException)
            {
                return StoppedAt(index, Stopped);
            }
        }
        lines.Add("Take a new computer_snapshot to see the result.");
        return new(true, string.Join("\n", lines));
    }
}
