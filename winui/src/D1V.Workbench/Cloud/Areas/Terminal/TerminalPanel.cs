using System.ComponentModel;
using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Core.Cloud.Shells;
using D1V.Workbench.Cloud.Areas.Projects;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Terminal;

/// <summary>
/// Cloud shells (TerminalRootView.swift): the open shells as tabs, the shell shown, or where to
/// open one. On a project's tab the project's shells come first.
/// </summary>
public sealed partial class TerminalPanel : UserControl, ICloudPage
{
    private readonly CloudContext _context;
    private readonly string? _projectId;
    private readonly TerminalHub _hub;
    private readonly ContentControl _bar = new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl _overlay = new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Grid _terminals = new();
    private readonly Dictionary<RemoteShell, UIElement> _views = [];
    private RemoteShell? _watched;
    private bool _attached, _picked;
    private string? _overlayKey;

    public TerminalPanel(CloudContext context, string? projectId)
    {
        _context = context;
        _projectId = projectId;
        _hub = TerminalHub.For(context.Account);
        IsTabStop = false;
        var body = new Grid();
        body.Children.Add(_terminals);
        body.Children.Add(_overlay);
        Content = Ui.Rows("Auto,*", _bar, body);
        Loaded += (_, _) =>
        {
            if (_attached) return;
            _attached = true;
            _hub.Store.Changed += Update;
            _hub.Store.Removed += Forget;
            _context.Cloud.Projects.PropertyChanged += OnProjects;
            _hub.Store.Attach();
            _hub.Store.Prefer(_projectId);
            AsyncHandler.Run(() => _context.Cloud.Projects.LoadAsync());
            Update();
        };
        Unloaded += (_, _) =>
        {
            if (!_attached || IsLoaded) return;
            _attached = false;
            _hub.Store.Changed -= Update;
            _hub.Store.Removed -= Forget;
            _context.Cloud.Projects.PropertyChanged -= OnProjects;
            Watch(null);
            foreach (var shell in _views.Keys.ToList()) Forget(shell);
            _hub.Store.Detach();
        };
    }

    private static string T(string key) => CloudStrings.T("Terminal_" + key);
    private static D1VPalette P => Ui.Palette;

    public void Refresh()
    {
        if (Shown is { Phase: ShellPhase.Failed } shell) AsyncHandler.Run(shell.RetryAsync);
    }

    /// <summary>On a project's tab another project's shell shows only once the user picked it.</summary>
    private RemoteShell? Shown => _hub.Store.Selected is { } shell && (_picked || _projectId is null || shell.ProjectId == _projectId) ? shell : null;

    private static string Title(RemoteShell shell) => shell.ProjectId is null ? T("Workspace") : shell.Name;

    private void OnProjects(object? sender, PropertyChangedEventArgs e)
    {
        if (Shown is null) { _overlayKey = null; Update(); }
    }

    private void Open(string? projectId, string name)
    {
        _picked = true;
        _hub.Store.Open(projectId, name);
    }

    private void Forget(RemoteShell shell)
    {
        if (!_views.Remove(shell, out var view)) return;
        _terminals.Children.Remove(view);
        (view as IDisposable)?.Dispose();
    }

    private void Watch(RemoteShell? shell)
    {
        if (_watched == shell) return;
        if (_watched is not null) _watched.Changed -= Update;
        _watched = shell;
        if (shell is not null) shell.Changed += Update;
    }

    private void Update()
    {
        var shell = Shown;
        Watch(shell);
        _bar.Content = Bar(shell);
        if (shell is not null && !_views.ContainsKey(shell) && _context.Shell.CreateTerminal is { } create)
        {
            var view = create(_hub.Screen(shell));
            _views[shell] = view;
            _terminals.Children.Add(view);
        }
        foreach (var (owner, view) in _views) view.Visibility = owner == shell ? Visibility.Visible : Visibility.Collapsed;

        var key = shell is null ? "start" : $"{shell.GetHashCode()}:{shell.Phase}:{shell.Attempt}";
        if (_overlayKey == key) return;
        _overlayKey = key;
        var overlay = shell is null ? Start() : Overlay(shell);
        _overlay.Content = overlay;
        _overlay.Visibility = overlay is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private UIElement Bar(RemoteShell? shell)
    {
        var row = new WrapPanel();
        void Add(FrameworkElement element)
        {
            element.Margin = new Thickness(0, 0, 8, 6);
            row.Children.Add(element);
        }
        foreach (var item in _hub.Store.Shells)
        {
            var tab = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = Title(item), IsChecked = item == shell };
            AutomationProperties.SetName(tab, Title(item));
            tab.Click += (_, _) =>
            {
                _picked = true;
                _hub.Store.Select(item);
                Update();
            };
            Add(tab);
        }
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.MenuItem(T("Workspace"), "\uE753", () => Open(null, "")));
        foreach (var project in _context.Cloud.Projects.Projects.Where(p => p.Status != "archived")
                     .OrderByDescending(p => p.Id == _projectId).Take(30))
            menu.Items.Add(Ui.MenuItem(project.DisplayName, null, () => Open(project.Id, project.DisplayName)));
        var add = Ui.Button(T("New"), glyph: "\uE710");
        add.Flyout = menu;
        Add(add);

