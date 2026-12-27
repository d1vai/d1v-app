using System.ComponentModel;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud;

/// <summary>
/// A project's page: its identity, the section tabs and the tab shown. A tab's view comes from
/// the area that handles it and is kept while the page is; other tabs open on d1v.ai.
/// </summary>
public sealed partial class ProjectDetailView : UserControl, ICloudPage
{
    private readonly CloudContext _context;
    private readonly CloudEntry _entry;
    private readonly ProjectDetailModel _model;
    private readonly Dictionary<ProjectTab, UIElement> _tabs = [];
    private readonly ContentControl _header = new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl _body;
    private readonly SelectorBar _bar = new();
    private ProjectTab? _shown;

    public ProjectDetailView(CloudContext context, CloudEntry entry)
    {
        _context = context;
        _entry = entry;
        var route = (ProjectRoute)entry.Route;
        _model = new ProjectDetailModel(context.Cloud.Projects, route.ProjectId);
        IsTabStop = false;
        _body = new ContentControl
        {
            IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        foreach (var tab in Enum.GetValues<ProjectTab>())
            _bar.Items.Add(new SelectorBarItem { Text = CloudStrings.T("Tab_" + tab), Tag = tab });
        AutomationProperties.SetName(_bar, CloudStrings.T("Tabs_Name"));
        _bar.SelectedItem = _bar.Items.First(i => (ProjectTab)i.Tag == route.Tab);
        _bar.SelectionChanged += (_, _) =>
        {
            if (_bar.SelectedItem?.Tag is ProjectTab tab) _context.Navigator.Replace(new ProjectRoute(_model.ProjectId, tab));
        };
        var tabs = new ScrollViewer
        {
            Content = _bar,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Margin = new Thickness(12, 0, 12, 0),
        };
        _header.Margin = new Thickness(24, 12, 24, 8);
        Content = Ui.Rows("Auto,Auto,Auto,*", _header, tabs, Ui.Divider(Ui.Palette), _body);

        Loaded += (_, _) =>
        {
            Unsubscribe();
            _model.PropertyChanged += OnChanged;
            _context.Navigator.Changed += ShowTab;
            Refresh();
            Update();
        };
        Unloaded += (_, _) => Unsubscribe();
        Update();
    }

    public void Refresh()
    {
        D1V.Controls.AsyncHandler.Run(_model.LoadAsync);
        if (_shown is { } tab && tab != ProjectTab.Overview && _tabs.GetValueOrDefault(tab) is ICloudPage page) page.Refresh();
    }

    private void Unsubscribe()
    {
        _model.PropertyChanged -= OnChanged;
        _context.Navigator.Changed -= ShowTab;
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        var p = Ui.Palette;
        if (_model.Project is { } project)
        {
            var updated = project.UpdatedDate is { } date
                ? Ui.Text(CloudStrings.TF("Projects_Updated", ProjectText.Relative(date, DateTimeOffset.Now)), 12, p.SecondaryText)
                : null;
            _header.Content = Ui.Columns("Auto,*", 12, CloudUi.Avatar(project.Emoji, p, 48), Ui.Column(4,
                CloudUi.Heading(project.DisplayName, p),
                project.Summary.Length > 0 ? Ui.Text(project.Summary, 13, p.SecondaryText, wrap: true, maxLines: 3) : null,
                Ui.Row(8, CloudUi.StatusChip(ProjectText.Status(project), p), updated)));
        }
        else _header.Content = null;
        // Nothing to show yet (opened by id): the tabs wait for the project.
        if (!_model.HasData) _shown = null;
        ShowTab();
    }

    private void ShowTab()
    {
        if (_context.Navigator.Current != _entry || _entry.Route is not ProjectRoute route) return;
        if (!_model.HasData)
        {
            _body.Content = _model.Error is { } error
                ? Ui.EmptyState("\uE783", CloudStrings.T("Cloud_LoadFailed"), error, Ui.Palette, CloudStrings.T("Cloud_TryAgain"), (_, _) => Refresh())
                : Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, Ui.Palette, spinner: true);
            return;
        }
        if (_shown == route.Tab) return;
        _shown = route.Tab;
        if (_bar.SelectedItem?.Tag is not ProjectTab selected || selected != route.Tab)
            _bar.SelectedItem = _bar.Items.First(i => (ProjectTab)i.Tag == route.Tab);
        if (!_tabs.TryGetValue(route.Tab, out var view))
        {
            var context = _context with { Project = _model };
            if (CloudAreas.Find(route) is { } area) view = _tabs[route.Tab] = area.Create(route, context);
            else view = CloudHostView.Handoff(route, CloudStrings.T("Tab_" + route.Tab), _context.Shell, _context.Services.Online.IsOnline);
        }
        _body.Content = view;
    }
}
