using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Composer;
using D1V.Platform.Shell;
using D1V.Workbench.Common;
using D1V.Workbench.Conversation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace D1V.Workbench.Composer;

/// <summary>
/// The pending attachments above the field, as cards: an image fills its card, a long paste shows
/// its first lines (and can be edited), any other file its name and size. A click or Space opens a
/// card, Delete removes it. The rules are <see cref="ComposerAttachmentCards"/>'.
/// </summary>
internal sealed class ComposerAttachmentCardViews(ComposerSessionState state, FrameworkElement owner, Action focusField)
{
    private const double Side = 120;
    /// <summary>How far the remove button sticks out of the card's top-right corner.</summary>
    private const double Overhang = 7;

    // The strip is rebuilt on every change: an image is decoded once.
    private readonly Dictionary<string, BitmapImage> _thumbnails = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Drops the thumbnails of attachments that are gone.</summary>
    public void Forget(IReadOnlyList<ComposerAttachment> attachments)
    {
        foreach (var path in _thumbnails.Keys.Except(attachments.Select(a => a.Path), StringComparer.OrdinalIgnoreCase).ToList())
            _thumbnails.Remove(path);
    }

    public FrameworkElement Create(ComposerAttachment attachment, D1VPalette p)
    {
        var id = attachment.Id;
        var kind = ComposerAttachmentCards.Kind(attachment);
        var card = new Button
        {
            Content = Body(attachment, kind, p),
            Width = Side, Height = Side, Padding = new Thickness(0), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
        };
        D1V.Controls.UI.StyleButton(card, p.Fill, p.Fill, p.Fill, p.Text, border: attachment.IsFailed ? p.Failure : p.Divider);
        card.Click += (_, _) => Open(id);
        var name = attachment.FailureMessage is { } failure ? attachment.Name + " · " + failure : attachment.Name;
        AutomationProperties.SetName(card, name);
        ToolTipService.SetToolTip(card, kind == ComposerCardKind.PastedText || attachment.Path.Length == 0 ? name : attachment.Path);

        var root = new Grid { Width = Side + Overhang, Height = Side + Overhang };
        root.Children.Add(card);
        if (kind == ComposerCardKind.PastedText)
        {
            var edit = CircleButton(Glyph.Edit, ViewStrings.T("ComposerEditPasted"), 22, p);
            edit.HorizontalAlignment = HorizontalAlignment.Right;
            edit.VerticalAlignment = VerticalAlignment.Bottom;
            edit.Margin = new Thickness(0, 0, Overhang + 6, 6);
            edit.Click += (_, _) => AsyncHandler.Run(() => EditAsync(id));
            root.Children.Add(edit);
        }
        var remove = CircleButton(Glyph.Close, ViewStrings.TF("ComposerRemoveNamed", attachment.Name), 20, p);
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Opacity = 0;
        remove.Click += (_, _) => Remove(id);
        root.Children.Add(remove);

        var over = false;
        var focused = false;
        void Reveal() => remove.Opacity = over || focused ? 1 : 0;
        root.PointerEntered += (_, _) => { over = true; Reveal(); };
        root.PointerExited += (_, _) => { over = false; Reveal(); };
        root.GotFocus += (_, _) => { focused = true; Reveal(); };
        root.LostFocus += (_, _) => { focused = false; Reveal(); };
        root.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Delete) return;
            e.Handled = true;
            Remove(id);
        };
        return root;
    }

    private void Remove(Guid id)
    {
        state.RemoveAttachment(id);
        focusField();
    }

    private static Button CircleButton(string glyph, string name, double size, D1VPalette p)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontFamily = D1VTypography.Icons, FontSize = 10 },
            Width = size, Height = size, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(size / 2), BorderThickness = new Thickness(1),
        };
        D1V.Controls.UI.StyleButton(button, p.Surface, p.Surface, p.Surface, p.Text, border: p.Divider);
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private FrameworkElement Body(ComposerAttachment attachment, ComposerCardKind kind, D1VPalette p) => kind switch
    {
        ComposerCardKind.PastedText => PastedText(attachment.PastedText!, p),
        ComposerCardKind.Image => Picture(attachment, p),
        _ => File(attachment, p),
    };

    private FrameworkElement Picture(ComposerAttachment attachment, D1VPalette p)
    {
        if (attachment.IsFailed) return UI.Icon(Glyph.Warning, 20, p.Failure);
        if (!attachment.IsReady) return new ProgressRing { IsActive = true, Width = 20, Height = 20 };
        if (!_thumbnails.TryGetValue(attachment.Path, out var bitmap))
        {
            // Twice the card's side, for scaled displays.
            _thumbnails[attachment.Path] = bitmap = new BitmapImage { DecodePixelWidth = (int)Side * 2 };
            _ = LoadAsync(bitmap, attachment.Path);
        }
        return new Border
        {
            Width = Side - 2, Height = Side - 2, CornerRadius = new CornerRadius(11),
            Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill },
        };
    }

    private static async Task LoadAsync(BitmapImage bitmap, string path)
    {
        try
        {
            using var file = System.IO.File.OpenRead(path);
            await bitmap.SetSourceAsync(file.AsRandomAccessStream());
        }
        // A file that is gone or not a picture leaves the card blank; sending says what is wrong.
        catch (Exception) { }
    }

    private static FrameworkElement PastedText(string text, D1VPalette p)
    {
        var lines = new StackPanel { Spacing = 1, Margin = new Thickness(9), VerticalAlignment = VerticalAlignment.Top };
        foreach (var line in ComposerAttachmentCards.PreviewLines(text))
        {
            var block = UI.Text(line, 9, p.SecondaryText);
            block.TextWrapping = TextWrapping.NoWrap;
            block.TextTrimming = TextTrimming.CharacterEllipsis;
            lines.Children.Add(block);
        }
        var badge = new Border
        {
            Child = UI.Text(ViewStrings.T("ComposerPastedBadge"), 9, p.SecondaryText, D1VTypography.SemiBold),
            Background = p.Surface, BorderBrush = p.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
        };
        return new Grid { Children = { lines, badge } };
    }

    private static FrameworkElement File(ComposerAttachment attachment, D1VPalette p)
    {
        var icon = UI.Icon(Glyph.Document, 28, p.SecondaryText);
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.VerticalAlignment = VerticalAlignment.Top;
        var name = UI.Text(attachment.Name, D1VTypography.Caption, p.Text, D1VTypography.Medium, wrap: true, maxLines: 2);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var detail = attachment.Status switch
        {
            ComposerAttachmentStatus.Failed => UI.Text(attachment.FailureMessage ?? "", 10, p.Failure, wrap: true, maxLines: 2),
            ComposerAttachmentStatus.Preparing => UI.Text(ConversationStrings.Get("Preparing"), 10, p.TertiaryText),
            _ => UI.Text(ComposerAttachmentCards.Subtitle(attachment), 10, p.TertiaryText),
        };
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        var text = UI.Column(4, name, detail);
        text.VerticalAlignment = VerticalAlignment.Bottom;
        return new Grid { Padding = new Thickness(10), Children = { icon, text } };
    }

    private void Open(Guid id)
    {
        if (state.Attachments.FirstOrDefault(a => a.Id == id) is not { } attachment) return;
        switch (ComposerAttachmentCards.Click(attachment))
        {
            case ComposerCardAction.EditText:
                AsyncHandler.Run(() => EditAsync(id));
                break;
            case ComposerCardAction.PreviewImage:
                AsyncHandler.Run(() => PreviewAsync(id));
                break;
            case ComposerCardAction.OpenFile:
                try { new ShellLauncher().Open(attachment.Path); }
                catch (Exception error) { state.Error = error.Message; }
                break;
        }
    }

    /// <summary>Edits a long paste's text before it is sent.</summary>
    private async Task EditAsync(Guid id)
    {
        // The editor closed a moment ago may still be saving: read the text after it.
        if (owner.XamlRoot is not { } root || !await D1V.Controls.UI.DialogGoneAsync(root) || state.Attachments.FirstOrDefault(a => a.Id == id)?.PastedText is not { } original) return;
        // AcceptsReturn before Text: a single-line box keeps only the first line.
        var box = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, IsSpellCheckEnabled = false,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
            Width = Math.Max(240, Math.Min(560, root.Size.Width - 96)), Height = Math.Max(120, Math.Min(360, root.Size.Height - 240)),
        };
        box.Text = ComposerAttachmentCards.EditorText(original);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(box, ViewStrings.T("ComposerPastedTitle"));
        var dialog = new ContentDialog
        {
            Title = ViewStrings.T("ComposerPastedTitle"), Content = box,
            PrimaryButtonText = ViewStrings.T("Common_Save"), CloseButtonText = ViewStrings.T("Common_Cancel"),
            XamlRoot = root, RequestedTheme = owner.ActualTheme,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 640d;
        if (await D1V.Controls.UI.ShowDialogAsync(dialog) == ContentDialogResult.Primary
            && ComposerAttachmentCards.EditedText(box.Text, original) is { } edited)
            state.UpdatePastedText(id, edited);
        focusField();
    }

    /// <summary>The picture at the window's size; the arrows step through the other attached images.</summary>
    private async Task PreviewAsync(Guid id)
    {
        if (owner.XamlRoot is not { } root) return;
        var images = ComposerAttachmentCards.Images(state.Attachments);
        var at = images.ToList().FindIndex(a => a.Id == id);
        if (at < 0) return;

        var width = Math.Max(240, root.Size.Width - 144);
        var picture = new Image { Stretch = Stretch.Uniform, Width = width, Height = Math.Max(160, root.Size.Height - 280) };
        var previous = CircleButton(Glyph.ChevronLeft, ViewStrings.T("ComposerPreviousImage"), 32, D1VPalette.For(owner.ActualTheme));
        var next = CircleButton(Glyph.ChevronRight, ViewStrings.T("ComposerNextImage"), 32, D1VPalette.For(owner.ActualTheme));
        var buttons = UI.Row(8, previous, next);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        buttons.Visibility = images.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var dialog = new ContentDialog
        {
            Content = UI.Column(8, picture, buttons), CloseButtonText = ViewStrings.T("Common_Close"),
            DefaultButton = ContentDialogButton.Close, XamlRoot = root, RequestedTheme = owner.ActualTheme,
        };
        dialog.Resources["ContentDialogMaxWidth"] = width + 96;

        void Show(int index)
        {
            at = Math.Clamp(index, 0, images.Count - 1);
            var bitmap = new BitmapImage();
            picture.Source = bitmap;
            _ = LoadAsync(bitmap, images[at].Path);
            dialog.Title = images[at].Name;
            AutomationProperties.SetName(picture, images[at].Name);
            previous.IsEnabled = at > 0;
            next.IsEnabled = at < images.Count - 1;
        }

        previous.Click += (_, _) => Show(at - 1);
        next.Click += (_, _) => Show(at + 1);
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
            e.Handled = true;
            Show(at + (e.Key == VirtualKey.Left ? -1 : 1));
        };
        Show(at);
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        focusField();
    }
}
