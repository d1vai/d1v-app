using D1V.Core.Composer;
using D1V.Core.Cloud.Chat;
using D1V.Platform.Storage;
using D1V.Workbench.Common;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>The input area (ChatComposer.swift): limit card, queued prompts, images, the field, model menu, send / stop.</summary>
internal sealed partial class ChatComposer : UserControl
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic", ".tif", ".tiff"];

    private readonly CloudContext _context;
    private readonly ChatSessionModel _model;
    private readonly ContentControl _above = new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _images = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBox _box;
    private readonly Button _attach;
    private readonly DropDownButton _mode = new();
    private readonly Button _send;
    private readonly ProgressRing _sending = new() { Width = 22, Height = 22, IsActive = false };
    private readonly Action _viewPlans;
    private string _aboveShown = "";
    private string _imagesShown = "";
    private bool _composing;

    public ChatComposer(CloudContext context, ChatSessionModel model, Action viewPlans)
    {
        _context = context;
        _model = model;
        _viewPlans = viewPlans;
        IsTabStop = false;
        var p = Ui.Palette;

        _box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 160, Text = model.Draft.Replace('\n', '\r') };
        AutomationProperties.SetName(_box, CloudStrings.T("Chat_Message"));
        _box.TextChanged += (_, _) => _model.Draft = _box.Text.Replace('\r', '\n');
        _box.TextCompositionStarted += (_, _) => _composing = true;
        _box.TextCompositionEnded += (_, _) => _composing = false;
        _box.PreviewKeyDown += OnKey;

        _attach = Ui.IconButton(D1V.Controls.Theme.Glyph.Attach, CloudStrings.T("Chat_Attach"), p, size: 14);
        var files = Ui.MenuItem(CloudStrings.T("Chat_ChooseFiles"), D1V.Controls.Theme.Glyph.Attach, () => RunAsync(PickAsync));
        var paste = Ui.MenuItem(CloudStrings.T("Chat_Paste"), "\uE77F", () => RunAsync(PasteAsync));
        _attach.Flyout = new MenuFlyout { Items = { files, paste } };
        _attach.Visibility = model.CanAttach ? Visibility.Visible : Visibility.Collapsed;

        AutomationProperties.SetName(_mode, CloudStrings.T("Chat_ModelMode"));
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => FillModes(menu);
        _mode.Flyout = menu;

        _send = new Button { MinWidth = 36, MinHeight = 32 };
        if (Application.Current?.Resources.TryGetValue("AccentButtonStyle", out var style) == true) _send.Style = (Style)style;
        _send.Click += (_, _) =>
        {
            if (_model.CanStop) _model.Stop();
            else _model.Send();
        };

        var actions = Ui.Columns("Auto,Auto,*,Auto,Auto", 8, _attach, _mode, new Grid(), _sending, _send);
        var column = Ui.Column(8, _above, _images, _box, actions);
        column.MaxWidth = 760;
        column.Padding = new Thickness(24, 8, 24, 12);
        Content = column;

        AllowDrop = model.CanAttach;
        DragOver += (_, e) =>
        {
            if (!_model.CanCompose || !(e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Bitmap))) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (!_model.CanCompose || _context.Services.Drops is not { } drops) return;
            e.Handled = true;
            var data = e.DataView;
            RunAsync(async () => await AcceptAsync(await drops.ReadAsync(data)));
        };
        var stop = new KeyboardAccelerator { Key = (VirtualKey)190, Modifiers = VirtualKeyModifiers.Control };
        stop.Invoked += (_, e) => { e.Handled = true; _model.Stop(); };
        KeyboardAccelerators.Add(stop);
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Update();
    }

    public void FocusField()
    {
        _box.Focus(FocusState.Programmatic);
        _box.Select(_box.Text.Length, 0);
    }

    private static void RunAsync(Func<Task> work) => D1V.Controls.AsyncHandler.Run(work);

    private static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        // Enter sends, Shift+Enter breaks the line; an input method's Enter is its own.
        if (e.Key == VirtualKey.Enter && !_composing && !Down(VirtualKey.Shift))
        {
            e.Handled = true;
            _model.Draft = _box.Text.Replace('\r', '\n');
            _model.Send();
        }
        else if (e.Key == VirtualKey.V && Down(VirtualKey.Control) && !Down(VirtualKey.Menu) && _model.CanAttach)
        {
            // A clipboard without text raises no Paste event on a TextBox.
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Text)) return;
            e.Handled = true;
            RunAsync(PasteAsync);
        }
    }

    public void Update()
    {
        var p = Ui.Palette;
        var text = _model.Draft.Replace('\n', '\r');
        if (_box.Text != text && !_composing)
        {
            _box.Text = text;
            _box.Select(text.Length, 0);
        }
        _box.IsEnabled = _model.CanCompose;
        _box.PlaceholderText = CloudStrings.T(_model.CanCompose ? "Chat_Placeholder" : "Chat_PlaceholderPaused");
        _attach.IsEnabled = _model.CanCompose && _model.Attachments.Count < ChatSessionModel.MaxAttachments;
        _mode.IsEnabled = _model.CanCompose;
        _mode.Content = _model.SelectedModel?.DisplayName ?? CloudStrings.T(_model.Engine == ChatEngine.Claude ? "Chat_Fast" : "Chat_Deep");

        var stop = _model.CanStop;
        _send.Content = new FontIcon { Glyph = stop ? D1V.Controls.Theme.Glyph.Stop : "\uE74A", FontSize = 14 };
        _send.IsEnabled = stop ? !_model.IsStopping : _model.CanSend && !_model.IsSending;
        var name = CloudStrings.T(stop ? "Chat_Stop" : "Chat_Send");
        AutomationProperties.SetName(_send, name);
        ToolTipService.SetToolTip(_send, stop ? name + " (Ctrl+.)" : CloudStrings.T("Chat_SendTip"));
        _sending.IsActive = _model.IsSending;
        _sending.Visibility = _model.IsSending ? Visibility.Visible : Visibility.Collapsed;

        var images = string.Join(",", _model.Attachments.Select(a => a.Id));
        if (images != _imagesShown)
        {
            _imagesShown = images;
            _images.Children.Clear();
            foreach (var attachment in _model.Attachments)
            {
                var id = attachment.Id;
                var remove = Ui.IconButton("\uE711", CloudStrings.T("Chat_RemoveImage"), p, (_, _) => _model.RemoveAttachment(id), 10);
                _images.Children.Add(Ui.Row(2, ChatRowViews.Thumbnail(attachment.Data, 56), remove));
            }
        }
        _images.Visibility = _model.Attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var above = $"{_model.HoursExhausted}|{_model.Context}|{_model.WorkspacePhase == WorkspacePhase.Ready}|{string.Join(",", _model.Outbox.Select(o => o.Id))}";
        if (above != _aboveShown)
        {
            _aboveShown = above;
            _above.Content = Above();
        }
    }

    private UIElement Above()
    {
        var p = Ui.Palette;
        var column = Ui.Column(6);
        if (_model.HoursExhausted)
        {
            var bar = CloudUi.Notice(CloudStrings.T("Chat_LimitDetail"), InfoBarSeverity.Warning);
            bar.Title = CloudStrings.T("Chat_LimitTitle");
            bar.ActionButton = Ui.Button(CloudStrings.T("Chat_ViewPlans"), (_, _) => _viewPlans());
            column.Children.Add(bar);
        }
        if (_model.Context is { } notice)
            column.Children.Add(Ui.Text(CloudStrings.T("Chat_" + notice), 12, p.SecondaryText, wrap: true));
        if (_model.Outbox.Count > 0)
        {
            var reason = _model.HoursExhausted ? "Chat_QueuedNot" : _model.WorkspacePhase != WorkspacePhase.Ready ? "Chat_QueuedReady" : "Chat_QueuedRun";
            column.Children.Add(Ui.Text(CloudStrings.T(reason), 12, p.SecondaryText));
            foreach (var item in _model.Outbox)
            {
                var id = item.Id;
                column.Children.Add(Ui.Card(Ui.Columns("*,Auto,Auto", 6,
                    Ui.Text(item.Text.Length == 0 ? "—" : item.Text, 13, p.Text, wrap: true, maxLines: 2),
                    Ui.IconButton("\uE70F", CloudStrings.T("Chat_QueuedEdit"), p, (_, _) => _model.EditQueued(id)),
                    Ui.IconButton("\uE711", CloudStrings.T("Chat_QueuedRemove"), p, (_, _) => _model.CancelQueued(id))), p, padding: 6));
            }
        }
        return column;
    }

    private void FillModes(MenuFlyout menu)
    {
        menu.Items.Clear();
        foreach (var (engine, key) in new[] { (ChatEngine.Claude, "Chat_Fast"), (ChatEngine.Codex, "Chat_Deep") })
        {
            var item = new RadioMenuFlyoutItem { Text = CloudStrings.T(key), GroupName = "engine", IsChecked = _model.Engine == engine };
            item.Click += (_, _) => _model.SelectEngine(engine);
            menu.Items.Add(item);
        }
        if (_model.Models.Count == 0) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var model in _model.Models)
        {
            var id = model.Id;
            var item = new RadioMenuFlyoutItem
            {
                Text = model.IsFreeTier ? CloudStrings.TF("Chat_Free", model.DisplayName) : model.DisplayName,
                GroupName = "model",
                IsChecked = _model.SelectedModelId == id,
            };
            item.Click += (_, _) => _model.SelectModel(id);
            menu.Items.Add(item);
        }
    }

    // MARK: Images

    private async Task PickAsync()
    {
        if (XamlRoot?.ContentIslandEnvironment is not { } island) return;
        var window = Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId);
        foreach (var path in await _context.Services.Picker.PickFilesAsync(window)) await AddFileAsync(path);
    }

    private async Task PasteAsync()
    {
        if (_context.Services.Drops is { } drops) await AcceptAsync(await drops.ReadClipboardAsync());
    }

    private async Task AcceptAsync(DropPayload payload)
    {
        foreach (var path in payload.Files.Concat(payload.Images)) await AddFileAsync(path);
    }

    /// <summary>Scales and encodes a picked image into a temporary copy, which is read and removed.</summary>
    private async Task AddFileAsync(string path)
    {
        if (!_model.CanCompose || _model.Attachments.Count >= ChatSessionModel.MaxAttachments) return;
        if (!ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
        {
            _model.ShowNotice(CloudStrings.T("Chat_BadImage"));
            return;
        }
        var folder = Path.Combine(Path.GetTempPath(), "D1V", "chat-images");
        try
        {
            var prepared = await new WicImagePreparer(folder).PrepareFileAsync(path, null, new FileInfo(path).Length);
            var data = await File.ReadAllBytesAsync(prepared.Path);
            if (!string.Equals(prepared.Path, path, StringComparison.OrdinalIgnoreCase)) File.Delete(prepared.Path);
            var extension = prepared.Mime.Split('/')[^1].Replace("jpeg", "jpg", StringComparison.Ordinal);
            _model.AddAttachment(data, $"image-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.{extension}", prepared.Mime);
        }
        catch (Exception e) when (e is ComposerImageException or IOException or UnauthorizedAccessException)
        {
            _model.ShowNotice(CloudStrings.T("Chat_BadImage"));
        }
    }
}
