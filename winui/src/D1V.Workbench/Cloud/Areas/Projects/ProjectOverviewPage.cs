using System.ComponentModel;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using D1V.Controls.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Summary of a project (ProjectOverviewView.swift): addresses, latest deployment, repository, integrations, details.</summary>
public sealed partial class ProjectOverviewPage : UserControl
{
    private readonly CloudContext _context;
    private readonly ProjectDetailModel _model;
    private readonly ScrollViewer _scroller;

    public ProjectOverviewPage(CloudContext context)
    {
        _context = context;
        _model = context.Project!;
        IsTabStop = false;
        _scroller = Ui.PageScroller(new Grid());
        Content = _scroller;
        Loaded += (_, _) =>
        {
            _model.PropertyChanged -= OnChanged;
            _model.PropertyChanged += OnChanged;
            Update();
        };
        Unloaded += (_, _) => _model.PropertyChanged -= OnChanged;
        Update();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        if (_model.Project is not { } project) return;
        var p = Ui.Palette;
        var page = Ui.Column(16,
            Actions(project),
            CloudUi.Section(CloudStrings.T("Overview_Addresses"), p,
                project.PreviewUrl is { } preview ? Address("Overview_Preview", preview, p) : null,
                project.ProductionUrl is { } production ? Address("Overview_Production", production, p) : null,
                project.PreviewUrl is null && project.ProductionUrl is null ? Note(CloudStrings.T("Overview_NotDeployed"), p) : null),
            CloudUi.Section(CloudStrings.T("Overview_LatestDeployment"), p, LatestDeployment(p)),
            string.IsNullOrEmpty(project.RepositoryFullName) && project.CurrentBranch is null ? null :
                CloudUi.Section(CloudStrings.T("Overview_Repository"), p,
                    string.IsNullOrEmpty(project.RepositoryFullName) ? null : Fact(CloudStrings.T("Overview_Repository"), project.RepositoryFullName, p),
                    project.CurrentBranch is { } branch ? Fact(CloudStrings.T("Overview_Branch"), branch, p) : null),
            CloudUi.Section(CloudStrings.T("Overview_Integrations"), p,
                Integration("Tab_Database", project.HasDatabase, p),
                Integration("Tab_Payments", project.HasPayments, p),
                Integration("Tab_Analytics", project.HasAnalytics, p)),
            CloudUi.Section(CloudStrings.T("Overview_Details"), p,
                project.CreatedDate is { } created ? Fact(CloudStrings.T("Overview_Created"), ProjectText.Date(created), p) : null,
                Fact(CloudStrings.T("Overview_ProjectId"), project.Id, p),
                Ui.Button(CloudStrings.T("Overview_CopyId"), (_, _) => Ui.CopyText(project.Id), glyph: Glyph.Copy)));
        page.MaxWidth = CloudUi.ContentWidth;
        page.Padding = new Thickness(24, 16, 24, 24);
        var offset = _scroller.VerticalOffset;
        _scroller.Content = page;
        if (offset > 0) _scroller.ChangeView(null, offset, null, disableAnimation: true);
    }

    private UIElement Actions(CloudProject project)
    {
        var chat = Ui.Button(CloudStrings.T("Overview_OpenChat"),
            (_, _) => _context.Navigator.Replace(new ProjectRoute(project.Id, ProjectTab.Chat)), accent: true, glyph: Glyph.Chat);
        var preview = project.PreviewUrl is { } url
            ? Ui.Button(CloudStrings.T("Overview_OpenPreview"), (_, _) => _context.Shell.OpenWeb(url), glyph: Glyph.Globe)
            : null;
        var web = Ui.Button(CloudStrings.T("Cloud_OpenOnWeb"), (_, _) => _context.Shell.OpenWeb(CloudLinks.ProjectPage(project.Id)));
        var refresh = Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => D1V.Controls.AsyncHandler.Run(_model.LoadAsync));
        var row = new D1V.Controls.WrapPanel();
        foreach (var button in new[] { chat, preview, web, refresh })
        {
            if (button is null) continue;
            button.Margin = new Thickness(0, 0, 8, 8);
            row.Children.Add(button);
        }
        return row;
    }

    private UIElement LatestDeployment(D1VPalette p)
    {
        if (_model.Deployments.FirstOrDefault() is { } deployment)
        {
            var meta = string.Join(" · ", new[]
            {
                deployment.ShortSha, deployment.Branch, deployment.Date is { } date ? ProjectText.Relative(date, DateTimeOffset.Now) : null,
            }.Where(s => !string.IsNullOrEmpty(s)));
            return Ui.Column(4,
                Ui.Text(deployment.CommitTitle ?? deployment.ShortSha ?? deployment.Id, D1VTypography.RowTitle, p.Text, wrap: true, maxLines: 2),
                Ui.Row(8, CloudUi.StatusChip(ProjectText.Status(deployment), p),
                    CloudUi.StatusChip((CloudStrings.T(deployment.IsProduction ? "Overview_Production" : "Overview_Preview"), ProjectStatusTone.Neutral), p)),
                meta.Length > 0 ? Ui.Text(meta, 12, p.SecondaryText, wrap: true) : null);
        }
        return Note(CloudStrings.T(_model.DeploymentsState switch
        {
            CloudLoad.Failed => "Overview_DeploymentsFailed",
            CloudLoad.Loaded => "Overview_NoDeployments",
            _ => "Cloud_Loading",
        }), p);
    }

    private UIElement Address(string key, Uri url, D1VPalette p)
    {
        var link = new HyperlinkButton { Content = url.Host + url.AbsolutePath.TrimEnd('/'), Padding = new Thickness(0) };
        link.Click += (_, _) => _context.Shell.OpenWeb(url);
        return Ui.Columns("110,*", 8, Ui.Text(CloudStrings.T(key), 13, p.SecondaryText), link);
    }

    private static UIElement Fact(string name, string value, D1VPalette p) =>
        Ui.Columns("110,*", 8, Ui.Text(name, 13, p.SecondaryText), Ui.Text(value, 13, p.Text, wrap: true, selectable: true));

    private static UIElement Integration(string key, bool on, D1VPalette p) =>
        Ui.Columns("110,*", 8, Ui.Text(CloudStrings.T(key), 13, p.SecondaryText), Ui.Row(0, CloudUi.StatusChip(
            (CloudStrings.T(on ? "Overview_On" : "Overview_NotSetUp"), on ? ProjectStatusTone.Success : ProjectStatusTone.Neutral), p)));

    private static TextBlock Note(string text, D1VPalette p) => Ui.Text(text, 13, p.SecondaryText, wrap: true);
}
