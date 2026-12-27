using System.Globalization;
using D1V.Controls;
using D1V.Core.Store;
using D1V.Core.Voice;
using D1V.Core.Workbench;
using D1V.Platform.Voice;
using D1V.Workbench.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace D1V.Workbench.Voice;

/// <summary>Voice control for the app: one per process, on the UI thread.</summary>
public sealed class VoiceHost : IDisposable
{
    private readonly DispatcherQueue _ui;
    private readonly bool _watchKeyboard;
    private readonly WindowsSpeech _speech = new();
    private readonly VoiceHudWindow _hud = new();
    private readonly VoiceKeyboardHook _hook;
    private DateTime _scanned = DateTime.MinValue;
    private bool _disposed;

    public static VoiceHost? Current { get; private set; }

    public VoiceSettings Settings { get; }
    public VoiceController Controller { get; }
    public VoiceStoreAgent Agent { get; }
    public LocalAgentStore Store { get; }

    /// <param name="watchKeyboard">False for demo and screenshot runs: they never touch the PC.</param>
    public VoiceHost(LocalAgentStore store, ISettingsStore settings, DispatcherQueue ui, Action<string> showSession, Action showSchedules,
        bool watchKeyboard, string? historyPath)
    {
        Store = store;
        _ui = ui;
        _watchKeyboard = watchKeyboard;
        Settings = new VoiceSettings(settings);
        Agent = new VoiceStoreAgent(store, Settings, showSession, (rule, prompt) =>
        {
            ScheduleDraftRequest.Post(rule, prompt);
            showSchedules();
        });
        Controller = new VoiceController(Settings, _speech, new WindowsVoiceExecutor(), _hud, Agent)
        {
            SystemLanguage = CultureInfo.CurrentUICulture.Name,
            History = historyPath is null ? null : new VoiceHistory(historyPath),
        };
        _hook = new VoiceKeyboardHook(
            output => Post(() => Handle(output)),
            () => Post(Controller.Escape),
            () => Post(Controller.DoubleEscape));
        _hud.Closed = Controller.ClosePill;
        Controller.HoldCancelled += _hook.CancelHold;
        Settings.Changed += OnSettingsChanged;
        Current = this;
        Apply();
    }

    private void Post(Action action) => _ui.TryEnqueue(() => { if (!_disposed) action(); });

    private void Handle(VoiceKeyOutput output)
    {
        if (output.Kind == VoiceKeyKind.Begin && DateTime.UtcNow - _scanned > TimeSpan.FromMinutes(10)) AsyncHandler.Run(ScanAsync);
        AsyncHandler.Run(() => Controller.HandleAsync(output));
    }

    private void OnSettingsChanged() => Post(Apply);

    private void Apply()
    {
        if (!Settings.Enabled)
        {
            _hook.Stop();
            Controller.TurnOff();
            return;
        }
        if (_watchKeyboard) _hook.Start(Settings.Hotkey);
        AsyncHandler.Run(() => _speech.PrepareAsync(Settings.Languages(Controller.SystemLanguage)));
        AsyncHandler.Run(ScanAsync);
    }

    private async Task ScanAsync()
    {
        _scanned = DateTime.UtcNow;
        var apps = await VoiceApps.ScanAsync();
        Controller.Apps = apps;
        Controller.DefaultBrowser = VoiceApps.DefaultBrowser(apps);
    }

    public VoiceAvailability CheckSpeech() => _speech.Check(Settings.Languages(Controller.SystemLanguage));

    public UIElement CreateSettingsPage() => new VoiceSettingsPage(this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Settings.Changed -= OnSettingsChanged;
        _hook.Dispose();
        Controller.TurnOff();
        _hud.Dispose();
        _speech.Dispose();
        if (Current == this) Current = null;
    }
}
