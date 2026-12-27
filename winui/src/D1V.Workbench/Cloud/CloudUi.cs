using D1V.Controls.Theme;
using D1V.Workbench.Common;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace D1V.Workbench.Cloud;

/// <summary>Small pieces the cloud pages share.</summary>
public static class CloudUi
{
    public const double ContentWidth = 820;

    public static TextBlock Heading(string text, D1VPalette p, double size = D1VTypography.PageTitle)
    {
        var block = Ui.Text(text, size, p.Text, FontWeights.SemiBold, wrap: true, maxLines: 2);
        AutomationProperties.SetHeadingLevel(block, AutomationHeadingLevel.Level1);
        return block;
    }

    public static Border StatusChip((string Text, ProjectStatusTone Tone) status, D1VPalette p) => Ui.Chip(status.Text, status.Tone switch
    {
        ProjectStatusTone.Success => p.Success,
        ProjectStatusTone.Info => p.Link,
        ProjectStatusTone.Warning => p.Waiting,
        ProjectStatusTone.Danger => p.Failure,
        _ => p.SecondaryText,
    }, p.Fill);

    /// <summary>The project's emoji in a rounded square.</summary>
    public static Border Avatar(string? emoji, D1VPalette p, double size = 40) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 4),
        Background = p.Fill,
        VerticalAlignment = VerticalAlignment.Top,
        Child = new TextBlock
        {
            Text = string.IsNullOrEmpty(emoji) ? "📦" : emoji, FontFamily = Ui.Emoji, FontSize = size * 0.5,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        },
    };

    /// <summary>A titled card of a detail page.</summary>
    public static FrameworkElement Section(string title, D1VPalette p, params UIElement?[] rows) =>
        Ui.Column(6, Ui.SectionTitle(title, p), Ui.Card(Ui.Column(8, rows), p));

    public static InfoBar Notice(string message, InfoBarSeverity severity) => new()
    {
        IsOpen = true, IsClosable = false, Severity = severity, Message = message,
    };
}
