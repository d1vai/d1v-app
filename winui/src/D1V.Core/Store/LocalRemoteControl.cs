using System.Net.Http.Headers;
using D1V.Core.Client;
using D1V.Core.Json;
using D1V.Core.Protocol;
using D1V.Core.Workbench;

namespace D1V.Core.Store;

// LocalRemote.swift: "Cloud Computer". Phones and tablets signed in to the same D1V account use this
// PC's local sessions through the relay. The daemon does the work; this app only turns it on, lets
// devices in and says what each may do.

/// <summary>The signed-in D1V user, as the daemon is told.</summary>
public sealed record LocalRemoteAccount(string Id, string Label);

/// <summary>What Cloud Computer is doing, as the account menu words it.</summary>
public enum CloudComputerState
{
    SignedOut, Off, Connecting, Ready,
    /// <summary>Devices are connected: <see cref="LocalRemoteControl.ConnectedCount"/>.</summary>
    Connected,
    /// <summary>A device is waiting to be allowed.</summary>
    Asking,
    Offline,
    /// <summary>The account's plan does not cover this PC: phones are refused.</summary>
    Paused,
    /// <summary>The relay no longer accepts this PC.</summary>
    Rejected,
}

/// <summary>Lives on the store's dispatcher thread; raises <see cref="Changed"/> there.</summary>
public sealed class LocalRemoteControl(LocalClient client, IUiDispatcher ui, TimeProvider? time = null)
{
    /// <summary>Set at sign-out until the daemon has forgotten the account's devices.</summary>
    public const string ForgetKey = "remote.forgetPending";
    /// <summary>The daemon registers with the relay before it answers <c>remote.enable</c>.</summary>
    private static readonly TimeSpan EnableTimeout = TimeSpan.FromSeconds(45);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private bool? _switching;
    /// <summary>Requests whose dialog was closed without an answer.</summary>
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    /// <summary>Requests answered here or past their time.</summary>
    private readonly HashSet<string> _gone = new(StringComparer.Ordinal);
    private bool _forgettingOtherAccount;
    private ITimer? _expiry;

    /// <summary>Null when nobody is signed in (or this daemon must not be told who is).</summary>
    public Func<LocalRemoteAccount?> Account { get; set; } = () => null;
    /// <summary>The login token, read only for <c>remote.enable</c>.</summary>
    public Func<string?> UserToken { get; set; } = () => null;
    /// <summary>This PC's name as phones show it.</summary>
    public Func<string> DeviceName { get; set; } = () => Environment.MachineName;
    /// <summary>Puts a computer first at the relay, so the plan covers it. Null without a relay.</summary>
    public Func<string, Task>? UseAtRelay { get; set; }
    public ISettingsStore? Settings { get; set; }

    public LocalRemoteStatus? Status { get; private set; }
    /// <summary>False once the daemon answered <c>method_not_found</c> (an older one): the feature is hidden.</summary>
    public bool IsSupported { get; private set; } = true;
    public string? Error { get; private set; }
    public bool IsSwitchingComputer { get; private set; }

    public event Action? Changed;

    /// <summary>The switch turned Cloud Computer on for the first time on this PC (to say what to do next).</summary>
    public event Action? FirstTurnedOn;

    private const string HintKey = "remote.hintShown";

    // MARK: Derived

    public bool IsOn => _switching ?? Status?.Enabled ?? false;
    public bool IsSwitching => _switching is not null;
    public bool IsSignedIn => Account() is not null;
    public bool IsPaused => IsSignedIn && IsOn && Status?.Paused == true;
    /// <summary>The switch can be used: somebody is signed in and the daemon has answered.</summary>
    public bool CanSwitch => IsSignedIn && Status is not null && !IsSwitching;
    public int ConnectedCount => Status?.Devices.Count(d => d.Online) ?? 0;

    /// <summary>Requests still waiting for an answer, in the daemon's order.</summary>
    public IReadOnlyList<LocalRemoteRequest> Requests =>
        !IsOn || Status is null ? [] : Status.Requests.Where(r => !_gone.Contains(r.RequestId) && !r.IsExpired(_time.GetUtcNow())).ToList();

    /// <summary>The request the dialog shows: the first one not closed without an answer.</summary>
    public LocalRemoteRequest? PresentedRequest => Requests.FirstOrDefault(r => !_dismissed.Contains(r.RequestId));

