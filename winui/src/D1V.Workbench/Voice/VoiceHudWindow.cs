using System.Runtime.InteropServices;
using D1V.Controls;
using D1V.Core.Localization;
using D1V.Core.Voice;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace D1V.Workbench.Voice;

/// <summary>
/// The pill at the bottom of the screen: the microphone indicator, what was heard and what is being
/// done. It is above other windows and never takes the focus, so typing still goes where it went.
/// </summary>
internal sealed class VoiceHudWindow : IVoiceHud, IDisposable
{
    private const double Width = 440;

    private Window? _window;
    private Grid _root = null!;
    private FontIcon _icon = null!;
    private TextBlock _message = null!, _transcript = null!, _hint = null!;
    private ProgressBar _level = null!;
    private Button _fix = null!, _close = null!;
    private DispatcherTimer? _hide;
    private VoiceHudState? _state;

    public Action? Closed { get; set; }

    private static SolidColorBrush Brush(byte r, byte g, byte b) => new(ColorHelper.FromArgb(255, r, g, b));

    private Window Create()
    {
        _icon = new FontIcon { FontSize = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        _message = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 3, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _transcript = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
        _hint = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 };
        _level = new ProgressBar { Maximum = 1, MinHeight = 2, Margin = new Thickness(0, 4, 0, 0) };
        _fix = new Button { Content = L.T("Open Windows settings"), Margin = new Thickness(0, 6, 0, 0) };
        _fix.Click += (_, _) =>
        {
            if (_state?.SettingsUri is { } uri) AsyncHandler.Run(async () => await global::Windows.System.Launcher.LaunchUriAsync(new Uri(uri)));
            Hide();
        };
        _close = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }, Padding = new Thickness(6), MinWidth = 0, VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(_close, L.T("Close"));
        _close.Click += (_, _) => Closed?.Invoke();

        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(_message);
        text.Children.Add(_transcript);
        text.Children.Add(_hint);
        text.Children.Add(_level);
        text.Children.Add(_fix);
        _root = new Grid
        {
            RequestedTheme = ElementTheme.Dark, Background = Brush(32, 32, 32), Padding = new Thickness(16, 12, 10, 12), ColumnSpacing = 12,
        };
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition());
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 1);
        Grid.SetColumn(_close, 2);
        _root.Children.Add(_icon);
        _root.Children.Add(text);
        _root.Children.Add(_close);
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var window = new Window { Content = _root, Title = L.T("Voice Control") };
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        window.AppWindow.SetPresenter(presenter);
        window.AppWindow.IsShownInSwitchers = false;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: a click on it leaves the focus where the user was.
        SetWindowLongPtrW(handle, -20, GetWindowLongPtrW(handle, -20) | 0x08000000 | 0x00000080);
        var round = 2;
        DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
        window.Closed += (_, _) => _window = null;
        return window;
    }

    public void Show(VoiceHudState state)
    {
        _window ??= Create();
        _state = state;
        _hide?.Stop();
        var listening = state.Phase == VoiceHudPhase.Listening;
        // Red whenever the microphone may be open: a held key, or hands-free until it is turned off.
        var microphone = listening || (state.Mode == VoiceHudMode.Continuous && state.Phase != VoiceHudPhase.Failed);
        _icon.Glyph = microphone ? "\uE720" : state.Phase switch
        {
            VoiceHudPhase.Working => "\uE895", VoiceHudPhase.Done => "\uE73E", VoiceHudPhase.Confirm => "\uE9CE", _ => "\uE783",
        };
        _icon.Foreground = microphone ? Brush(255, 82, 82) : Brush(255, 255, 255);
        Text(_message, state.Message);
        Text(_transcript, state.Transcript == state.Message ? "" : state.Transcript);
        Text(_hint, state.Hint);
        _level.Value = 0;
        _level.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
        _fix.Visibility = state.SettingsUri is null ? Visibility.Collapsed : Visibility.Visible;
        _close.Visibility = state.IsClosable ? Visibility.Visible : Visibility.Collapsed;
        Place();
        _window.AppWindow.Show(false);
        if (state.HideAfter is not { } after) return;
        _hide = new DispatcherTimer { Interval = after };
        _hide.Tick += (_, _) => Hide();
        _hide.Start();
    }

    private static void Text(TextBlock block, string text)
    {
        block.Text = text;
        block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void Update(string settled, string draft)
    {
        if (_window is null || _state?.Phase != VoiceHudPhase.Listening) return;
        var text = settled + draft;
        var height = _transcript.ActualHeight;
        // The newest words matter: a long sentence shows its end.
        Text(_transcript, text.Length > 110 ? "…" + text[^110..] : text);
        _transcript.UpdateLayout();
        if (Math.Abs(_transcript.ActualHeight - height) > 1) Place();
    }

    public void Level(double level)
    {
        if (_window is not null) _level.Value = Math.Clamp(level, 0, 1);
    }

    public void Hide()
    {
        _hide?.Stop();
        _window?.AppWindow.Hide();
    }

    /// <summary>Sizes it to its words and puts it at the bottom centre of the screen in use.</summary>
    private void Place()
    {
        if (_window is not { } window) return;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var front = GetForegroundWindow();
        var area = DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(front == IntPtr.Zero ? handle : front), DisplayAreaFallback.Primary).WorkArea;
        // Moved to that screen first, so its scale is the one measured with.
        window.AppWindow.Move(new PointInt32(area.X + area.Width / 2, area.Y + area.Height - 200));
        var scale = GetDpiForWindow(handle) / 96.0;
        _root.Measure(new global::Windows.Foundation.Size(Width, double.PositiveInfinity));
        var height = Math.Max(56, _root.DesiredSize.Height);
        int width = (int)Math.Ceiling(Width * scale), tall = (int)Math.Ceiling(height * scale);
        window.AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + area.Height - tall - (int)(24 * scale), width, tall));
    }

    public void Dispose()
    {
        _hide?.Stop();
        _window?.Close();
        _window = null;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(IntPtr window, int index, nint value);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
