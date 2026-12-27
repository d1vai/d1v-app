using D1V.Core.ComputerUse;
using D1V.Platform.ComputerUse;
using D1V.Workbench.Common;
using D1V.Workbench.Settings;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace D1V.Workbench.ComputerUse;

/// <summary>
/// The sign that the agent is using another app: a small window above everything, with what it is
/// doing, Stop, and the two answers to a step that needs the user's word. It never takes the focus.
/// </summary>
internal sealed class ComputerUseOverlay : Window
{
    private readonly Action<string> _stop;
    private readonly Action<Guid, bool> _answer;
    private readonly StackPanel _rows = new() { Spacing = 8, Padding = new Thickness(16, 10, 16, 10) };

    public ComputerUseOverlay(Action<string> stop, Action<Guid, bool> answer)
    {
        (_stop, _answer) = (stop, answer);
        Title = ViewStrings.T("ComputerUse_Title");
        Content = new Grid { Children = { _rows }, Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"] };
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(true, false);
        }
        AppWindow.IsShownInSwitchers = false;
        OverlayStyle.Apply(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    public void Show(IReadOnlyList<ComputerRun> runs, ComputerWindow? target)
    {
        _rows.Children.Clear();
        foreach (var run in runs) _rows.Children.Add(Row(run));
        _rows.Measure(new Windows.Foundation.Size(720, 600));
        // At the bottom of the screen the app is on: menus and toolbars, at the top, stay uncovered.
        var center = target is null ? new PointInt32() : new PointInt32((int)target.Bounds.CenterX, (int)target.Bounds.CenterY);
        var area = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Primary).WorkArea;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = D1V.Platform.Native.Win32Public.DpiForWindow(hwnd) / 96.0;
        var width = (int)Math.Ceiling(Math.Max(360, _rows.DesiredSize.Width + 8) * scale);
        var height = (int)Math.Ceiling(Math.Max(48, _rows.DesiredSize.Height + 8) * scale);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + area.Height - height - (int)(12 * scale), width, height));
        AppWindow.Show(false);
    }

    private FrameworkElement Row(ComputerRun run)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (run.Confirmation is { } confirmation)
        {
            row.Children.Add(Label(ViewStrings.T("ComputerUse_AllowOnceQuestion"), 1));
            row.Children.Add(Label($"{confirmation.AppName} · {confirmation.Action}", 0.75, 320));
            row.Children.Add(Command("ComputerUse_Reject", () => _answer(confirmation.Id, false)));
            row.Children.Add(Command("ComputerUse_AllowOnce", () => _answer(confirmation.Id, true)));
        }
        else
        {
            row.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(Label(ViewStrings.TF("ComputerUse_Working", run.AppName), 1));
            row.Children.Add(Label(run.Label, 0.75, 280));
        }
        row.Children.Add(Command("ComputerUse_Stop", () => _stop(run.SessionId)));
        return row;
    }

    private static TextBlock Label(string text, double opacity, double maxWidth = 360) => new()
    {
        Text = text, Opacity = opacity, MaxWidth = maxWidth, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Button Command(string key, Action action)
    {
        var button = new Button { Content = ViewStrings.T(key) };
        button.Click += (_, _) => action();
        return button;
    }
}

/// <summary>"May this session use this app?", answered only here: not by a toast or another device.</summary>
internal sealed class ComputerUseAccessWindow : Window
{
    public ComputerUseAccessWindow(ComputerAccessRequest request, Action<bool> answer)
    {
        Title = ViewStrings.T("ComputerUse_Title");
        var shown = Environment.TickCount64;
        var allow = new Button { Content = ViewStrings.T("ComputerUse_Allow") };
        var reject = new Button { Content = ViewStrings.T("ComputerUse_Reject") };
        allow.Click += (_, _) =>
        {
            // A click or key already on its way when the window came up is not an answer.
            if (Environment.TickCount64 - shown < 600) return;
            answer(true);
            Close();
        };
        reject.Click += (_, _) => Close();
        var content = new StackPanel
        {
            Spacing = 12, Padding = new Thickness(24),
            Children =
            {
                new TextBlock { Text = ViewStrings.TF("ComputerUse_AccessQuestion", request.AppName), FontSize = 18, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = request.Program, Opacity = 0.6, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = ViewStrings.T(request.ReadOnlyReason is null ? "ComputerUse_AccessFull" : "ComputerUse_AccessReadOnly"), TextWrapping = TextWrapping.Wrap },
                // The agent's own words.
                new TextBlock { Text = request.Reason.Length > 500 ? request.Reason[..500] : request.Reason, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { reject, allow } },
            },
        };
        Content = new Grid { Children = { content }, Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"] };
        content.Loaded += (_, _) => reject.Focus(FocusState.Programmatic);
        var escape = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += (_, e) => { e.Handled = true; Close(); };
        content.KeyboardAccelerators.Add(escape);
        Closed += (_, _) => answer(false);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsMaximizable = presenter.IsMinimizable = false;
        }
        var scale = D1V.Platform.Native.Win32Public.DpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(460 * scale), (int)(320 * scale)));
    }
}

/// <summary>The switch in Settings.</summary>
public static class ComputerUseSettingsCard
{
    public static FrameworkElement Create(ComputerUseController controller)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = controller.Enabled, MinWidth = 0,
            OnContent = ViewStrings.T("ComputerUse_On"), OffContent = ViewStrings.T("ComputerUse_Off"),
        };
        AutomationProperties.SetName(toggle, ViewStrings.T("ComputerUse_Setting"));
        toggle.Toggled += (_, _) => controller.Enabled = toggle.IsOn;
        return SettingsKit.Card("\uE7F4", ViewStrings.T("ComputerUse_Setting"), ViewStrings.T("ComputerUse_SettingDetail"), toggle);
    }
}
