using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Creating a project from a prompt, optionally from a template (NewProjectView.swift). Stays open while it creates.</summary>
public sealed partial class NewProjectDialog : ContentDialog
{
    private readonly ProjectsModel _model;
    private readonly TextBox _prompt;
    private readonly ComboBox _template;
    private readonly TextBlock _templateDetail;
    private readonly InfoBar _error;
    private readonly FrameworkElement _progress;
    private IReadOnlyList<ProjectTemplate> _templates = [];
    private bool _creating;

    public NewProjectDialog(ProjectsModel model)
    {
        _model = model;
        var p = Ui.Palette;
        Title = CloudStrings.T("Projects_New");
        PrimaryButtonText = CloudStrings.T("New_Create");
        CloseButtonText = CloudStrings.T("New_Cancel");
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;

        _prompt = new TextBox
        {
            Header = CloudStrings.T("New_PromptHeader"),
            PlaceholderText = CloudStrings.T("New_PromptPlaceholder"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 120,
            MaxHeight = 240,
        };
        AutomationProperties.SetName(_prompt, CloudStrings.T("New_PromptHeader"));
        _prompt.TextChanged += (_, _) => Update();
        _template = new ComboBox { Header = CloudStrings.T("New_Template"), HorizontalAlignment = HorizontalAlignment.Stretch };
        _template.Items.Add(CloudStrings.T("New_Automatic"));
        _template.SelectedIndex = 0;
        _templateDetail = Ui.Text(CloudStrings.T("New_AutomaticDetail"), 12, p.SecondaryText, wrap: true);
        _template.SelectionChanged += (_, _) => _templateDetail.Text =
            Selected?.Summary is { Length: > 0 } summary ? summary : CloudStrings.T("New_AutomaticDetail");
        _error = CloudUi.Notice("", InfoBarSeverity.Error);
        _error.Visibility = Visibility.Collapsed;
        _progress = Ui.Row(8, new ProgressRing { IsActive = true, Width = 18, Height = 18 },
            Ui.Text(CloudStrings.T("New_Creating"), D1VTypography.Caption, p.SecondaryText, wrap: true));
        _progress.Visibility = Visibility.Collapsed;
        var column = Ui.Column(12, _prompt, Ui.Text(CloudStrings.T("New_PromptFooter"), 12, p.SecondaryText, wrap: true),
            _template, _templateDetail, _error, _progress);
        column.MinWidth = 360;
        Content = column;

        PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            D1V.Controls.AsyncHandler.Run(CreateAsync);
        };
        // Escape must not drop a request that is already making a project.
        Closing += (_, args) => args.Cancel = _creating;
        Opened += (_, _) => D1V.Controls.AsyncHandler.Run(LoadTemplatesAsync);
    }

    public CloudProject? Created { get; private set; }
    public bool HitPlanLimit { get; private set; }

    private ProjectTemplate? Selected => _template.SelectedIndex > 0 && _template.SelectedIndex <= _templates.Count
        ? _templates[_template.SelectedIndex - 1] : null;

    private async Task LoadTemplatesAsync()
    {
        _prompt.Focus(FocusState.Programmatic);
        _templates = await _model.TemplatesAsync();
        foreach (var template in _templates) _template.Items.Add(template.Name);
    }

    private void Update()
    {
        IsPrimaryButtonEnabled = !_creating && ProjectsModel.IsValidPrompt(_prompt.Text);
        _prompt.IsEnabled = _template.IsEnabled = !_creating;
        _progress.Visibility = _creating ? Visibility.Visible : Visibility.Collapsed;
        CloseButtonText = _creating ? "" : CloudStrings.T("New_Cancel");
    }

    private async Task CreateAsync()
    {
        if (_creating || !ProjectsModel.IsValidPrompt(_prompt.Text)) return;
        _creating = true;
        _error.Visibility = Visibility.Collapsed;
        Update();
        CreateOutcome outcome;
        try { outcome = await _model.CreateAsync(_prompt.Text, Selected?.TemplateRepo); }
        finally
        {
            _creating = false;
            Update();
        }
        switch (outcome)
        {
            case CreateOutcome.Failed failed:
                _error.Message = failed.Message;
                _error.Visibility = Visibility.Visible;
                return;
            case CreateOutcome.Created created:
                Created = created.Project;
                break;
            case CreateOutcome.PlanLimit:
                HitPlanLimit = true;
                break;
        }
        Hide();
    }
}
