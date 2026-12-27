using System.ComponentModel;
using D1V.Controls.Theme;
using D1V.Core.Account;
using D1V.Core.Cloud.Chat;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>The chat tab (ProjectChatView.swift): status strip, transcript, composer.</summary>
public sealed partial class ChatPage : UserControl, ICloudPage
{
    private readonly CloudContext _context;
    private readonly ChatSessionModel _model;
    private readonly ContentControl _status = Stretch();
    private readonly InfoBar _notice;
    private readonly Grid _body = new();
    private readonly ChatTranscriptPanel _transcript;
    private readonly ContentControl _state = Stretch();
    private readonly ChatComposer _composer;
    private string? _stateShown;
    private string? _statusShown;
    private bool _scheduled;
    private bool _attached;

    public ChatPage(CloudContext context, ChatSessionModel model)
    {
        _context = context;
        _model = model;
        IsTabStop = false;
        var p = Ui.Palette;
        _transcript = new ChatTranscriptPanel(model, OpenPreview);
        _composer = new ChatComposer(context, model, ViewPlans);
        _notice = CloudUi.Notice("", InfoBarSeverity.Error);
        _notice.IsOpen = false;
        _notice.IsClosable = true;
        _notice.Closed += (_, _) => _model.DismissNotice();
        _body.Children.Add(_transcript);
        _body.Children.Add(_state);
        Content = Ui.Rows("Auto,Auto,Auto,*,Auto", _status, Ui.Divider(p), _notice, _body, _composer);

        Loaded += (_, _) =>
        {
            Unsubscribe();
            _model.Changed += Schedule;
            _context.Account.PropertyChanged += OnAccount;
            _attached = true;
            _model.Attach();
            Update();
        };
        Unloaded += (_, _) =>
        {
            _attached = false;
            Unsubscribe();
            _model.Detach();
        };
    }

    public void Refresh()
    {
        if (_attached) _model.Refresh();
    }

    private static ContentControl Stretch() => new()
    {
        IsTabStop = false,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
    };

    private void Unsubscribe()
    {
        _model.Changed -= Schedule;
        _context.Account.PropertyChanged -= OnAccount;
    }

