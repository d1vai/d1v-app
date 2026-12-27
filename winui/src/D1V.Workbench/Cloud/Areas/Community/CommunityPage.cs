using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using D1V.Workbench.Onboarding;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>Posts, components, skills and the user's own posts (CommunityView.swift).</summary>
public sealed partial class CommunityPage : CloudDataView
{
    private readonly CommunityModel _model;
    private readonly SelectorBar _sections = new();
    private readonly TextBox _search;
    private readonly ComboBox _sort = new() { MinWidth = 150 };
    private readonly ComboBox _category = new() { MinWidth = 170 };
    private readonly Button _share;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());
    private readonly DispatcherQueueTimer _debounce;
    private bool _filling;

    public CommunityPage(CloudContext context, CommunityModel model) : base(context)
    {
        _model = model;
        foreach (var section in Enum.GetValues<CommunitySection>())
            _sections.Items.Add(new SelectorBarItem { Text = CloudStrings.T("Community_Section_" + section), Tag = section });
        _sections.SelectedItem = _sections.Items[0];
        _sections.SelectionChanged += (_, _) => { Refresh(); Render(); };
        AutomationProperties.SetName(_sections, CloudStrings.T("Community_Sections"));

        _search = new TextBox { PlaceholderText = CloudStrings.T("Community_Search") };
        AutomationProperties.SetName(_search, CloudStrings.T("Community_Search"));
        _debounce = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(350);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => Load(force: false);
        _search.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };

        foreach (var sort in Enum.GetValues<CommunitySort>()) _sort.Items.Add(CloudStrings.T("Community_Sort_" + sort));
        _sort.SelectedIndex = (int)model.Sort;
        AutomationProperties.SetName(_sort, CloudStrings.T("Community_SortName"));
        _sort.SelectionChanged += (_, _) => { model.Sort = (CommunitySort)Math.Max(0, _sort.SelectedIndex); Render(); };
        AutomationProperties.SetName(_category, CloudStrings.T("Community_Category"));
        _category.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            model.Category = _category.SelectedIndex > 0 ? (string)((ComboBoxItem)_category.SelectedItem).Tag : "";
            Load(force: false);
        };

        _share = Ui.Button(CloudStrings.T("Community_Share"), (_, _) => Run(ShareAsync), accent: true);
        var account = Ui.Button(CloudStrings.T("Account_Title"), (_, _) => Context.Navigator.Push(new AccountRoute()), glyph: "\uE77B");
        var refresh = Ui.IconButton("\uE72C", CloudStrings.T("Cloud_Refresh"), P, (_, _) => Refresh());
        var header = Ui.Column(10,
            Ui.Columns("*,Auto,Auto", 8, CloudUi.Heading(CloudPages.Title(CloudPage.Community), P), refresh, account),
            _sections,
            _search,
            CloudViews.Actions(_sort, _category, _share));
        header.Margin = new Thickness(24, 16, 24, 0);
        Content = Ui.Rows("Auto,*", header, _scroller);
        Watch(a => model.Changed += a, a => model.Changed -= a);
    }

    private CommunitySection Section => _sections.SelectedItem?.Tag is CommunitySection s ? s : CommunitySection.Posts;

    public override void Refresh() => Load(force: true);

    private void Load(bool force)
    {
        if (Context.Services.Online.IsOnline) Run(() => _model.LoadAsync(Section, _search.Text, force));
    }

    protected override void Render()
    {
        var section = Section;
        _sort.Visibility = section is CommunitySection.Posts or CommunitySection.Mine ? Visibility.Visible : Visibility.Collapsed;
        _category.Visibility = section == CommunitySection.Components ? Visibility.Visible : Visibility.Collapsed;
        _share.Visibility = section == CommunitySection.Mine ? Visibility.Visible : Visibility.Collapsed;
        _search.Visibility = section == CommunitySection.Mine ? Visibility.Collapsed : Visibility.Visible;
        FillCategories();

        var body = section switch
        {
            CommunitySection.Components => CloudViews.Remote(_model.Components, list => Cards(list.Select(Component), "Community_NoComponents"), Refresh),
            CommunitySection.Skills => CloudViews.Remote(_model.Skills, list => Cards(list.Select(Skill), "Community_NoSkills"), Refresh),
            _ => CloudViews.Remote(_model.Posts, _ => Cards(_model.VisiblePosts(section == CommunitySection.Mine).Select(Post),
                section == CommunitySection.Mine ? "Community_NothingShared" : "Community_NoPosts"), Refresh),
        };
        var page = Ui.Column(0, body);
        page.Margin = new Thickness(24, 12, 12, 24);
        var offset = _scroller.VerticalOffset;
        _scroller.Content = page;
        if (offset > 0) _scroller.ChangeView(null, offset, null, disableAnimation: true);
    }

    private void FillCategories()
    {
        var categories = _model.Categories;
        var shown = _category.Items.Skip(1).Cast<ComboBoxItem>().Select(i => (string)i.Tag);
        if (_category.Items.Count > 0 && shown.SequenceEqual(categories)) return;
        _filling = true;
        _category.Items.Clear();
        _category.Items.Add(new ComboBoxItem { Content = CloudStrings.T("Community_AllCategories") });
        foreach (var category in categories) _category.Items.Add(new ComboBoxItem { Content = category.Replace('-', ' '), Tag = category });
        _category.SelectedIndex = categories.ToList().IndexOf(_model.Category) + 1;
        _filling = false;
    }

    private UIElement Cards(IEnumerable<UIElement> cards, string emptyKey)
    {
        var list = cards.ToList();
        if (list.Count > 0) return CommunityCards.Grid(list);
        var query = _search.Text.Trim();
        return query.Length > 0 && Section != CommunitySection.Mine
            ? Ui.EmptyState(Glyph.Search, CloudStrings.TF("Community_NoMatch", query), null, P)
            : Ui.EmptyState("\uE716", CloudStrings.T(emptyKey), CloudStrings.T(emptyKey + "Detail"), P);
    }

    private UIElement Post(CommunityPost post)
    {
        var card = CommunityCards.Card(post.Title, CommunityCards.Cover(post.Cover), post.Title, post.Summary, CommunityCards.PostMeta(post),
            () => Context.Navigator.Push(new CommunityPostRoute(post.Slug)));
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.MenuItem(CloudStrings.T(post.IsLiked ? "Community_Unlike" : "Community_Like"), null,
            () => Run(() => LikeAsync(post))));
        menu.Items.Add(Ui.MenuItem(CloudStrings.T("Community_CopyLink"), Glyph.Copy, () => Ui.CopyText(post.ShareUrl.AbsoluteUri)));
        if (post.LiveUrl is { } live)
            menu.Items.Add(Ui.MenuItem(CloudStrings.T("Community_OpenLive"), Glyph.Globe, () => Context.Shell.OpenWeb(live)));
        if (post.UserId is { } owner && owner == _model.UserId)
            menu.Items.Add(Ui.MenuItem(CloudStrings.T(post.IsPublished ? "Community_Unpublish" : "Community_Publish"), null,
                () => Run(() => SetPublishedAsync(post, !post.IsPublished))));
        card.ContextFlyout = menu;
        return card;
    }

    private async Task LikeAsync(CommunityPost post) => await CloudViews.ReportAsync(this, (await _model.ToggleLikeAsync(post)).Error);

    private async Task SetPublishedAsync(CommunityPost post, bool publish)
    {
        if (!await CloudViews.ConfirmAsync(this, CloudStrings.TF(publish ? "Community_PublishTitle" : "Community_UnpublishTitle", post.Title),
                CloudStrings.T(publish ? "Community_PublishDetail" : "Community_UnpublishDetail"),
                CloudStrings.T(publish ? "Community_Publish" : "Community_Unpublish"))) return;
        await CloudViews.ReportAsync(this, await _model.SetPublishedAsync(post, publish));
    }

    private UIElement Component(CommunityComponent component) => CommunityCards.Card(component.Title, CommunityCards.Cover(component.PreviewImage),
        component.Title, component.Summary,
        component.Category.Replace('-', ' ') + " · " + CommunityCards.Likes(component.LikeCount, component.IsLiked),
        () => Run(() => CommunityDetailDialogs.ShowAsync(this, Context, _model, component)));

    private UIElement Skill(CommunitySkill skill) => CommunityCards.Card(skill.Name, null, skill.Name, skill.Summary,
        string.Join(" · ", new[] { skill.PublisherName, skill.Category, skill.Version }.Where(s => !string.IsNullOrEmpty(s))),
        () => Run(() => CommunityDetailDialogs.ShowAsync(this, Context, skill)));

    private async Task ShareAsync()
    {
        if (XamlRoot is null) return;
        var projects = Context.Cloud.Projects;
        await projects.LoadAsync();
        if (await ShareProjectDialog.ShowAsync(this, new ShareProjectModel(_model.Api, projects.Projects)))
            await _model.LoadAsync(CommunitySection.Posts, "", force: true);
    }
}
