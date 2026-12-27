using D1V.Core.Workbench;

namespace D1V.Core.Android;

/// <summary>What the Android pane needs from the PC.</summary>
public interface IAndroidHost
{
    /// <summary>False on a PC Google ships no emulator for (ARM64 Windows).</summary>
    bool Supported { get; }
    /// <summary>The most complete SDK found, looking in <paramref name="chosenFolder"/> first; null when there is none.</summary>
    AndroidSdk? Locate(string? chosenFolder);
    /// <summary>The SDK to complete: the one found, or where a new one goes.</summary>
    AndroidSdk InstallTarget(string? chosenFolder);
    IReadOnlyList<AndroidEmulator> Running();
    /// <summary>Whether Windows lets the emulator use the processor's virtualization.</summary>
    Task<bool> AcceleratedAsync(AndroidSdk sdk);
    /// <summary>Starts a device without a window of its own; it goes on when D1V closes. Returns whether it has exited since.</summary>
    Func<bool> Start(string name, AndroidSdk sdk, bool softwareGraphics);
    Task StopAsync(AndroidSdk sdk, AndroidEmulator device);
    IAndroidConnection Connect(AndroidEmulator device);
}

public sealed record AndroidDevice(string Name, AndroidEmulator? Running)
{
    /// <summary>The names files are given, as people read them.</summary>
    public string Title => Name.Replace('_', ' ');
}

public enum AndroidStartError { None, Failed, NoAcceleration }