    public CloudComputerState State
    {
        get
        {
            if (!IsSignedIn) return CloudComputerState.SignedOut;
            if (!IsOn) return CloudComputerState.Off;
            if (Requests.Count > 0) return CloudComputerState.Asking;
            if (_switching == true) return CloudComputerState.Connecting;
            return Status?.Connection switch
            {
                LocalRemoteConnection.Online when Status.Paused => CloudComputerState.Paused,
                LocalRemoteConnection.Online => ConnectedCount > 0 ? CloudComputerState.Connected : CloudComputerState.Ready,
                LocalRemoteConnection.Offline => CloudComputerState.Offline,
                LocalRemoteConnection.Rejected => CloudComputerState.Rejected,
                _ => CloudComputerState.Connecting,
            };
        }
    }

    // MARK: From the daemon

    public async Task RefreshAsync()
    {
        try
        {
            var forget = Settings?.Get(ForgetKey) == "true";
            var status = await (forget ? DisableAsync(forget: true) : CallAsync(LocalMethod.RemoteStatus, w => { })).ConfigureAwait(false);
            await ui.SwitchTo();
            if (forget) Settings?.Set(ForgetKey, null);
            IsSupported = true;
            Apply(status);
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            if (!error.IsMethodNotFound()) return;
            IsSupported = false;
            Settings?.Set(ForgetKey, null);
            Changed?.Invoke();
        }
    }

    public void Apply(LocalRemoteStatus next)
    {
        // Another account's computer is never shown as this user's: forget it.
        if (Account() is { } account && next.AccountId is { } owner && owner != account.Id)
        {
            Status = null;
            Changed?.Invoke();
            if (_forgettingOtherAccount) return;
            _forgettingOtherAccount = true;
            _ = ForgetOtherAsync();
            return;
        }
        Status = next;
        Track(next);
        Changed?.Invoke();
    }

    private async Task ForgetOtherAsync()
    {
        try
        {
            var status = await DisableAsync(forget: true).ConfigureAwait(false);
            await ui.SwitchTo();
            _forgettingOtherAccount = false;
            Apply(status);
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            _forgettingOtherAccount = false;
            Fail(error);
        }
    }

    /// <summary>Forgets requests that went away and waits for the next expiry.</summary>
    private void Track(LocalRemoteStatus next)
    {
        var now = _time.GetUtcNow();
        var waiting = next.Enabled ? next.Requests.Where(r => !r.IsExpired(now)).ToList() : [];
        var ids = waiting.Select(r => r.RequestId).ToHashSet(StringComparer.Ordinal);
        _dismissed.IntersectWith(ids);
        _gone.IntersectWith(ids);
        _expiry?.Dispose();
        _expiry = null;
        var first = waiting.Where(r => r.ExpiresAt > 0).Select(r => r.ExpiresAt).DefaultIfEmpty(0).Min();
        if (first == 0) return;
        var delay = TimeSpan.FromMilliseconds(Math.Max(first - now.ToUnixTimeMilliseconds(), 0) + 50);
        _expiry = _time.CreateTimer(_ => ui.Post(() =>
        {
            if (Status is not { } status) return;
            Track(status);
            Changed?.Invoke();
        }), null, delay, System.Threading.Timeout.InfiniteTimeSpan);
    }

    // MARK: Actions

    /// <summary>Turns the switch at once and puts it back when the daemon refuses.</summary>
    public async Task SetEnabledAsync(bool enabled)
    {
        if (_switching is not null) return;
        LocalRemoteEnableParams? parameters = null;
        if (enabled)
        {
            if (Account() is not { } account || UserToken() is not { Length: > 0 } token) return;
            parameters = new(token, account.Id, account.Label, DeviceName());
            Settings?.Set(ForgetKey, null);
        }
        _switching = enabled;
        Error = null;
        Changed?.Invoke();
        try
        {
            var status = await (parameters is not null
                ? client.CallAsync<LocalRemoteEnableParams, LocalRemoteStatus>(LocalMethod.RemoteEnable, parameters, EnableTimeout)
                : DisableAsync(forget: false)).ConfigureAwait(false);
            await ui.SwitchTo();
            _switching = null;
            Apply(status);
            if (parameters is not null && status.Enabled && Settings is { } settings && settings.Get(HintKey) is null)
            {
                settings.Set(HintKey, "true");
                FirstTurnedOn?.Invoke();
            }
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            _switching = null;
            Fail(error);
        }
    }

    /// <summary>
    /// Signing out: closes everything and forgets the devices. When the daemon cannot be reached now,
    /// the next <see cref="RefreshAsync"/> does it.
    /// </summary>
    public async Task SignOutAsync()
    {
        Settings?.Set(ForgetKey, "true");
        Status = null;
        _expiry?.Dispose();
        Changed?.Invoke();
        try
        {
            await DisableAsync(forget: true).ConfigureAwait(false);
            await ui.SwitchTo();
            Settings?.Set(ForgetKey, null);
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            if (error.IsMethodNotFound()) Settings?.Set(ForgetKey, null);
        }
    }

