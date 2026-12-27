using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Community;

internal static class CommunityCards
{
    private const double Width = 256;

    public static Button Card(string name, UIElement? cover, string title, string summary, string meta, Action open)
    {
        var p = Ui.Palette;
        var column = Ui.Column(4, cover,
            Ui.Text(title, D1VTypography.RowTitle, p.Text, D1VTypography.SemiBold, maxLines: 1),
            Ui.Text(summary, 13, p.SecondaryText, wrap: true, maxLines: 2),
            Ui.Text(meta, 12, p.SecondaryText, maxLines: 1));
        column.Width = Width;
        var card = new Button
        {
            Content = column,
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 12, 12),
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(card, $"{title}, {meta}");
        card.Click += (_, _) => open();
        return card;
    }

    public static UIElement Cover(Uri? url) => CloudViews.Cover(url, Width, 144);

    public static string Likes(int count, bool liked) => CloudStrings.TF(liked ? "Community_Liked" : "Community_Likes", count);

    public static string PostMeta(CommunityPost post) => string.Join(" · ", new[]
    {
        post.IsPublished ? null : CloudStrings.T("Community_Draft"),
        post.AuthorName,
        Likes(post.LikeCount, post.IsLiked),
    }.Where(s => !string.IsNullOrEmpty(s)));

    public static D1V.Controls.WrapPanel Grid(IEnumerable<UIElement> cards)
    {
        var grid = new D1V.Controls.WrapPanel();
        foreach (var card in cards) grid.Children.Add(card);
        return grid;
    }
}
