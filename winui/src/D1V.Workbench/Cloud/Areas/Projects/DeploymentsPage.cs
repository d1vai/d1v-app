using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Deployment history, preview deploys, production releases and build logs (DeploymentsView.swift).</summary>
public sealed partial class DeploymentsPage : TabPage
{
    private readonly DeployModel _deploy;
    private readonly ComboBox _filter = new() { MinWidth = 160 };
    private CloudDeployment? _logOf;
    private Loader<string>? _log;
    private DispatcherTimer? _follow;

    public DeploymentsPage(CloudContext context) : base(context)
    {
        _deploy = new DeployModel(Api, Model.LoadAsync);
        foreach (var key in new[] { "Deployments_All", "Deployments_Preview", "Deployments_Production" }) _filter.Items.Add(T(key));
        _filter.SelectedIndex = 0;
        _filter.SelectionChanged += (_, _) => Render();
        Toolbar = Buttons(
            Ui.Button(T("Deployments_DeployPreview"), (_, _) => AsyncHandler.Run(_deploy.DeployPreviewAsync), accent: true),
            Ui.Button(T("Deployments_Release"), (_, _) => AsyncHandler.Run(ReleaseAsync)),
            _filter,
            Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()));
    }

    protected override void Start()
    {
        Model.PropertyChanged += OnModel;
        _deploy.Changed += OnDeploy;
        _deploy.Resume();
        AsyncHandler.Run(Model.LoadAsync);
    }

    protected override void Stop()
    {
        Model.PropertyChanged -= OnModel;
        _deploy.Changed -= OnDeploy;
        _deploy.Pause();
        _follow?.Stop();
    }

    public override void Refresh() => AsyncHandler.Run(_log is { } log ? log.LoadAsync : Model.LoadAsync);

    private void OnModel(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_logOf is null) Render();
    }

    private void OnDeploy()
    {
        if (_deploy.PlanLimit)
        {
            _deploy.DismissPreview();
            AsyncHandler.Run(() => Dialogs.PlanLimitAsync(this, Context));
            return;
        }
        if (_logOf is null) Render();
    }

    protected override UIElement Body()
    {
        if (_logOf is { } deployment) return LogBody(deployment);
        var column = Ui.Column(12, PreviewBanner(), ReleaseCard());
        if (Model.DeploymentsState == CloudLoad.Failed)
            column.Children.Add(Ui.EmptyState("\uE783", CloudStrings.T("Cloud_LoadFailed"), null, P, CloudStrings.T("Cloud_TryAgain"), (_, _) => Refresh()));
        else if (Model.DeploymentsState != CloudLoad.Loaded)
            column.Children.Add(Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, P, spinner: true));
        else if (Model.Deployments.Count == 0)
            column.Children.Add(Ui.EmptyState("\uE724", T("Deployments_EmptyTitle"), T("Deployments_EmptyDetail"), P));
        else
        {
            var visible = Model.Deployments.Where(d => _filter.SelectedIndex switch { 1 => !d.IsProduction, 2 => d.IsProduction, _ => true }).ToList();
            if (visible.Count == 0) column.Children.Add(Note(T("Deployments_NoMatch")));
            foreach (var item in visible) column.Children.Add(Entry(item));
        }
        return column;
    }

    private UIElement Entry(CloudDeployment d)
    {
        var meta = string.Join(" · ", new[] { d.ShortSha, d.Branch, d.Date is { } date ? ProjectText.Relative(date, DateTimeOffset.Now) : null }
            .Where(s => !string.IsNullOrEmpty(s)));
        var main = Ui.Column(4,
            Ui.Text(d.CommitTitle ?? d.ShortSha ?? d.Id, D1VTypography.RowTitle, P.Text, wrap: true, maxLines: 2),
            Ui.Row(8, CloudUi.StatusChip(ProjectText.Status(d), P),
                CloudUi.StatusChip((T(d.IsProduction ? "Deployments_Production" : "Deployments_Preview"), ProjectStatusTone.Neutral), P)),
            meta.Length > 0 ? Ui.Text(meta, 12, P.SecondaryText, wrap: true) : null);
        var url = CloudLinks.Web(d.Url);
        return Ui.Card(Row(main,
            Ui.Button(T("Deployments_Log"), (_, _) => ShowLog(d)),
            url is null ? null : Ui.Button(T("Open"), (_, _) => Context.Shell.OpenWeb(url)),
            url is null ? null : Ui.Button(T("Deployments_CopyLink"), (_, _) => Ui.CopyText(url.AbsoluteUri))), P);
    }

    private UIElement? PreviewBanner()
    {
        var state = _deploy.Preview;
        switch (state.Phase)
        {
            case PreviewDeployPhase.Building:
                return Ui.Card(Ui.Row(10, new ProgressRing { IsActive = true, Width = 18, Height = 18 },
                    Ui.Text(state.Detail is { } stage ? $"{T("Deployments_Deploying")} {stage}" : T("Deployments_Deploying"), 13, P.Text, wrap: true)), P);
            case PreviewDeployPhase.Ready or PreviewDeployPhase.Failed:
                var bar = CloudUi.Notice(state.Phase == PreviewDeployPhase.Ready ? T("Deployments_Ready") : $"{T("Deployments_Failed")} {state.Detail}".Trim(),
                    state.Phase == PreviewDeployPhase.Ready ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                bar.IsClosable = true;
                bar.CloseButtonClick += (_, _) => _deploy.DismissPreview();
                if (state.Url is { } url) bar.ActionButton = Ui.Button(T("Open"), (_, _) => Context.Shell.OpenWeb(url));
                return bar;
            default:
                return null;
        }
    }

    private UIElement? ReleaseCard()
    {
        if (_deploy.Release is not { } release)
            return _deploy.IsSubmitting ? Ui.Card(Ui.Row(10, new ProgressRing { IsActive = true, Width = 18, Height = 18 }, Note(T("Release_Starting"))), P)
                : _deploy.ReleaseError is { } message ? CloudUi.Notice(message, InfoBarSeverity.Error) : null;
        var rows = Ui.Column(6, Ui.Text(T(release.IsActive ? "Release_Running" : release.IsSucceeded ? "Release_Done" : "Release_Unfinished"),
            D1VTypography.RowTitle, P.Text, D1VTypography.Medium));
        foreach (var step in release.Steps)
        {
            var (glyph, brush) = release.StateOf(step) switch
            {
                ReleaseStepState.Done => ("\uE73E", P.Success),
                ReleaseStepState.Active => ("\uE768", P.Link),
                ReleaseStepState.Failed => ("\uE711", P.Failure),
                _ => ("\uEA3A", P.TertiaryText),
            };
            var row = Ui.Row(8, Ui.Icon(glyph, 12, brush), Ui.Text(T("Release_Step_" + step), 13, P.Text));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, $"{T("Release_Step_" + step)}: {T("Release_State_" + release.StateOf(step))}");
            rows.Children.Add(row);
        }
        if (release.IsFailed) rows.Children.Add(CloudUi.Notice(FailureText(release), InfoBarSeverity.Error));
        if (_deploy.ReleaseError is { } error) rows.Children.Add(CloudUi.Notice(error, InfoBarSeverity.Error));
        var url = CloudLinks.Web(release.ProductionUrl) ?? Model.Project?.ProductionUrl;
        rows.Children.Add(Buttons(
            release.IsFailed ? Ui.Button(CloudStrings.T("Cloud_TryAgain"), (_, _) => AsyncHandler.Run(RetryAsync), accent: true) : null,
            release.IsFailed && release.ErrorCode == "schema_migration_required"
                ? Ui.Button(T("Release_ReviewDatabase"), (_, _) => Context.Shell.OpenWeb(CloudLinks.ProjectPage(Model.ProjectId, "database"))) : null,
            release.IsSucceeded && url is not null ? Ui.Button(T("Open"), (_, _) => Context.Shell.OpenWeb(url)) : null,
            release.IsActive ? null : Ui.Button(T("Dismiss"), (_, _) => _deploy.ClearRelease())));
        return Ui.Card(rows, P);
    }

    /// <summary>The server's messages are English only, so known failures get the app's own wording.</summary>
    private static string FailureText(ProductionRelease release) => release.ErrorCode switch
    {
        "schema_migration_required" => T("Release_Error_Schema"),
        "dev_commit_changed" => T("Release_Error_CodeChanged"),
        "vercel_deployment_timeout" => T("Release_Error_Timeout"),
        "vercel_deployment_error" or "vercel_deployment_canceled" => T("Release_Error_Build"),
        "vercel_env_sync_failed" => T("Release_Error_Env"),
        _ => string.IsNullOrWhiteSpace(release.ErrorMessage) ? T("Release_Error_Other") : release.ErrorMessage.Trim(),
    };

    // MARK: Release

    private Task<bool> ConfirmPublishAsync() => Dialogs.ConfirmAsync(this,
        TF("Release_Confirm", Model.Project?.DisplayName ?? Model.ProjectId), T("Release_ConfirmDetail"), T("Release_Button"));

    private async Task RetryAsync()
    {
        if (await ConfirmPublishAsync()) await _deploy.RetryReleaseAsync();
    }

    /// <summary>The checks and choices, then the confirmation, then the release.</summary>
    private async Task ReleaseAsync()
    {
        if (_deploy.Release?.IsActive == true || _deploy.IsSubmitting) return;
        _deploy.ClearRelease();
        ReleasePreflight? checks = null;
        if (!Report(await ActionResult.RunAsync(async () => checks = await Api.PreflightAsync()))) return;
        var draft = new ReleaseDraft(checks!);
        if (!await Dialogs.FormAsync(this, T("Release_Title"), ReleaseForm(checks!, draft), T("Release_Continue"),
                () => Task.FromResult(draft.CanSubmit ? null : T("Release_Incomplete")))) return;
        if (!await ConfirmPublishAsync()) return;
        await _deploy.StartReleaseAsync(draft);
    }

    private static UIElement ReleaseForm(ReleasePreflight checks, ReleaseDraft draft)
    {
        static string Database(string raw) => raw switch
        {
            "ready" or "provisioning" or "failed" or "not_created" or "not_configured" or "legacy_shared" => T("Release_Db_" + raw),
            _ => raw.Replace('_', ' '),
        };
        var form = Ui.Column(10,
            Note(T(checks.FirstRelease ? "Release_First" : "Release_Update")),
            Note($"{T("Release_DevDatabase")}: {Database(checks.DevDatabase)}"),
            Note($"{T("Release_ProdDatabase")}: {Database(checks.ProdDatabase)}"),
            checks.Mode == "legacy_shared" ? CloudUi.Notice(T("Release_Shared"), InfoBarSeverity.Warning) : null);
        var copy = new CheckBox { Content = T("Release_CopyData"), IsEnabled = draft.CanCopyData };
        copy.Checked += (_, _) => draft.CopyDevelopmentData = true;
        copy.Unchecked += (_, _) => draft.CopyDevelopmentData = false;
        form.Children.Add(copy);
        var reuse = new CheckBox { Content = new TextBlock { Text = T("Release_ConfirmReuse"), TextWrapping = TextWrapping.Wrap } };
        reuse.Checked += (_, _) => draft.ConfirmedReuse = true;
        reuse.Unchecked += (_, _) => draft.ConfirmedReuse = false;
        void UpdateReuse() => reuse.Visibility = draft.RequiresReuseConfirmation ? Visibility.Visible : Visibility.Collapsed;
        foreach (var variable in checks.Variables)
        {
            var choices = draft.Available(variable);
            var picker = new ComboBox { Header = variable.IsPlatformManaged ? $"{variable.Key} ({T("Env_Managed")})" : variable.Key, MinWidth = 300 };
            foreach (var choice in choices) picker.Items.Add(T("Release_Action_" + choice));
            var value = new PasswordBox { PlaceholderText = T("Release_ProductionValue"), PasswordRevealMode = PasswordRevealMode.Peek };
            value.PasswordChanged += (_, _) => draft.Values[variable.Key] = value.Password;
            void Show() => value.Visibility = draft.Actions[variable.Key] == ReleaseEnvAction.SetProd ? Visibility.Visible : Visibility.Collapsed;
            picker.SelectedIndex = Math.Max(0, choices.ToList().IndexOf(draft.Actions[variable.Key]));
            draft.Actions[variable.Key] = choices[picker.SelectedIndex];
            picker.SelectionChanged += (_, _) =>
            {
                draft.Actions[variable.Key] = choices[picker.SelectedIndex];
                Show();
                UpdateReuse();
            };
            Show();
            form.Children.Add(Ui.Column(4, picker, string.IsNullOrEmpty(variable.Summary) ? null : Note(variable.Summary), value));
        }
        UpdateReuse();
        form.Children.Add(reuse);
        return form;
    }

    // MARK: Build log

    private void ShowLog(CloudDeployment deployment)
    {
        _logOf = deployment;
        var log = _log = new Loader<string>(() => Api.BuildLogAsync(deployment.Id));
        log.Changed += () => { if (_log == log) Render(); };
        _follow?.Stop();
        _follow = new DispatcherTimer { Interval = DeployModel.PollInterval * 2 };
        _follow.Tick += (_, _) => AsyncHandler.Run(async () =>
        {
            if (_log != log || log.IsLoading) return;
            await Model.LoadAsync();
            var state = Model.Deployments.FirstOrDefault(d => d.Id == deployment.Id)?.State;
            if (state is not (DeploymentState.Pending or DeploymentState.Building or DeploymentState.Deploying)) _follow?.Stop();
            await log.LoadAsync();
        });
        if (deployment.State is DeploymentState.Pending or DeploymentState.Building or DeploymentState.Deploying) _follow.Start();
        Render();
        AsyncHandler.Run(log.LoadAsync);
    }

    private UIElement LogBody(CloudDeployment deployment)
    {
        var back = Ui.Button(CloudStrings.T("Cloud_Back"), (_, _) =>
        {
            _follow?.Stop();
            _logOf = null;
            _log = null;
            Render();
        });
        var column = Ui.Column(10, Buttons(back, _log!.Value is { Length: > 0 } text ? Ui.Button(T("Deployments_CopyLog"), (_, _) => Ui.CopyText(text), glyph: Glyph.Copy) : null),
            Ui.Text(deployment.CommitTitle ?? deployment.ShortSha ?? deployment.Id, D1VTypography.RowTitle, P.Text, wrap: true));
        if (Waiting(_log) is { } waiting) column.Children.Add(waiting);
        else if (_log.Value is { Length: 0 }) column.Children.Add(Note(T("Deployments_NoLog")));
        else
        {
            // A read-only text box: selectable, and it stays quick with long logs.
            var box = new TextBox
            {
                Text = _log.Value!, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = D1VTypography.Code, FontSize = 12, Height = 420,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, T("Deployments_Log"));
            column.Children.Add(box);
        }
        return column;
    }
}
