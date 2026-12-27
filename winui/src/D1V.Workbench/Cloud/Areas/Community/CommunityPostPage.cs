using D1V.Controls.Markdown;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>A shared project: cover, author, like, text and the live app (PostDetailView).</summary>
public sealed partial class CommunityPostPage : CloudDataView
{
    private readonly CommunityModel _model;
    private readonly string _slug;
    private readonly CloudRemote<CommunityPost> _detail = new();
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());

    public CommunityPostPage(CloudContext context, CommunityModel model, string slug) : base(context)
    {
        _model = model;
        _slug = slug;
        Content = _scroller;
        Watch(_detail);
        Watch(a => model.Changed += a, a => model.Changed -= a);
    }

    public override void Refresh()
    {
        if (Context.Services.Online.IsOnline) Run(() => _detail.LoadAsync(() => _model.Api.PostAsync(_slug)));
    }

    /// <summary>The list's copy (fresh likes) with the detail's full text.</summary>
    private CommunityPost? Post
    {
        get
        {
            var listed = _model.Posts.Value?.FirstOrDefault(p => p.Slug == _slug);
            if (_detail.Value is not { } detail) return listed;
            if (listed is null) return detail;
            return listed with
            {
                Content = listed.Content.Length > 0 ? listed.Content : detail.Content,
                EmbedUrl = listed.EmbedUrl ?? detail.EmbedUrl,
                Tags = listed.Tags.Count > 0 ? listed.Tags : detail.Tags,
            };
        }
    }

    protected override void Render()
    {
        if (Post is not { } post)
        {
            CloudViews.SetPage(_scroller, Ui.Column(0, CloudViews.Remote(_detail, _ => new Grid(), Refresh)));
            return;
        }
        var author = post.AuthorName.Length == 0 ? null : (UIElement)Ui.Row(8, CloudViews.Person(post.AuthorPicture, post.AuthorName, 28),
            post.AuthorSlug is { Length: > 0 } slug
                ? Link(post.AuthorName, () => Context.Navigator.Push(new PublicUserRoute(slug)))
                : Ui.Text(post.AuthorName, 13, P.Text),
            post.PublishedDate is { } date ? Ui.Text(ProjectText.Date(date), 13, P.SecondaryText) : null);
        var like = Ui.Button(CommunityCards.Likes(post.LikeCount, post.IsLiked), (_, _) => Run(() => LikeAsync(post)));
        var live = post.LiveUrl is { } url
            ? Ui.Button(CloudStrings.T("Community_OpenLive"), (_, _) => Context.Shell.OpenWeb(url), accent: true, glyph: Glyph.Globe)
            : null;
        var page = Ui.Column(12,
            post.Cover is null ? null : CloudViews.Cover(post.Cover, 480, 270),
            CloudUi.Heading(post.Title, P),
            author,
            CloudViews.Actions(like, live,
                Ui.Button(CloudStrings.T("Community_OpenPost"), (_, _) => Context.Shell.OpenWeb(post.ShareUrl)),
                Ui.Button(CloudStrings.T("Community_CopyLink"), (_, _) => Ui.CopyText(post.ShareUrl.AbsoluteUri), glyph: Glyph.Copy)),
            post.Tags.Count == 0 ? null : Ui.Text(string.Join("  ", post.Tags.Select(t => "#" + t)), 12, P.SecondaryText, wrap: true),
            post.Summary.Length == 0 ? null : Ui.Text(post.Summary, 14, P.Text, wrap: true, selectable: true),
            post.Content.Length == 0 || post.Content == post.Summary ? null : new MarkdownView { Text = post.Content });
        CloudViews.SetPage(_scroller, page);
    }

    private async Task LikeAsync(CommunityPost post)
    {
        var (updated, error) = await _model.ToggleLikeAsync(post);
        // Opened from somewhere the list does not cover: keep the answer here.
        if (_model.Posts.Value?.Any(p => p.Id == updated.Id) != true) _detail.Set(updated);
        await CloudViews.ReportAsync(this, error);
    }

    private static HyperlinkButton Link(string text, Action open)
    {
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(0) };
        link.Click += (_, _) => open();
        return link;
    }
}