    /// <summary>Makes this PC one of the computers the plan covers.</summary>
    public async Task UseThisComputerAsync()
    {
        if (IsSwitchingComputer || UseAtRelay is null || Status?.HostId is not { Length: > 0 } hostId) return;
        IsSwitchingComputer = true;
        Error = null;
        Changed?.Invoke();
        try
        {
            await UseAtRelay(hostId).ConfigureAwait(false);
            await ui.SwitchTo();
            // The daemon's own word follows.
            if (Status is { } status) Status = status with { Paused = false };
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            Error = error.Message;
        }
        IsSwitchingComputer = false;
        Changed?.Invoke();
    }

    public Task SetKeepAwakeAsync(bool keepAwake) => ChangeAsync(
        s => s with { KeepAwake = keepAwake },
        LocalMethod.RemoteSet, w => w.WriteBoolean("keep_awake", keepAwake));

    public Task SetAccessAsync(string deviceId, LocalRemoteAccess access) => ChangeAsync(
        s => s with { Devices = s.Devices.Select(d => d.DeviceId == deviceId ? d with { Access = access } : d).ToValueList() },
        LocalMethod.RemoteUpdateDevice, w => { w.WriteString("device_id", deviceId); w.WriteString("access", Wire(access)); });

    public Task RemoveAsync(string deviceId) => ChangeAsync(
        s => s with { Devices = s.Devices.Where(d => d.DeviceId != deviceId).ToValueList() },
        LocalMethod.RemoteRemoveDevice, w => w.WriteString("device_id", deviceId));

    public async Task RespondAsync(string requestId, bool allow, LocalRemoteAccess access = LocalRemoteAccess.Control)
    {
        _gone.Add(requestId);
        Error = null;
        Changed?.Invoke();
        try
        {
            var status = await CallAsync(LocalMethod.RemoteRespond, w =>
            {
                w.WriteString("request_id", requestId);
                w.WriteBoolean("allow", allow);
                if (allow) w.WriteString("access", Wire(access));
            }).ConfigureAwait(false);
            await ui.SwitchTo();
            Apply(status);
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            _gone.Remove(requestId);
            Fail(error);
            // It may have expired or been answered elsewhere.
            await RefreshAsync();
        }
    }

    /// <summary>Closes the dialog without answering; the request stays in the menu and the settings.</summary>
    public void Dismiss(string requestId)
    {
        if (_dismissed.Add(requestId)) Changed?.Invoke();
    }

    /// <summary>Shows the dialog of a waiting request again.</summary>
    public void Show(string requestId)
    {
        if (_dismissed.Remove(requestId)) Changed?.Invoke();
    }

    /// <summary>Changes what is shown at once, sends it, and puts it back when the daemon refuses.</summary>
    private async Task ChangeAsync(Func<LocalRemoteStatus, LocalRemoteStatus> edit, string method, Action<System.Text.Json.Utf8JsonWriter> write)
    {
        if (Status is not { } before) return;
        Error = null;
        Status = edit(before);
        Changed?.Invoke();
        try
        {
            var status = await CallAsync(method, write).ConfigureAwait(false);
            await ui.SwitchTo();
            Apply(status);
        }
        catch (Exception error)
        {
            await ui.SwitchTo();
            Status = before;
            Fail(error);
        }
    }

    private Task<LocalRemoteStatus> DisableAsync(bool forget) => CallAsync(LocalMethod.RemoteDisable, w => w.WriteBoolean("forget", forget));

    private Task<LocalRemoteStatus> CallAsync(string method, Action<System.Text.Json.Utf8JsonWriter> write) =>
        client.CallAsync<LocalRemoteStatus>(method, w => { w.WriteStartObject(); write(w); w.WriteEndObject(); });

    private static string Wire(LocalRemoteAccess access) => access.ToString().ToLowerInvariant();

    private void Fail(Exception error)
    {
        Error = error is LocalClientException { Rpc.Message: { Length: > 0 } message } ? message : error.Message;
        Changed?.Invoke();
    }
}

/// <summary>The one relay call the daemon has none for: which computer the plan covers.</summary>
public static class CloudRelay
{
    public const string DefaultUrl = "https://relay.d1v.ai";

    /// <param name="token">The signed-in user's token; sent to the relay and nowhere it points to.</param>
    public static async Task UseAsync(string hostId, string? token, string? url = null)
    {
        url ??= Environment.GetEnvironmentVariable("D1V_RELAY_URL");
        url = (string.IsNullOrWhiteSpace(url) ? DefaultUrl : url).TrimEnd('/');
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/v1/hosts/{Uri.EscapeDataString(hostId)}/use");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
