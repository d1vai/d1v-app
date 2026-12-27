using System.Runtime.InteropServices.WindowsRuntime;
using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Android;
using D1V.Core.Composer;
using D1V.Platform.Android;
using D1V.Workbench.Common;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace D1V.Workbench.Inspector;

/// <summary>
/// The Android tab: the screen of an emulator, live and touchable, or what is still needed to have
/// one (AndroidEmulatorPanel.swift). Watches the emulator only while it is on screen.
/// </summary>
public sealed partial class AndroidEmulatorPane : UserControl, IDisposable
{
    private static readonly WindowsAndroidHost Host = new();
    /// <summary>One for the app: a download goes on when the tab closes.</summary>
    private static AndroidInstaller? _installer;
    private static bool _installerFaked;

    private readonly WorkbenchServices _services;
    private readonly string _sessionId;
    private readonly AndroidFeed _feed;
    private readonly D1VPalette _palette;
    private readonly AndroidSetupView _setup;
    private readonly Grid _live;
    private readonly ContentControl _header, _overlay;
    private readonly ScrollViewer _scroller;
    private readonly Grid _area;
    private readonly Border _phone;
    private readonly Image _image;
    private readonly AndroidTouchSurface _touch;
    private readonly StackPanel _controls;
    private readonly TextBlock _notice;
    private WriteableBitmap? _bitmap;
    private AndroidFrame? _frame;
    private XamlRoot? _root;
    private double _zoom = 1;
    private string? _shownDevice;
    private bool _attached;

    public AndroidEmulatorPane(WorkbenchServices services, IWorkbenchNavigator navigator, string sessionId)
    {
        _services = services;
        _sessionId = sessionId;
        var fixture = services.AndroidFixture is { IsActive: true } test ? test : null;
        IAndroidHost host = fixture is not null ? fixture : Host;
        _feed = new AndroidFeed(host, services.Settings, sessionId);
        _palette = Ui.PaletteOf(this);
        if (_installer is null || _installerFaked != fixture is not null)
        {
            _installerFaked = fixture is not null;
            _installer = new AndroidInstaller(() => host.InstallTarget(services.Settings.Get(AndroidSdk.FolderKey)), fixture?.CreateHandler());
        }
        var installer = _installer;
        _setup = new AndroidSetupView(_feed, installer, services, navigator);

        _image = new Image { Stretch = Stretch.Fill };
        _overlay = new ContentControl
        {
            IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, Background = _palette.Surface,
        };
        _touch = new AndroidTouchSurface(_feed) { Content = new Grid { Background = _palette.Transparent, Children = { _image, _overlay } } };
        AutomationProperties.SetName(_touch, ViewStrings.T("Android_Title"));
        _phone = new Border
        {
            Child = _touch, CornerRadius = new CornerRadius(24), BorderThickness = new Thickness(6),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Black), Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        _scroller = new ScrollViewer
        {
            Content = _phone, ZoomMode = ZoomMode.Disabled, IsTabStop = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var placeholder = new ContentControl
        {
            IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        _area = new Grid { Children = { _scroller, placeholder } };
        _area.SizeChanged += (_, _) => Size();

        _controls = Ui.Row(6,
            Control("\uE72B", "Android_Back", () => Press(AndroidKey.Back)),
            Control("\uE80F", "Android_Home", () => Press(AndroidKey.Home)),
            Control("\uE739", "Android_Recents", () => Press(AndroidKey.Overview)),
            Control("\uE7AD", "Android_Rotate", () => _feed.Connection?.Send(EmulatorMessages.Turn(_feed.Rotation == 0))),
            Control("\uE722", "Android_AddScreenshot", () => AsyncHandler.Run(AddScreenshotAsync)),
            Control("\uE8C8", "Android_CopyScreenshot", () => AsyncHandler.Run(CopyScreenshotAsync)));
        _controls.HorizontalAlignment = HorizontalAlignment.Center;
        _notice = Ui.Text("", D1VTypography.Caption, _palette.SecondaryText, wrap: true);
        _notice.HorizontalAlignment = HorizontalAlignment.Center;
        _notice.Visibility = Visibility.Collapsed;

        _header = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _live = Ui.Rows("Auto,*,Auto,Auto", _header, _area, _notice, _controls);
        _live.RowSpacing = 6;
        _live.Padding = new Thickness(0, 8, 0, 8);

        Content = new Grid { Children = { _live, _setup } };
        Loaded += (_, _) => OnLoaded();
        // Re-adding the pane can raise Unloaded after Loaded: only a pane that left stops watching.
        Unloaded += (_, _) => { if (!IsLoaded) OnUnloaded(); };
        Apply();
    }

    public void Dispose() => OnUnloaded();

    private void OnLoaded()
    {
        if (!_attached)
        {
            _attached = true;
            _feed.Changed += Apply;
            _feed.FrameArrived += Show;
            _root = XamlRoot;
            if (_root is not null) _root.Changed += OnRootChanged;
            _feed.Attach();
        }
        _setup.Listen(true);
        Apply();
    }

    private void OnUnloaded()
    {
        if (!_attached) return;
        _attached = false;
        _touch.Lift();
        _feed.Changed -= Apply;
        _feed.FrameArrived -= Show;
        if (_root is not null) _root.Changed -= OnRootChanged;
        _root = null;
        _feed.Detach();
        _setup.Listen(false);
    }

    /// <summary>A hidden or minimised window draws nothing, so it asks for nothing.</summary>
    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.IsHostVisible) _feed.Attach();
        else
        {
            _touch.Lift();
            _feed.Detach();
        }
    }