/// <summary>
/// What the Android tab shows: what is installed, the devices, and the screen of the chosen one
/// (AndroidEmulatorFeed.swift). Watches only while attached; the emulator itself goes on without
/// it. Use it from the UI thread: its events are raised there.
/// </summary>
public sealed class AndroidFeed(IAndroidHost host, ISettingsStore settings, string sessionId, TimeProvider? time = null)
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(120);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private CancellationTokenSource? _work;
    private (string Name, DateTimeOffset Since, Func<bool> Exited, bool Software)? _starting;
    private bool _startPending;

    public bool Loading { get; private set; } = true;
    public bool Supported => host.Supported;
    public AndroidSdk? Sdk { get; private set; }
    public IReadOnlySet<AndroidComponent> Missing { get; private set; } = new HashSet<AndroidComponent>();
    public IReadOnlyList<AndroidDevice> Devices { get; private set; } = [];
    public string? Selected { get; private set; }
    public IAndroidConnection? Connection { get; private set; }
    public int Rotation { get; private set; }
    /// <summary>False while Android itself still starts.</summary>
    public bool Booted { get; private set; }
    /// <summary>The device we started, until it shows up.</summary>
    public string? Starting => _starting?.Name;
    public AndroidStartError StartError { get; private set; }
    public bool HasFrame { get; private set; }

    public AndroidDevice? Device => Devices.FirstOrDefault(d => d.Name == Selected);
    /// <summary>An emulator that runs can be shown whatever else is missing.</summary>
    public bool NeedsSetup => !Loading && Missing.Count > 0 && Devices.All(d => d.Running is null);

    public event Action? Changed;
    public event Action<AndroidFrame>? FrameArrived;

    private string DeviceKey => "android.device." + sessionId;
    private string? ChosenFolder => settings.Get(AndroidSdk.FolderKey);

    public void Attach()
    {
        if (_work is not null) return;
        Selected ??= settings.Get(DeviceKey);
        Restart();
    }

    public void Detach()
    {
        _work?.Cancel();
        _work = null;
        Disconnect();
    }

    public void Choose(string name)
    {
        settings.Set(DeviceKey, name);
        if (Selected == name) return;
        Selected = name;
        StartError = AndroidStartError.None;
        Restart();
        Changed?.Invoke();
    }

    /// <summary>Takes a folder the user chose; false when there is no Android SDK in it.</summary>
    public bool ChooseFolder(string folder)
    {
        if (AndroidSdk.Locate([folder], "") is null) return false;
        settings.Set(AndroidSdk.FolderKey, folder);
        Restart();
        return true;
    }

    /// <summary>Looks again at once, after something was installed or a folder was chosen.</summary>
    public void Restart(bool startingDevice = false)
    {
        _work?.Cancel();
        var shown = Connection is not null;
        Disconnect();
        if (shown) Changed?.Invoke();
        _startPending |= startingDevice;
        var work = _work = new CancellationTokenSource();
        _ = WatchAsync(work.Token);
    }

    /// <summary>Creates another phone on the installed image and shows it.</summary>
    public async Task CreateDeviceAsync()
    {
        if (Sdk is not { } sdk) return;
        try
        {
            var name = await Task.Run(sdk.CreateDevice);
            Choose(name);
            Restart();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StartError = AndroidStartError.Failed;
            Changed?.Invoke();
        }
    }

    public async Task StartAsync()
    {
        if (Sdk is not { } sdk || Device is not { Running: null } device || _starting is not null) return;
        StartError = AndroidStartError.None;
        // Held while Windows is asked, so that a second click does not start a second one.
        _starting = (device.Name, _time.GetUtcNow(), () => false, false);
        Changed?.Invoke();
        if (!await host.AcceleratedAsync(sdk))
        {
            _starting = null;
            StartError = AndroidStartError.NoAcceleration;
        }
        else Launch(device.Name, sdk, software: false);
        Changed?.Invoke();
    }

    private void Launch(string name, AndroidSdk sdk, bool software)
    {
        try { _starting = (name, _time.GetUtcNow(), host.Start(name, sdk, software), software); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _starting = null;
            StartError = AndroidStartError.Failed;
        }
    }

    public async Task StopAsync()
    {
        if (Sdk is not { } sdk || Device?.Running is not { } running) return;
        await host.StopAsync(sdk, running);
        if (_work is not null) Restart();
    }

    private void Disconnect()
    {
        Connection?.Dispose();
        Connection = null;
        Booted = false;
        HasFrame = false;
        Rotation = 0;
    }

    private async Task WatchAsync(CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await RefreshAsync(cancellation);
                if (cancellation.IsCancellationRequested) return;
                if (_startPending)
                {
                    _startPending = false;
                    await StartAsync();
                }
                if (Device?.Running is { } running) await ShowAsync(running, cancellation);
                await Task.Delay(TimeSpan.FromSeconds(_starting is null ? 2 : 1), _time, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    internal async Task RefreshAsync(CancellationToken cancellation)
    {
        var chosen = ChosenFolder;
        var (sdk, missing, devices) = await Task.Run(() =>
        {
            var sdk = host.Locate(chosen);
            var running = host.Running();
            var devices = (sdk?.Devices() ?? []).Select(name => new AndroidDevice(name, running.FirstOrDefault(r => r.Name == name))).ToList();
            devices.AddRange(running.Where(r => devices.All(d => d.Name != r.Name)).Select(r => new AndroidDevice(r.Name, r)));
            return (sdk, sdk?.Missing() ?? Enum.GetValues<AndroidComponent>().ToHashSet(), devices);
        }, cancellation);
        if (cancellation.IsCancellationRequested) return;

        var before = (Loading, Sdk, Selected, Starting, StartError);
        var changed = !Missing.SetEquals(missing) || !Devices.SequenceEqual(devices);
        Sdk = sdk;
        Missing = missing;
        Devices = devices;
        Loading = false;
        if (Device is null || (Device.Running is null && _starting is null && settings.Get(DeviceKey) is null))
            Selected = (devices.FirstOrDefault(d => d.Running is not null) ?? devices.FirstOrDefault())?.Name;
        if (_starting is { } starting)
        {
            if (devices.Any(d => d.Name == starting.Name && d.Running is not null)) _starting = null;
            // Graphics drivers that cannot draw off screen make it quit at once: draw with the processor.
            else if (starting.Exited() && !starting.Software && sdk is not null) Launch(starting.Name, sdk, software: true);
            else if (starting.Exited() || _time.GetUtcNow() - starting.Since > StartLimit)
            {
                _starting = null;
                StartError = AndroidStartError.Failed;
            }
        }
        // Only changes are told: each one draws the tab again.
        if (changed || before != (Loading, Sdk, Selected, Starting, StartError)) Changed?.Invoke();
    }

    /// <summary>Until the emulator or the connection ends.</summary>
    private async Task ShowAsync(AndroidEmulator running, CancellationToken cancellation)
    {
        var connection = host.Connect(running);
        Connection = connection;
        Changed?.Invoke();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var boot = WaitForBootAsync(connection, stop.Token);
        try
        {
            await foreach (var frame in connection.FramesAsync(stop.Token))
            {
                if (cancellation.IsCancellationRequested || Connection != connection) return;
                var turned = Rotation != frame.Rotation || !HasFrame;
                Rotation = frame.Rotation;
                HasFrame = true;
                if (turned) Changed?.Invoke();
                FrameArrived?.Invoke(frame);
            }
        }
        finally
        {
            stop.Cancel();
            await boot;
            if (Connection == connection)
            {
                Disconnect();
                Changed?.Invoke();
            }
        }
    }

    private async Task WaitForBootAsync(IAndroidConnection connection, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (await connection.BootedAsync(cancellation))
                {
                    if (Connection != connection) return;
                    Booted = true;
                    Changed?.Invoke();
                    return;
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException) { }
            try { await Task.Delay(TimeSpan.FromSeconds(1), _time, cancellation); }
            catch (OperationCanceledException) { return; }
        }
    }
}
