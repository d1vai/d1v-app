using System.ComponentModel;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>The account's projects (ProjectsView.swift): search, open, create.</summary>
public sealed partial class ProjectsPage : UserControl, ICloudPage
{
    private readonly CloudContext _context;
    private readonly ProjectsModel _model;
    private readonly TextBox _search;
    private readonly TextBlock _count;
    private readonly InfoBar _error;
    private readonly ListView _list;
    private readonly ContentControl _state;
    private string? _listed;

    public ProjectsPage(CloudContext context)
    {
        _context = context;
        _model = context.Cloud.Projects;
        IsTabStop = false;
        var p = Ui.Palette;

        _count = Ui.Text("", 13, p.SecondaryText);
        var create = Ui.Button(CloudStrings.T("Projects_New"), (_, _) => D1V.Controls.AsyncHandler.Run(NewProjectAsync), accent: true, glyph: Glyph.Add);
        var refresh = Ui.IconButton("\uE72C", CloudStrings.T("Cloud_Refresh"), p, (_, _) => Refresh());
        _search = new TextBox { PlaceholderText = CloudStrings.T("Projects_Search") };
        AutomationProperties.SetName(_search, CloudStrings.T("Projects_Search"));
        _search.TextChanged += (_, _) => Update();
        _error = CloudUi.Notice("", InfoBarSeverity.Error);
        var retry = new Button { Content = CloudStrings.T("Cloud_TryAgain") };
        retry.Click += (_, _) => Refresh();
        _error.ActionButton = retry;

        var title = Ui.Columns("*,Auto,Auto", 8, Ui.Column(2, CloudUi.Heading(D1V.Workbench.Onboarding.CloudPages.Title(D1V.Workbench.Onboarding.CloudPage.Projects), p), _count), refresh, create);
        var header = Ui.Column(10, title, _search, _error);
        header.Margin = new Thickness(24, 16, 24, 8);
        header.MaxWidth = CloudUi.ContentWidth;

        _list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, Padding = new Thickness(12, 0, 12, 12), MaxWidth = CloudUi.ContentWidth };
        AutomationProperties.SetName(_list, D1V.Workbench.Onboarding.CloudPages.Title(D1V.Workbench.Onboarding.CloudPage.Projects));
        _list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is FrameworkElement { Tag: string id }) _context.Navigator.Push(new ProjectRoute(id));
        };
        _state = new ContentControl
        {
            IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        var body = new Grid();
        body.Children.Add(_list);
        body.Children.Add(_state);
        Content = Ui.Rows("Auto,*", header, body);

        Loaded += (_, _) =>
        {
            _model.PropertyChanged -= OnChanged;
            _model.PropertyChanged += OnChanged;
            // The list already loaded shows at once and is replaced by the server's.
            Refresh();
            Update();
        };
        Unloaded += (_, _) => _model.PropertyChanged -= OnChanged;
        Update();
    }

    public void Refresh()
    {
        if (!_context.Services.Online.IsOnline) return;
        D1V.Controls.AsyncHandler.Run(() => Task.WhenAll(_model.LoadAsync(force: true), _context.Account.RefreshMembershipAsync()));
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        var p = Ui.Palette;
        _error.Message = _model.Error ?? "";
        _error.Visibility = _model.Error is not null && _model.HasData ? Visibility.Visible : Visibility.Collapsed;
        _count.Text = _model.Projects.Count > 0 ? ProjectText.Count("Projects_Count", _model.Projects.Count) : "";
        var visible = _model.Filtered(_search.Text);

        FrameworkElement? state = _model.State switch
        {
            CloudLoad.Failed => Ui.EmptyState("\uE783", CloudStrings.T("Cloud_LoadFailed"), _model.Error, p, CloudStrings.T("Cloud_TryAgain"), (_, _) => Refresh()),
            CloudLoad.Idle or CloudLoad.Loading => Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, p, spinner: true),
            _ when _model.Projects.Count == 0 => Ui.EmptyState("\uE71D", CloudStrings.T("Projects_EmptyTitle"), CloudStrings.T("Projects_EmptyDetail"), p,
                CloudStrings.T("Projects_New"), (_, _) => D1V.Controls.AsyncHandler.Run(NewProjectAsync)),
            _ when visible.Count == 0 => Ui.EmptyState(Glyph.Search, CloudStrings.TF("Projects_NoMatch", _search.Text.Trim()), null, p),
            _ => null,
        };
        _state.Content = state;
        _state.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        _list.Visibility = state is null ? Visibility.Visible : Visibility.Collapsed;

        // Rebuilt only when what it shows changed, so a refresh keeps the scroll position.
        var listed = string.Join('\n', visible.Select(x => $"{x.Id}|{x.UpdatedAt}|{x.Name}|{x.Summary}|{x.Emoji}|{ProjectText.Status(x).Text}"));
        if (listed == _listed) return;
        _listed = listed;
        _list.Items.Clear();
        foreach (var project in visible) _list.Items.Add(Row(project));
    }

    private static FrameworkElement Row(CloudProject project)
    {
        var p = Ui.Palette;
        var status = ProjectText.Status(project);
        var updated = project.UpdatedDate is { } date
            ? CloudStrings.TF("Projects_Updated", ProjectText.Relative(date, DateTimeOffset.Now))
            : null;
        var row = Ui.Columns("Auto,*", 12, CloudUi.Avatar(project.Emoji, p), Ui.Column(3,
            Ui.Text(project.DisplayName, D1VTypography.RowTitle, p.Text, D1VTypography.SemiBold, maxLines: 1),
            project.Summary.Length > 0 ? Ui.Text(project.Summary, 13, p.SecondaryText, wrap: true, maxLines: 2) : null,
            Ui.Row(8, CloudUi.StatusChip(status, p), updated is null ? null : Ui.Text(updated, 12, p.SecondaryText))));
        row.Padding = new Thickness(0, 8, 0, 8);
        row.Tag = project.Id;
        AutomationProperties.SetName(row, $"{project.DisplayName}, {status.Text}");
        return row;
    }

    private async Task NewProjectAsync()
    {
        if (XamlRoot is null) return;
        if (!_model.CanCreate) { await PlanLimitAsync(); return; }
        var dialog = new NewProjectDialog(_model) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        if (dialog.Created is { } project) _context.Navigator.Push(new ProjectRoute(project.Id));
        else if (dialog.HitPlanLimit) await PlanLimitAsync();
    }

    private async Task PlanLimitAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = CloudStrings.T("Limit_Title"),
            Content = new TextBlock { Text = CloudStrings.T("Limit_Detail"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = CloudStrings.T("Limit_ViewPlans"),
            CloseButtonText = CloudStrings.T("Limit_NotNow"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await D1V.Controls.UI.ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (CloudAreas.Find(new PlanRoute()) is not null) _context.Navigator.Push(new PlanRoute());
        else _context.Shell.ShowSettings("account");
    }
}