    private Button Control(string glyph, string key, Action action) =>
        Ui.IconButton(glyph, ViewStrings.T(key), _palette, (_, _) => action(), 16);

    private void Press(AndroidKey key) => _feed.Connection?.Send(EmulatorMessages.Press(key));

    private void Apply()
    {
        var setup = !_feed.Loading && (_feed.NeedsSetup || !_feed.Supported && _feed.Devices.All(d => d.Running is null));
        _setup.Visibility = setup ? Visibility.Visible : Visibility.Collapsed;
        _live.Visibility = setup ? Visibility.Collapsed : Visibility.Visible;
        if (setup) { _setup.Apply(); return; }
        if (_shownDevice != _feed.Selected)
        {
            _shownDevice = _feed.Selected;
            _zoom = 1;
        }
        if (!_feed.HasFrame) { _frame = null; _bitmap = null; _image.Source = null; }
        _header.Content = Header();

        var shown = _feed.HasFrame && _frame is not null;
        _scroller.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        _controls.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in _controls.Children.OfType<Button>()) button.IsEnabled = _feed.Booted;
        _overlay.Visibility = _feed.Booted ? Visibility.Collapsed : Visibility.Visible;
        _overlay.Content = _feed.Booted ? null : Starting();
        var placeholder = (ContentControl)_area.Children[1];
        placeholder.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
        placeholder.Content = shown ? null : Placeholder();
        Size();
    }

    private FrameworkElement Starting() => Ui.EmptyState("", ViewStrings.T("Android_Starting"), ViewStrings.T("Android_StartingDetail"), _palette, spinner: true);

    private FrameworkElement Placeholder()
    {
        if (_feed.Loading) return new ProgressRing { IsActive = true, Width = 22, Height = 22 };
        if (_feed.Device?.Running is not null || _feed.Starting is not null) return Starting();
        var detail = _feed.StartError switch
        {
            AndroidStartError.Failed => ViewStrings.T("Android_StartFailed"),
            AndroidStartError.NoAcceleration => ViewStrings.T("Android_NoAcceleration"),
            _ => null,
        };
        return Ui.EmptyState("\uE8EA", _feed.Device?.Title ?? ViewStrings.T("Android_Title"), detail, _palette,
            ViewStrings.T("Android_StartDevice"), (_, _) => AsyncHandler.Run(_feed.StartAsync));
    }

    private FrameworkElement Header()
    {
        var menu = new MenuFlyout();
        foreach (var device in _feed.Devices)
        {
            var item = new RadioMenuFlyoutItem { Text = device.Running is null ? device.Title : ViewStrings.TF("Android_Running", device.Title), IsChecked = device.Name == _feed.Selected };
            item.Click += (_, _) => _feed.Choose(device.Name);
            menu.Items.Add(item);
        }
        if (_feed.Sdk is { } sdk && sdk.Images().Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Ui.MenuItem(ViewStrings.T("Android_NewDevice"), "\uE710", () => AsyncHandler.Run(_feed.CreateDeviceAsync)));
        }
        if (_feed.Device?.Running is not null && _feed.Sdk is not null)
            menu.Items.Add(Ui.MenuItem(ViewStrings.T("Android_ShutDown"), "\uE7E8", () => AsyncHandler.Run(ConfirmStopAsync)));
        var picker = new DropDownButton { Content = _feed.Device?.Title ?? ViewStrings.T("Android_Title"), Flyout = menu };
        AutomationProperties.SetName(picker, ViewStrings.T("Android_PickDevice"));
        var row = Ui.Row(4, picker,
            Control("\uE71F", "Android_ZoomOut", () => Zoom(Math.Max(0.5, _zoom - 0.25))),
            Control("\uE9A6", "Android_Fit", () => Zoom(1)),
            Control("\uE8A3", "Android_ZoomIn", () => Zoom(Math.Min(3, _zoom + 0.25))));
        row.Margin = new Thickness(8, 0, 8, 0);
        return row;
    }

    private async Task ConfirmStopAsync()
    {
        if (XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
            Title = ViewStrings.T("Android_ShutDownTitle"), Content = ViewStrings.T("Android_ShutDownDetail"),
            PrimaryButtonText = ViewStrings.T("Android_ShutDown"), CloseButtonText = ViewStrings.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await UI.ShowDialogAsync(dialog) == ContentDialogResult.Primary) await _feed.StopAsync();
    }

    private void Zoom(double zoom)
    {
        _zoom = zoom;
        Size();
    }

    private void Size()
    {
        if (_frame is not { } frame || _area.ActualWidth <= 0 || _area.ActualHeight <= 0) return;
        var ratio = (double)frame.Width / frame.Height;
        var width = Math.Max(1, Math.Min(_area.ActualWidth - 28, (_area.ActualHeight - 28) * ratio)) * _zoom;
        _touch.Width = width;
        _touch.Height = width / ratio;
    }

    private void Show(AndroidFrame frame)
    {
        var first = _frame is null;
        var resized = _bitmap is null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height;
        _frame = frame;
        if (resized) _image.Source = _bitmap = new WriteableBitmap(frame.Width, frame.Height);
        using (var pixels = _bitmap!.PixelBuffer.AsStream()) pixels.Write(frame.Pixels);
        _bitmap.Invalidate();
        _touch.ScreenRotation = frame.Rotation;
        if (first) Apply();
        else if (resized) Size();
    }

    private static async Task<InMemoryRandomAccessStream> PngAsync(AndroidFrame frame)
    {
        var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)frame.Width, (uint)frame.Height, 96, 96, frame.Pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    /// <summary>Attaches what is on the screen to the session's message.</summary>
    private async Task AddScreenshotAsync()
    {
        if (_frame is not { } frame) return;
        if (ComposerCenter.Shared.ExistingState(_sessionId) is not { } composer || !composer.CanAddAttachments)
        {
            Notice("Android_ScreenshotNotAdded");
            return;
        }
        try
        {
            using var png = await PngAsync(frame);
            var path = ComposerOutbox.NewFile("png");
            using (var file = File.Create(path)) await png.AsStreamForRead().CopyToAsync(file);
            composer.AddFiles([path], screenshot: true);
            Notice("Android_ScreenshotAdded");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Notice("Android_ScreenshotNotAdded");
        }
    }

    private async Task CopyScreenshotAsync()
    {
        if (_frame is not { } frame) return;
        try
        {
            var png = await PngAsync(frame);
            var data = new DataPackage();
            data.SetBitmap(RandomAccessStreamReference.CreateFromStream(png));
            Clipboard.SetContent(data);
            Notice("Android_ScreenshotCopied");
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private void Notice(string key)
    {
        _notice.Text = ViewStrings.T(key);
        _notice.Visibility = Visibility.Visible;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(3);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => _notice.Visibility = Visibility.Collapsed;
        timer.Start();
    }
}

/// <summary>Sends clicks, drags and typing while they happen, so that lists follow the pointer.</summary>
internal sealed partial class AndroidTouchSurface : UserControl
{
    private static readonly Dictionary<VirtualKey, string> Named = new()
    {
        [VirtualKey.Enter] = "Enter", [VirtualKey.Tab] = "Tab", [VirtualKey.Back] = "Backspace", [VirtualKey.Delete] = "Delete",
        [VirtualKey.Escape] = "GoBack", [VirtualKey.Left] = "ArrowLeft", [VirtualKey.Right] = "ArrowRight",
        [VirtualKey.Down] = "ArrowDown", [VirtualKey.Up] = "ArrowUp",
    };

    private readonly AndroidFeed _feed;
    /// <summary>Where the finger is, while it is down.</summary>
    private (double X, double Y)? _finger;
    private IAndroidConnection? _touched;
    private int _fingerRotation;
    private long _moved;
    private char _high;

    public AndroidTouchSurface(AndroidFeed feed)
    {
        _feed = feed;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ManipulationMode = ManipulationModes.None;
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCanceled += (_, _) => Lift();
        PointerCaptureLost += (_, _) => Lift();
        KeyDown += OnKeyDown;
        CharacterReceived += OnCharacter;
    }

    public int ScreenRotation { get; set; }

    private (double X, double Y) Point(PointerRoutedEventArgs e)
    {
        var place = e.GetCurrentPoint(this).Position;
        return (place.X / Math.Max(1, ActualWidth), place.Y / Math.Max(1, ActualHeight));
    }

    /// <summary>A finger left down would block every later touch.</summary>
    public void Lift()
    {
        if (_finger is not { } finger) return;
        _finger = null;
        _touched?.Touch(finger.X, finger.Y, _fingerRotation, down: false);
        _touched = null;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_feed.Booted || _feed.Connection is not { } connection || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus(FocusState.Pointer);
        CapturePointer(e.Pointer);
        var place = Point(e);
        _finger = place;
        _touched = connection;
        _fingerRotation = ScreenRotation;
        connection.Touch(place.X, place.Y, ScreenRotation, down: true);
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_finger is null) return;
        var place = Point(e);
        _finger = place;
        // Some mice report a thousand times a second.
        if (Environment.TickCount64 - _moved < 8) return;
        _moved = Environment.TickCount64;
        _touched?.Move(place.X, place.Y, _fingerRotation);
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_finger is null) return;
        _finger = Point(e);
        Lift();
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_feed.Booted || _feed.Connection is not { } connection) return;
        if (Down(VirtualKey.Control) && !Down(VirtualKey.Menu) && e.Key == VirtualKey.V)
        {
            e.Handled = true;
            AsyncHandler.Run(async () =>
            {
                var content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.Text)) connection.Send(EmulatorMessages.Paste(await content.GetTextAsync()));
            });
            return;
        }
        // Shortcuts stay the app's.
        if (Down(VirtualKey.Control) || Down(VirtualKey.Menu) || !Named.TryGetValue(e.Key, out var name)) return;
        e.Handled = true;
        connection.Send(EmulatorMessages.Press(name));
    }

    private void OnCharacter(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        var character = e.Character;
        if (!_feed.Booted || _feed.Connection is not { } connection || char.IsControl(character)) return;
        e.Handled = true;
        if (char.IsHighSurrogate(character)) { _high = character; return; }
        var text = char.IsLowSurrogate(character) && _high != 0 ? new string([_high, character]) : character.ToString();
        _high = '\0';
        connection.Send(EmulatorMessages.Type(text));
    }
}
