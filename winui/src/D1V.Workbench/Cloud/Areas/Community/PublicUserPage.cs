using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>A member's public profile, activity and shared projects (PublicUserView.swift).</summary>
public sealed partial class PublicUserPage : CloudDataView
{
    private readonly PublicUserModel _model;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());

    public PublicUserPage(CloudContext context, CommunityModel community, string slug) : base(context)
    {
        _model = new PublicUserModel(community, slug);
        Content = _scroller;
        Watch(_model.User);
        Watch(_model.Activity);
        Watch(a => community.Changed += a, a => community.Changed -= a);
    }

    public override void Refresh()
    {
        if (Context.Services.Online.IsOnline) Run(_model.LoadAsync);
    }

    protected override void Render() => CloudViews.SetPage(_scroller, Ui.Column(0, CloudViews.Remote(_model.User, Profile, Refresh)));

    private UIElement Profile(PublicUser user)
    {
        var site = CloudLinks.Web(user.CompanyWebsite);
        var link = site is null ? null : new HyperlinkButton { Content = site.Host, Padding = new Thickness(0) };
        if (link is not null) link.Click += (_, _) => Context.Shell.OpenWeb(site!);
        var shared = _model.SharedPosts;
        return Ui.Column(16,
            Ui.Row(14, CloudViews.Person(user.Picture, user.Slug, 72), Ui.Column(3,
                CloudUi.Heading("@" + user.Slug, P),
                user.IsCompany && user.CompanyName.Length > 0 ? Ui.Text(user.CompanyName, 13, P.SecondaryText) : null,
                link)),
            Ui.Button(CloudStrings.T("Cloud_OpenOnWeb"), (_, _) => Context.Shell.OpenWeb(CommunityLinks.User(user.Slug))),
            _model.Activity.Value is { Count: > 0 } days ? CloudUi.Section(CloudStrings.T("Community_Activity"), P,
                Ui.Text(CloudStrings.TF("Community_ActivitySummary", days.Sum(d => d.Count), days.Count(d => d.Count > 0)), 13, P.SecondaryText, wrap: true),
                Heatmap(days)) : null,
            shared.Count == 0 ? null : Ui.Column(8, Ui.SectionTitle(CloudStrings.T("Community_SharedProjects"), P),
                CommunityCards.Grid(shared.Select(post => (UIElement)CommunityCards.Card(post.Title, CommunityCards.Cover(post.Cover), post.Title,
                    post.Summary, CommunityCards.PostMeta(post), () => Context.Navigator.Push(new CommunityPostRoute(post.Slug)))))));
    }

    private UIElement Heatmap(IReadOnlyList<ActivityDay> days)
    {
        var peak = Math.Max(1, days.Max(d => d.Count));
        var accent = P.Accent is SolidColorBrush solid ? solid.Color : Microsoft.UI.Colors.DodgerBlue;
        var row = Ui.Row(3);
        foreach (var week in PublicUserModel.Weeks(days))
        {
            var column = Ui.Column(3);
            foreach (var count in week)
                column.Children.Add(new Border
                {
                    Width = 11, Height = 11, CornerRadius = new CornerRadius(2),
                    Background = count switch
                    {
                        null => P.Transparent,
                        0 => P.Fill,
                        { } n => new SolidColorBrush(accent) { Opacity = 0.25 + 0.75 * Math.Sqrt((double)n / peak) },
                    },
                });
            row.Children.Add(column);
        }
        var scroller = new ScrollViewer
        {
            Content = row,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Padding = new Thickness(0, 0, 0, 12),
        };
        AutomationProperties.SetName(scroller, CloudStrings.T("Community_Activity"));
        // The newest weeks are at the right.
        scroller.Loaded += (_, _) => scroller.ChangeView(double.MaxValue, null, null, disableAnimation: true);
        return scroller;
    }
}
