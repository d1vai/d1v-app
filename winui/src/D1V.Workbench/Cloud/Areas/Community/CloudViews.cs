using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>A page that redraws when what it shows changes, while it is on screen.</summary>
public abstract partial class CloudDataView : UserControl, ICloudPage
{
    private readonly List<(Action Add, Action Remove)> _sources = [];
    private bool _listening;

    protected CloudDataView(CloudContext context)
    {
        Context = context;
        IsTabStop = false;
        Loaded += (_, _) =>
        {
            Listen(true);
            Refresh();
            Render();
        };
        Unloaded += (_, _) => Listen(false);
    }

    protected CloudContext Context { get; }
    protected static D1VPalette P => Ui.Palette;

    protected void Watch<T>(CloudRemote<T> remote) where T : class =>
        _sources.Add((() => remote.Changed += Render, () => remote.Changed -= Render));

    protected void Watch(Action<Action> add, Action<Action> remove) => _sources.Add((() => add(Render), () => remove(Render)));

    private void Listen(bool on)
    {
        if (_listening == on) return;
        _listening = on;
        foreach (var (add, remove) in _sources) (on ? add : remove)();
    }

    /// <summary>Loads again (also when the page comes back).</summary>
    public virtual void Refresh() { }

    protected abstract void Render();

    protected static void Run(Func<Task> work) => AsyncHandler.Run(work);
}

/// <summary>The pieces the community and account pages share.</summary>
public static class CloudViews
{
    /// <summary>Loading, failed or the value; a failed reload shows its error above the old value.</summary>
    public static UIElement Remote<T>(CloudRemote<T> remote, Func<T, UIElement> content, Action retry) where T : class
    {
        var p = Ui.Palette;
        if (remote.Value is { } value)
        {
            var shown = content(value);
            return remote.Error is { } stale ? Ui.Column(8, CloudUi.Notice(stale, InfoBarSeverity.Error), shown) : shown;
        }
        return remote.State == CloudLoad.Failed
            ? Ui.EmptyState("\uE783", CloudStrings.T("Cloud_LoadFailed"), remote.Error, p, CloudStrings.T("Cloud_TryAgain"), (_, _) => retry())
            : Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, p, spinner: true);
    }

    /// <summary>A button row that wraps in a narrow window.</summary>
    public static D1V.Controls.WrapPanel Actions(params UIElement?[] items)
    {
        var row = new D1V.Controls.WrapPanel();
        foreach (var item in items.OfType<FrameworkElement>())
        {
            item.Margin = new Thickness(0, 0, 8, 8);
            row.Children.Add(item);
        }
        return row;
    }

    /// <summary>A scrolling column, keeping the offset when it is redrawn.</summary>
    public static void SetPage(ScrollViewer scroller, FrameworkElement page)
    {
        page.MaxWidth = CloudUi.ContentWidth;
        page.Margin = new Thickness(24, 16, 24, 24);
        var offset = scroller.VerticalOffset;
        scroller.Content = page;
        if (offset > 0) scroller.ChangeView(null, offset, null, disableAnimation: true);
    }

    public static PersonPicture Person(string? url, string name, double size = 32)
    {
        var picture = new PersonPicture { Width = size, Height = size, DisplayName = name };
        D1V.Workbench.Settings.ProfileAvatar.SetSource(picture, url);
        AutomationProperties.SetAccessibilityView(picture, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return picture;
    }

    /// <summary>A cover picture over a plain block that stays when there is none.</summary>
    public static Border Cover(Uri? url, double width, double height)
    {
        var border = new Border { Width = width, Height = height, Background = Ui.Palette.Fill, CornerRadius = new CornerRadius(6) };
        if (url is not null)
            border.Child = new Image
            {
                Stretch = Stretch.UniformToFill,
                Source = new BitmapImage { DecodePixelWidth = (int)(width * 2), UriSource = url },
            };
        return border;
    }

    public static async Task<bool> ConfirmAsync(FrameworkElement owner, string title, string message, string action)
    {
        if (owner.XamlRoot is null) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            RequestedTheme = owner.ActualTheme,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = CloudStrings.T("New_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await D1V.Controls.UI.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>Says what went wrong. Nothing for a null or empty error.</summary>
    public static async Task ReportAsync(FrameworkElement owner, string? error)
    {
        if (string.IsNullOrEmpty(error) || owner.XamlRoot is null) return;
        await D1V.Controls.UI.ShowDialogAsync(new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            RequestedTheme = owner.ActualTheme,
            Title = CloudStrings.T("Community_ErrorTitle"),
            Content = new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = CloudStrings.T("Community_Close"),
        });
    }
}

/// <summary>
/// A dialog with fields that stays open while it saves and shows why it could not.
/// <paramref name="submit"/> returns null when done.
/// </summary>
public sealed partial class CloudFormDialog : ContentDialog
{
    private readonly Func<bool> _canSubmit;
    private readonly InfoBar _error = CloudUi.Notice("", InfoBarSeverity.Error);
    private bool _busy;

    public CloudFormDialog(FrameworkElement owner, string title, string action, IEnumerable<UIElement> fields, Func<bool> canSubmit, Func<Task<string?>> submit)
    {
        _canSubmit = canSubmit;
        XamlRoot = owner.XamlRoot;
        RequestedTheme = owner.ActualTheme;
        Title = title;
        PrimaryButtonText = action;
        CloseButtonText = CloudStrings.T("New_Cancel");
        DefaultButton = ContentDialogButton.Primary;
        _error.Visibility = Visibility.Collapsed;
        var column = Ui.Column(12, [.. fields, _error]);
        column.MinWidth = 360;
        Content = new ScrollViewer { Content = column, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            AsyncHandler.Run(async () =>
            {
                if (_busy || !_canSubmit()) return;
                _busy = true;
                Validate();
                _error.Visibility = Visibility.Collapsed;
                string? error;
                // Never close from inside the button's own event.
                await Task.Yield();
                try { error = await submit(); }
                finally
                {
                    _busy = false;
                    Validate();
                }
                if (error is null) Hide();
                else if (error.Length > 0) Show(error);
            });
        };
        Closing += (_, args) => args.Cancel = _busy;
        Validate();
    }

    /// <summary>Call when a field changes.</summary>
    public void Validate() => IsPrimaryButtonEnabled = !_busy && _canSubmit();

    public void Show(string error)
    {
        _error.Message = error;
        _error.Visibility = Visibility.Visible;
    }
}