        var column = Ui.Column(0, row);
        if (shell is not null)
        {
            var interrupt = Ui.Button(T("Interrupt"), (_, _) => shell.Interrupt());
            interrupt.IsEnabled = shell.AcceptsInput;
            var end = Ui.Button(T("End"), (_, _) => AsyncHandler.Run(() => EndAsync(shell)));
            var status = CloudUi.StatusChip((T("Phase_" + shell.Phase), shell.Phase switch
            {
                ShellPhase.Ready => ProjectStatusTone.Success,
                ShellPhase.Failed or ShellPhase.QuotaExhausted => ProjectStatusTone.Danger,
                ShellPhase.Exited or ShellPhase.Ended or ShellPhase.Detached => ProjectStatusTone.Neutral,
                _ => ProjectStatusTone.Warning,
            }), P);
            column.Children.Add(Ui.Columns("Auto,*,Auto,Auto", 8, status,
                Ui.Text(shell.Cwd, 12, P.SecondaryText, mono: true, maxLines: 1, selectable: true), interrupt, end));
        }
        column.Padding = new Thickness(16, 8, 16, 8);
        return column;
    }

    private async Task EndAsync(RemoteShell shell)
    {
        if (shell.IsLive && !await Dialogs.ConfirmAsync(this, T("EndConfirm"), T("EndDetail"), T("End"))) return;
        await _hub.Store.CloseAsync(shell);
    }

    private UIElement Start()
    {
        var column = Ui.Column(12,
            Ui.Text(T("StartDetail"), 13, P.SecondaryText, wrap: true));
        if (_projectId is not null && (_context.Project?.Project ?? _context.Cloud.Projects.Find(_projectId)) is { } project)
            column.Children.Add(Wrapped(Ui.Button(CloudStrings.TF("Terminal_OpenIn", project.DisplayName), (_, _) => Open(project.Id, project.DisplayName), accent: true)));
        column.Children.Add(Ui.Button(T("OpenWorkspace"), (_, _) => Open(null, ""), accent: _projectId is null));
        if (_projectId is null)
            foreach (var item in _context.Cloud.Projects.Projects.Where(p => p.Status != "archived").Take(30))
                column.Children.Add(Wrapped(Ui.Button(CloudStrings.TF("Terminal_OpenIn", item.DisplayName), (_, _) => Open(item.Id, item.DisplayName))));
        column.MaxWidth = CloudUi.ContentWidth;
        column.Margin = new Thickness(24);
        return Ui.PageScroller(column);
    }

    /// <summary>A project name can be longer than the page is wide: the label wraps instead of being cut.</summary>
    private static Button Wrapped(Button button)
    {
        button.Content = new TextBlock { Text = (string)button.Content, TextWrapping = TextWrapping.Wrap };
        return button;
    }

    /// <summary>What covers the terminal while it cannot be used; null when it can.</summary>
    private UIElement? Overlay(RemoteShell shell)
    {
        Button New() => Ui.Button(T("New"), (_, _) =>
        {
            AsyncHandler.Run(() => _hub.Store.CloseAsync(shell));
            Open(shell.ProjectId, shell.Name);
        }, accent: true);
        Button Close() => Ui.Button(T("Close"), (_, _) => AsyncHandler.Run(() => _hub.Store.CloseAsync(shell)));

        // A banner at the bottom: the output stays readable above it.
        FrameworkElement Banner(string text, bool busy, params UIElement[] actions)
        {
            var row = Ui.Row(10, busy ? new ProgressRing { IsActive = true, Width = 18, Height = 18 } : null,
                Ui.Text(text, 13, P.Text, wrap: true));
            var card = Ui.Card(Ui.Column(8, row, actions.Length > 0 ? Ui.Row(8, actions) : null), P);
            card.VerticalAlignment = VerticalAlignment.Bottom;
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.Margin = new Thickness(16);
            card.MaxWidth = 520;
            var holder = new Grid();
            holder.Children.Add(card);
            return holder;
        }

        return shell.Phase switch
        {
            ShellPhase.Starting => Banner(T("Starting"), true),
            ShellPhase.Connecting => Banner(T("Connecting"), true),
            ShellPhase.Reconnecting => Banner(CloudStrings.TF("Terminal_Reconnecting", shell.Attempt), true),
            ShellPhase.Detached => Banner(T("Detached"), false, Ui.Button(T("Reconnect"), (_, _) => AsyncHandler.Run(shell.RetryAsync), accent: true), Close()),
            ShellPhase.Exited => Banner(!string.IsNullOrEmpty(shell.ExitSignal) ? CloudStrings.TF("Terminal_StoppedBy", shell.ExitSignal)
                : shell.ExitCode is { } code ? CloudStrings.TF("Terminal_ExitCode", code) : T("Exited"), false, New(), Close()),
            ShellPhase.Failed => Banner(FailureText(shell), false,
                Ui.Button(T("Reconnect"), (_, _) => AsyncHandler.Run(shell.RetryAsync), accent: true), Close()),
            ShellPhase.QuotaExhausted => Ui.Column(8,
                Ui.EmptyState("\uE823", T("QuotaTitle"), T("QuotaDetail"), P, CloudStrings.T("Projects_ViewPlans"), (_, _) => Dialogs.ShowPlans(_context)),
                Close()),
            _ => null,
        };
    }

    private static string FailureText(RemoteShell shell) => shell.Failure switch
    {
        ShellFailure.ConnectionLost => T("Error_Lost"),
        ShellFailure.Unresponsive => T("Error_Unresponsive"),
        ShellFailure.Insecure => T("Error_Insecure"),
        ShellFailure.Request when !string.IsNullOrEmpty(shell.FailureDetail) => shell.FailureDetail,
        ShellFailure.Request => T("Error_Request"),
        _ => CloudStrings.TF("Terminal_Error_Unexpected", shell.FailureDetail ?? ""),
    };
}
