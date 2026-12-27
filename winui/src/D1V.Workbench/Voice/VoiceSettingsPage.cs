using D1V.Controls;
using D1V.Core.Localization;
using D1V.Core.Voice;
using D1V.Workbench.Common;
using D1V.Workbench.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Voice;

/// <summary>Settings › Voice Control.</summary>
public sealed partial class VoiceSettingsPage : UserControl
{
    private readonly VoiceHost _host;
    private readonly StackPanel _status = new() { Spacing = SettingsKit.CardSpacing };

    public VoiceSettingsPage(VoiceHost host)
    {
        _host = host;
        var settings = host.Settings;
        var page = new StackPanel { Spacing = SettingsKit.TitleSpacing, Padding = SettingsKit.PagePadding };
        page.Children.Add(SettingsKit.Title(L.T("Voice Control")));
        var cards = new StackPanel { Spacing = SettingsKit.CardSpacing };
        var talk = settings.Hotkey == VoiceHotkey.RightAlt ? L.T("Right Alt") : L.T("Right Ctrl");
        var help = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = L.T("Hold {0} to dictate: your words are typed where the cursor is. Tap it, then hold it within a second, to give a command: “open Edge”, “new tab”, “scroll down”, “click Sign In”, “search for the weather”, “volume to 30” or “打开微信”. Tap it three times for hands-free voice control that keeps listening; tap three times again, press Esc, click ✕ on the pill or say “stop listening” to turn it off. Commands run on this PC at once, without a model. Anything else goes to an agent session. Quitting an app or pressing a button such as Delete or Send asks first. Voice never approves a permission request. Press Esc twice to stop the agent.", talk),
        };
        cards.Children.Add(Card("\uE720", L.T("Voice Control"), L.T("Speech is recognized on this PC; no audio is sent anywhere. The microphone is open only while the key is held, or while hands-free control is on."),
            Switch(settings.Enabled, on =>
            {
                settings.Enabled = on;
                Refresh();
            })));
        cards.Children.Add(Card("\uE765", L.T("Key"), null, Choice(
            [(VoiceHotkey.RightCtrl, L.T("Right Ctrl")), (VoiceHotkey.RightAlt, L.T("Right Alt"))], settings.Hotkey, v => settings.Hotkey = v)));
        cards.Children.Add(Card("\uF2B7", L.T("Language"), null, Choice(
            [("auto", L.T("Same as Windows")), ("en-US", L.T("English (United States)")), ("zh-CN", L.T("Chinese (Simplified)"))], settings.Language, v =>
            {
                settings.Language = v;
                Refresh();
            })));
        cards.Children.Add(Card("\uE99A", L.T("Hand other requests to an agent"), null, Switch(settings.HandsToAgent, on => settings.HandsToAgent = on)));
        page.Children.Add(cards);
        page.Children.Add(_status);
        page.Children.Add(help);
        Content = Ui.SettingsScroller(page, SettingsKit.PageMaxWidth);
        Loaded += (_, _) =>
        {
            host.Controller.Reported += Refresh;
            Refresh();
        };
        Unloaded += (_, _) => host.Controller.Reported -= Refresh;
    }

    private static Grid Card(string glyph, string title, string? description, FrameworkElement? control)
    {
        if (control is not null) AutomationProperties.SetName(control, title);
        return SettingsKit.Card(glyph, title, description, control);
    }

    private static ToggleSwitch Switch(bool on, Action<bool> set)
    {
        var toggle = new ToggleSwitch { IsOn = on, MinWidth = 0 };
        toggle.Toggled += (_, _) => set(toggle.IsOn);
        return toggle;
    }

    private static ComboBox Choice<T>(IReadOnlyList<(T Value, string Label)> options, T current, Action<T> set)
    {
        var combo = new ComboBox { MinWidth = 200 };
        foreach (var (value, label) in options)
        {
            var item = new ComboBoxItem { Content = label, Tag = value };
            combo.Items.Add(item);
            if (EqualityComparer<T>.Default.Equals(value, current)) combo.SelectedItem = item;
        }
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Tag: T value }) set(value); };
        return combo;
    }

    private static Button Open(string uri)
    {
        var button = new Button { Content = L.T("Open Windows settings") };
        button.Click += (_, _) => AsyncHandler.Run(async () => await global::Windows.System.Launcher.LaunchUriAsync(new Uri(uri)));
        return button;
    }

    /// <summary>What Windows has: recognizers, microphone access, and how the last sentence went.</summary>
    private void Refresh()
    {
        var availability = _host.CheckSpeech();
        _status.Children.Clear();
        var speech = new List<string>();
        if (availability.Languages.Count > 0) speech.Add(L.T("Ready: {0}", string.Join(", ", availability.Languages)));
        if (availability.Missing.Count > 0) speech.Add(L.T("Not installed: {0}", string.Join(", ", availability.Missing)));
        _status.Children.Add(Card("\uE8C1", L.T("Speech recognition"), string.Join(" · ", speech), Open("ms-settings:speech")));
        var microphone = availability.Problem switch
        {
            VoiceProblem.MicrophoneDenied => VoiceController.Describe(VoiceProblem.MicrophoneDenied, []).Message,
            VoiceProblem.NoMicrophone => L.T("No microphone was found."),
            _ => null,
        };
        // With no recognizer the check stops before the microphone: say nothing about it then.
        if (availability.Problem != VoiceProblem.NoRecognizer)
            _status.Children.Add(Card("\uE720", L.T("Microphone"), microphone ?? L.T("Allowed"),
                Open(availability.Problem == VoiceProblem.NoMicrophone ? "ms-settings:sound" : "ms-settings:privacy-microphone")));
        if (_host.Controller.LastReport is { } last)
            _status.Children.Add(Card("\uE81C", L.T("Last command"), $"{last.Transcript} — {last.Outcome}", null));
    }
}
