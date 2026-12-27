using D1V.Controls;
using D1V.Core.Localization;
using D1V.Core.Voice;
using D1V.Workbench.Voice;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.App.Shell;

public sealed partial class ShellWindow
{
    /// <summary>The voice control session's own sidebar row: it is not listed among the projects.</summary>
    private void SetUpVoiceRow()
    {
        if (VoiceHost.Current is not { } voice || ProjectsButton.Parent is not StackPanel rows) return;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        content.Children.Add(new FontIcon { Glyph = "\uE720", FontSize = 14, Width = 20 });
        content.Children.Add(new TextBlock { Text = L.T("Voice Control"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = content, Height = 32, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
        };
        AutomationProperties.SetName(button, L.T("Voice Control"));
        button.Click += (_, _) => AsyncHandler.Run(async () =>
        {
            if (await voice.Agent.OpenSessionAsync() is { } id) ShowSession(id, bringToFront: false);
        });
        rows.Children.Insert(0, button);

        void Update() => button.Visibility = voice.Settings.Enabled || VoiceSession.Current(voice.Store.Sessions, voice.Settings.SessionId) is not null
            ? Visibility.Visible : Visibility.Collapsed;
        void Changed() => DispatcherQueue.TryEnqueue(Update);
        void StoreChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Changed();
        voice.Settings.Changed += Changed;
        voice.Store.PropertyChanged += StoreChanged;
        Closed += (_, _) =>
        {
            voice.Settings.Changed -= Changed;
            voice.Store.PropertyChanged -= StoreChanged;
        };
        Update();
    }
}