    private void OnAccount(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountStore.Membership)) _model.EntitlementChanged();
    }

    /// <summary>Many changes in one dispatcher turn are drawn once.</summary>
    private void Schedule()
    {
        if (_scheduled) return;
        _scheduled = DispatcherQueue.TryEnqueue(() =>
        {
            _scheduled = false;
            if (_attached) Update();
        });
    }

    private void Update()
    {
        var status = $"{_model.WorkspacePhase}|{_model.IsWorkspaceStarting}|{_model.WorkspaceFailure}|{_model.Connection}|{_model.IsStopping}|{_model.IsRunning}";
        if (status != _statusShown)
        {
            // Rebuilt only on change: a button must not be replaced under the pointer while a reply streams.
            _statusShown = status;
            _status.Content = StatusBar();
        }
        if (_model.Notice is { } notice)
        {
            _notice.Message = notice;
            _notice.IsOpen = true;
        }
        else _notice.IsOpen = false;

        var state = _model.HistoryPhase switch
        {
            ChatHistoryPhase.Loading => "loading",
            ChatHistoryPhase.Failed => "failed:" + _model.HistoryError,
            _ => _model.Messages.Count == 0 ? "empty:" + _model.CanCompose : null,
        };
        _transcript.Visibility = state is null ? Visibility.Visible : Visibility.Collapsed;
        _state.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        if (state is null) _transcript.Update();
        else if (state != _stateShown)
        {
            var p = Ui.Palette;
            _state.Content = _model.HistoryPhase switch
            {
                ChatHistoryPhase.Loading => Ui.EmptyState("", CloudStrings.T("Chat_Loading"), null, p, spinner: true),
                ChatHistoryPhase.Failed => Ui.EmptyState("\uE783", CloudStrings.T("Chat_History_Failed"), _model.HistoryError, p,
                    CloudStrings.T("Cloud_TryAgain"), (_, _) => D1V.Controls.AsyncHandler.Run(_model.LoadHistoryAsync)),
                _ => Suggestions(),
            };
        }
        _stateShown = state;
        _composer.Update();
    }

    private UIElement StatusBar()
    {
        var p = Ui.Palette;
        var (label, brush) = _model.WorkspacePhase switch
        {
            WorkspacePhase.Ready => ("Chat_Ready", p.Success),
            WorkspacePhase.HoursExhausted => ("Chat_Paused", p.Waiting),
            WorkspacePhase.Error => ("Chat_Offline", p.Failure),
            WorkspacePhase.Standby or WorkspacePhase.Archived when !_model.IsWorkspaceStarting => ("Chat_Sleeping", p.Idle),
            _ => ("Chat_Starting", p.Waiting),
        };
        var left = Ui.Row(6, Ui.Dot(brush), Ui.Text(CloudStrings.T("Chat_Workspace"), 12, p.SecondaryText),
            Ui.Text(CloudStrings.T(label), 12, p.Text));
        if (_model.WorkspacePhase == WorkspacePhase.Error)
        {
            var retry = Ui.Button(CloudStrings.T("Cloud_TryAgain"), (_, _) => _model.RetryWorkspace());
            if (_model.WorkspaceFailure is { } why) ToolTipService.SetToolTip(retry, why);
            left.Children.Add(retry);
        }
        FrameworkElement? right = _model.Connection switch
        {
            ChatConnection.Lost => Ui.Button(CloudStrings.T("Chat_Lost"), (_, _) => _model.Reconnect(), glyph: Glyph.Refresh),
            ChatConnection.Reconnecting => Ui.Text(CloudStrings.T("Chat_Reconnecting"), 12, p.SecondaryText),
            _ when _model.IsStopping => Ui.Text(CloudStrings.T("Chat_Stopping"), 12, p.SecondaryText),
            _ when _model.IsRunning => Ui.Text(CloudStrings.T("Chat_Working"), 12, p.SecondaryText),
            _ => null,
        };
        var bar = Ui.Columns("*,Auto", 8, left, right ?? new Grid());
        bar.Padding = new Thickness(24, 6, 24, 6);
        bar.MinHeight = 36;
        AutomationProperties.SetLiveSetting(bar, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        return bar;
    }

    private UIElement Suggestions()
    {
        var p = Ui.Palette;
        var name = _context.Project?.Project?.DisplayName ?? _model.ProjectId;
        var title = CloudUi.Heading(CloudStrings.T("Chat_EmptyTitle"), p, D1VTypography.PageTitle);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var column = Ui.Column(12, title, Ui.Text(CloudStrings.TF("Chat_EmptyDetail", name), 13, p.SecondaryText, wrap: true));
        foreach (var key in new[] { "Restyle", "SignIn", "Fix", "Explain" })
        {
            var prompt = CloudStrings.T($"Chat_Suggest{key}Prompt");
            var button = new Button
            {
                Content = Ui.Column(2, Ui.Text(CloudStrings.T("Chat_Suggest" + key), 14, p.Text), Ui.Text(prompt, 12, p.SecondaryText, wrap: true)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                IsEnabled = _model.CanCompose,
            };
            AutomationProperties.SetName(button, CloudStrings.T("Chat_Suggest" + key));
            button.Click += (_, _) => { _model.Draft = prompt; _composer.FocusField(); };
            column.Children.Add(button);
        }
        column.MaxWidth = 560;
        column.Padding = new Thickness(24);
        column.VerticalAlignment = VerticalAlignment.Center;
        return Ui.PageScroller(column);
    }

    private void OpenPreview(string? url)
    {
        if ((D1V.Core.Cloud.CloudLinks.Web(url) ?? _model.PreviewUrl ?? _context.Project?.Project?.PreviewUrl) is { } target)
            _context.Shell.OpenWeb(target);
    }

    private void ViewPlans()
    {
        if (CloudAreas.Find(new PlanRoute()) is not null) _context.Navigator.Push(new PlanRoute());
        else _context.Shell.ShowSettings("account");
    }
}
