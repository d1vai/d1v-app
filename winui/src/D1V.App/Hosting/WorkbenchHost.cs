using D1V.Core.Localization;
using D1V.App.Terminal;
using D1V.Platform.Terminal;
using D1V.Platform.Settings;
using D1V.Core.Agents;
using D1V.App.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using D1V.Core.Client;
using D1V.Core.Protocol;
using D1V.Core.Store;
using D1V.Core.Workbench;
using D1V.Platform.Security;
using D1V.Workbench.Common;
using D1V.Workbench.Composer;
using D1V.Workbench.Conversation;
using D1V.Workbench.Inspector;
using D1V.Workbench.NewSession;
using D1V.Workbench.Onboarding;
using D1V.Workbench.Settings;
using D1V.Workbench.Sidebar;
using D1V.Workbench.Tasks;
using Microsoft.UI.Xaml;

namespace D1V.App.Hosting;

/// <summary>The shell's <see cref="IWorkbenchHost"/>: the workbench views over Core's store (real daemon or demo daemon).</summary>
public sealed class WorkbenchHost : IWorkbenchHost
{
    private readonly WorkbenchServices _services;
    private readonly StoreSessionCatalog _catalog;
    private readonly IUserConsentService? _consent;

    public WorkbenchHost(WorkbenchServices services, IUserConsentService? consent = null, IAppSettingsStore? settings = null)
    {
        _services = services;
        _consent = consent;
        // Every "allow" goes through the store, so this covers the card, its Enter key, side chats and toasts.
        services.Store.ApprovalGate = new ApprovalVerification(() => settings?.Current.RequireHelloForRiskyApprovals == true,
            VerifyApprovalAsync, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).AllowsAsync;
        _catalog = new StoreSessionCatalog(services.Store);
        // A first message that could not be sent waits for the session's composer.
        services.Store.DraftReturned += NewSessionDrafts.Put;
        // The composers' /copy, /export and /new reach the platform through the app's shared center.
        ComposerCommandWiring.Attach(D1V.Core.Composer.ComposerCenter.Shared);
        // Each handler is attached once: the entry phase decides which screen shows; any entry
        // change may change the account; the store's selection follows the sidebar.
        _entry = EntryShown();
        services.Entry.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(EntryModel.Phase) or null && EntryShown() != _entry)
            {
                _entry = EntryShown();
                EntryChanged?.Invoke();
            }
        };
        if (services.Account is { } accounts) accounts.SessionEnded += _ => AccountLeft?.Invoke();
        services.Entry.PropertyChanged += (_, _) => AccountChanged?.Invoke();
        services.Store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LocalAgentStore.SelectedSessionId) && !_selecting && services.Store.SelectedSessionId is { } id) SessionSelected?.Invoke(id);
        };
        ConversationViews.Initialize();
        AppServices.StartComputerUse(services);
    }

    private (EntryPhase Phase, bool Switching) _entry;

    private (EntryPhase, bool) EntryShown() => (_services.Entry.Phase, _services.Entry.State.IsSwitching);

    /// <summary>
    /// Windows Hello over the window in front (opening one for a toast's button). Anything but
    /// "verified" refuses; when Hello itself could not ask, a dialog says why nothing happened.
    /// </summary>
    private async Task<bool> VerifyApprovalAsync()
    {
        if (App.Current is not { } app || _consent is null) return false;
        var window = app.Windows.FirstOrDefault(w => w.IsForeground) ?? app.OpenMainWindow();
        var result = await _consent.RequestAsync(window.WindowHandle, Loc.Get("Approval_Consent"));
        if (result == ConsentResult.Verified) return true;
        D1V.App.Diagnostics.Log($"approval not sent: verification {result}");
        if (result != ConsentResult.Canceled && window.Content?.XamlRoot is { } root)
            await D1V.Controls.UI.ShowDialogAsync(new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                XamlRoot = root, RequestedTheme = (window.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default,
                Title = Loc.Get("Approval_NotVerified"), Content = Loc.Get("Approval_NotVerifiedDetail"), CloseButtonText = Loc.Get("Common_OK"),
            });
        return false;
    }

    public ISessionCatalog Catalog => _catalog;
    public WorkbenchServices Services => _services;
    public bool IsDemo => _services.IsDemo;

    public event Action? EntryChanged;
    public event Action<string>? SessionSelected;
    private bool _selecting;

    public ConversationParts CreateConversation(ShellSession session, IShellContext context)
    {
        var navigator = new Navigator(context, _services);
        ComposerCommandWiring.NoteOwner(session.Id, context);
        var transcript = ConversationViews.CreateTranscript(_services.Store, session.Id, new ConversationHost
        {
            WindowHandle = () => context.WindowHandle,
            ShowSession = context.ShowSession,
            ShowTask = navigator.ShowTask,
            OpenSideChat = () => context.OpenSidePane(InspectorPane.SideChat),
        });
        var composer = ConversationViews.CreateComposer(_services.Store, session.Id, new ComposerServices
        {
            FilePicker = _services.Picker,
            Drop = _services.Drops,
            Consent = _consent,
            WindowHandle = () => context.WindowHandle,
        });
        transcript.ComposerFocusRequested += composer.FocusField;
        return new ConversationParts(transcript, composer);
    }

    public InspectorView CreateSidePanel(IShellContext context, Func<string, FrameworkElement?> terminalFactory) =>
        new(_services, new Navigator(context, _services)) { TerminalFactory = terminalFactory };

    // MARK: - Where a New Session request came from

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NewSessionRequest, object> External = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NewSessionRequest, object> Internal = new();

    /// <summary>
    /// Marks a request that came from outside the app's own UI (a d1v:// link, the Explorer verb, a
    /// share, the jump list or tray). Returns the same instance; ShellWindow hands it to
    /// <see cref="CreateNewSessionPage"/> unchanged.
    /// </summary>
    public static NewSessionRequest MarkExternal(NewSessionRequest request)
    {
        External.AddOrUpdate(request, true);
        return request;
    }

    internal static NewSessionRequest MarkInternal(NewSessionRequest request)
    {
        Internal.AddOrUpdate(request, true);
        return request;
    }

    /// <summary>
    /// From outside: marked so, or, failing safe, any request with a folder, text or files that the
    /// workbench's own navigation did not make (a plain "New Session" from the window has none).
    /// </summary>
    public static bool IsExternal(NewSessionRequest request) =>
        External.TryGetValue(request, out _)
        || (!Internal.TryGetValue(request, out _) && (request.Folder is not null || !string.IsNullOrEmpty(request.Prompt) || request.Attachments is { Count: > 0 }));

    public UIElement CreateNewSessionPage(NewSessionRequest request, IShellContext context)
    {
        // From outside, the page starts in Ask whatever the saved default, shows the folder in full
        // and reads nothing about it (no .env check, no daemon call) until the user confirms it.
        var page = new NewSessionPage(_services, new Navigator(context, _services), request.Folder, fromOutside: IsExternal(request), consent: _consent);
        var prompt = request.Prompt ?? "";
        // Shared files arrive as paths; they go into the first message as text the agent can open.
        if (request.Attachments is { Count: > 0 } files) prompt = string.Join("\n", new[] { prompt }.Concat(files).Where(s => s.Length > 0));
        if (prompt.Length > 0) page.Model.Text = prompt;
        return page;
    }

    public UIElement CreateBackgroundTasksPage(IShellContext context) => new BackgroundTasksPage(_services, new Navigator(context, _services));

    public Task ShowSessionImportAsync(IShellContext context) => SessionImportDialog.ShowAsync(_services, context.ShowSession,
        context.XamlRoot, (context.XamlRoot?.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default);

    public UIElement CreateCloudPage(CloudPage page) => D1V.Workbench.Cloud.CloudAreas.NativeRoute(page) is { } route
        ? new D1V.Workbench.Cloud.CloudHostView(_services, route,
            new D1V.Workbench.Cloud.CloudShell(OpenOnWeb, ShowEntry, key => App.Current?.ShowSettings(key)) { CreateTerminal = CreateCloudTerminalView })
        : new CloudPlaceholderPage(page, _services.Entry, OpenOnWeb);

    /// <summary>A cloud page the sidebar has no row for (plan, account).</summary>
    public UIElement CreateCloudRoute(D1V.Workbench.Cloud.CloudRoute route) => new D1V.Workbench.Cloud.CloudHostView(_services, route,
        new D1V.Workbench.Cloud.CloudShell(OpenOnWeb, ShowEntry, key => App.Current?.ShowSettings(key)) { CreateTerminal = CreateCloudTerminalView });

    private static UIElement CreateCloudTerminalView(TerminalSession screen)
    {
        var view = new TerminalView(AppServices.Get<IAppSettingsStore>());
        view.Attach(screen);
        view.Loaded += (_, _) => view.FocusTerminal();
        return view;
    }

    private void OpenOnWeb(Uri url)
    {
        try { _services.Launcher.Open(url.AbsoluteUri); } catch (Exception) { }
    }

    public SessionListView CreateSessionList(IShellContext context) => new(_services, new Navigator(context, _services));

    /// <summary>The usage and sign-ins of the local agents, with the app's terminal and settings window.</summary>
    private AgentUsageCenter Agents()
    {
        var agents = AgentUsageCenter.For(_services.Store);
        agents.StartTerminal ??= script =>
        {
            var terminal = new AgentLoginTerminal(script, AppServices.Get<IPtyFactory>());
            terminal.Session.Start();
            return terminal;
        };
        agents.ShowSettings ??= () => App.Current?.ShowSettings("providers");
        return agents;
    }

    public UIElement CreateUsageFooter()
    {
        Agents();
        return new UsageFooter(_services.Store, () => App.Current?.ShowSettings("providers"));
    }

    private static FrameworkElement CreateLoginTerminalView(IAgentTerminal terminal)
    {
        var view = new TerminalView(AppServices.Get<IAppSettingsStore>());
        view.Attach(((AgentLoginTerminal)terminal).Session);
        view.Loaded += (_, _) => view.FocusTerminal();
        return view;
    }

    public UIElement? CreateSettingsPage(string pageKey) => pageKey switch
    {
        "providers" or "modelProviders" => new WorkbenchSettingsPage(_services)
        {
            CreateTerminalView = Agents().StartTerminal is null ? null : CreateLoginTerminalView,
            OpenUsageTerminal = ProviderUsageTerminal.ShowAsync,
            // The default preset's Bypass asks Windows Hello (or the dialog) as the composer does.
            BypassServices = new ComposerServices { Consent = _consent, WindowHandle = () => App.Current?.SettingsWindowHandle ?? IntPtr.Zero },
        },
        "account" => new AccountSettingsPage(_services),
        "cloud" => new CloudComputerPage(_services),
        _ => null,
    };

    public UIElement? CreateEntryView() => _services.Entry.State switch
    {
        { IsSwitching: true } => D1V.Workbench.Common.Ui.EmptyState("", D1V.Workbench.Onboarding.AccountStrings.T("Acct_Switching"), null, D1V.Workbench.Common.Ui.Palette, spinner: true),
        { Phase: EntryPhase.SignIn } => new EntryView(_services.Entry),
        _ => null,
    };

    public void ShowEntry() => _services.Entry.LeaveLocalOnly();

    public AccountSummary Account => _services.Entry.Summary;

    public event Action? AccountChanged;

    public void SignOut() => _services.Entry.SignOut();

    public IReadOnlyList<D1V.Core.Account.SavedAccount> OtherAccounts => _services.Entry.OtherAccounts;

    public bool IsSwitchingAccount => _services.Account?.IsSwitching == true;

    public void AddAccount() => _services.Entry.AddAccount();

    public void SwitchAccount(long id) => _ = _services.Entry.SwitchAccountAsync(id);

    public void RemoveAccount(long id) => _ = _services.Entry.RemoveAccountAsync(id);

    public event Action? AccountLeft;

    public (string Title, string Message)? TakeAccountNotice()
    {
        // While switching, or behind the entry screen, there is nothing to say here.
        if (_services.Account is not { IsSwitching: false } account || _services.Entry.Phase != EntryPhase.Workbench) return null;
        // Signed out, an expired session is the entry screen's and the model picker's to say.
        if (account is { IsSignedIn: true, SessionExpired: true })
        {
            account.SessionExpired = false;
            return (Loc.Get("Account_SwitchFailed"), D1V.Workbench.Onboarding.AccountStrings.T("Acct_Expired"));
        }
        if (account.SwitchError is not { } error) return null;
        account.SwitchError = null;
        return (Loc.Get("Account_SwitchFailed"), D1V.Workbench.Onboarding.AccountStrings.Message(error));
    }

    public D1V.Core.Store.LocalRemoteControl Remote => _services.Store.Remote;

    public async Task HandleSignInCallbackAsync(Uri url)
    {
        if (!await _services.Entry.HandleSignInCallbackAsync(url)) D1V.App.Diagnostics.Log("account: sign-in callback not used");
    }

    public void SelectSession(string? sessionId)
    {
        if (_services.Store.SelectedSessionId == sessionId) return;
        _selecting = true;
        try { _services.Store.SelectedSessionId = sessionId; }
        finally { _selecting = false; }
    }

    /// <summary>The workbench views' navigation, through the window's context.</summary>
    private sealed class Navigator(IShellContext context, WorkbenchServices services) : IWorkbenchNavigator
    {
        public IntPtr WindowHandle => context.WindowHandle;
        public void ShowSession(string sessionId) => context.ShowSession(sessionId);
        public void ShowNewSession(string? folder) => context.ShowNewSession(MarkInternal(new NewSessionRequest(folder)));
        public void ShowBackgroundTasks() => context.ShowBackgroundTasks();
        public void ShowBackgroundTask(string taskId)
        {
            services.Store.SelectedTaskId = taskId;
            context.ShowBackgroundTasks();
        }
        public void OpenPane(InspectorPane pane) => context.OpenSidePane(pane);
        public void OpenSessionInNewWindow(string sessionId) => context.OpenSessionInNewWindow(sessionId);
        public void ShowCloudPage(CloudPage page) => context.ShowCloudPage(page);
        public void ShowSettings() => context.ShowSettings("providers");

        /// <summary>A task note's "Show Task": the Background Tasks page with that task selected.</summary>
        public void ShowTask(string taskId)
        {
            services.Store.SelectedTaskId = taskId;
            context.ShowBackgroundTasks();
        }
    }
}

/// <summary>The shell's session list over Core's store: one ShellSession per local session, kept in step on the UI thread.</summary>
public sealed class StoreSessionCatalog : ISessionCatalog
{
    private readonly LocalAgentStore _store;
    private readonly Dictionary<string, LocalSessionState> _states = new(StringComparer.Ordinal);
    private ConnectionStatus _connection = ConnectionStatus.Connecting;

    public StoreSessionCatalog(LocalAgentStore store)
    {
        _store = store;
        store.PropertyChanged += OnStoreChanged;
        store.Schedules.Finished += OnScheduleFinished;
        Sync();
    }

    public ObservableCollection<ShellSession> Sessions { get; } = [];

    /// <summary>A scheduled run announces itself, with what its permissions refused.</summary>
    private void OnScheduleFinished(LocalScheduleOutcome outcome)
    {
        if (outcome.Run.SessionId is not { } sessionId) return;
        var failed = outcome.Run.Status != LocalScheduleRunStatus.Succeeded;
        var summary = outcome.Name + ": " + (failed ? L.T("Scheduled task failed") : L.T("Scheduled task finished"));
        if (outcome.Run.Denied > 0) summary += ". " + L.T("{0} operations were refused by its permissions.", outcome.Run.Denied);
        SessionEvent?.Invoke(new SessionEvent(failed ? SessionEventKind.Failed : SessionEventKind.TurnFinished, sessionId, summary));
    }
    public ConnectionStatus Connection => _connection;
    public event Action<ConnectionStatus>? ConnectionChanged;
    public event Action<SessionEvent>? SessionEvent;

    public ShellSession? Find(string id) => Sessions.FirstOrDefault(s => s.Id == id);

    public Task RenameAsync(string sessionId, string title) { _store.Rename(sessionId, title); return Task.CompletedTask; }

    public Task SetEmojiAsync(string sessionId, string? emoji)
    {
        if (emoji is { Length: > 0 }) _store.SetEmoji(sessionId, emoji);
        return Task.CompletedTask;
    }

    public Task InterruptAsync(string sessionId) { _store.Interrupt(sessionId); return Task.CompletedTask; }

    public Task StopBackgroundTasksAsync(string sessionId) { _store.StopAllTasks(sessionId); return Task.CompletedTask; }

    /// <summary>Local sessions are archived, not deleted.</summary>
    public Task DeleteAsync(string sessionId) { _store.Archive(sessionId); return Task.CompletedTask; }

    /// <summary>
    /// Answers a pending request by id, for callers that showed the user the request itself. Toast
    /// buttons go through <see cref="RespondFromToast"/>, which checks what the toast showed.
    /// </summary>
    public Task RespondToApprovalAsync(string sessionId, string requestId, bool approve)
    {
        var entry = _store.TranscriptState(sessionId).PendingApprovals.FirstOrDefault(a => a.Approval.Id == requestId);
        if (entry is not null) _store.Respond(entry.Approval, sessionId, approve ? LocalDecision.AllowOnce : LocalDecision.Reject);
        return Task.CompletedTask;
    }

    /// <summary>The pending request <paramref name="requestId"/> of a session and the folder the session works in; null once it is no longer pending.</summary>
    public (LocalApproval Approval, string? Folder)? PendingApproval(string sessionId, string? requestId)
    {
        var pending = _store.TranscriptStates.GetValueOrDefault(sessionId)?.PendingApprovals;
        var entry = requestId is null ? pending?.FirstOrDefault() : pending?.FirstOrDefault(a => a.Approval.Id == requestId);
        if (entry is null) return null;
        return (entry.Approval, _store.Session(sessionId)?.Cwd ?? Find(sessionId)?.Folder);
    }

    /// <summary>
    /// A toast's Approve, Reject or Reject with Note. Answers only when the toast's ticket matches
    /// the request still pending (same session, request id and content, made by this run), and
    /// approves only a low-risk request. False when nothing was answered: the caller shows the
    /// session instead. <paramref name="note"/> goes with a rejection only.
    /// </summary>
    public async Task<bool> RespondFromToastAsync(string sessionId, string ticket, bool approve, string? note = null)
    {
        var (requestId, _) = D1V.Platform.Notifications.ApprovalToastPolicy.ReadTicket(ticket);
        if (PendingApproval(sessionId, requestId) is not { } pending) return false;
        if (!D1V.Platform.Notifications.ApprovalToastPolicy.Matches(ticket, sessionId, pending.Approval)) return false;
        if (approve && !D1V.Platform.Notifications.ApprovalToastPolicy.IsLowRisk(pending.Approval, pending.Folder)) return false;
        return await _store.RespondAsync(pending.Approval, sessionId, approve ? LocalDecision.AllowOnce : LocalDecision.Reject, approve ? null : note);
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (!_store.Connection.IsConnected) _store.Connect(launchDaemon: true);
        return Task.CompletedTask;
    }

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LocalAgentStore.Sessions) or nameof(LocalAgentStore.ActiveTaskCountBySession) or null:
                Sync();
                break;
            case nameof(LocalAgentStore.Tasks):
                AnnounceTasks();
                break;
            case nameof(LocalAgentStore.Connection) or nameof(LocalAgentStore.LaunchProblem):
                AnnounceTasks();
                var status = _store.Connection.Kind switch
                {
                    LocalConnectionKind.Connected => ConnectionStatus.Connected,
                    _ when _store.LaunchProblem is not null => ConnectionStatus.NotInstalled,
                    LocalConnectionKind.Incompatible or LocalConnectionKind.Stopped => ConnectionStatus.Disconnected,
                    _ => ConnectionStatus.Connecting,
                };
                if (status != _connection)
                {
                    _connection = status;
                    ConnectionChanged?.Invoke(status);
                }
                break;
        }
    }

    private readonly TaskNotificationPolicy _tasks = new();

    /// <summary>Background tasks that just finished or failed; a side chat's are its parent session's.</summary>
    private void AnnounceTasks()
    {
        foreach (var (task, failed) in _tasks.Update(_store.Connection.IsConnected, _store.Tasks))
        {
            var origin = _store.Session(task.Origin.SessionId);
            var text = task.ExitCode is { } code ? L.T("{0} (exit {1})", task.Title, code) : task.Title;
            SessionEvent?.Invoke(new SessionEvent(failed ? SessionEventKind.TaskFailed : SessionEventKind.TaskFinished,
                origin?.SideOf ?? task.Origin.SessionId, text, task.Id));
        }
    }

    /// <summary>The finished turn's recap; null without one (the toast then says the agent is waiting).</summary>
    private string? Recap(string sessionId) =>
        _store.TranscriptStates.GetValueOrDefault(sessionId)?.Transcript.LatestWrapUp?.Recap.Trim() is { Length: > 0 } recap ? recap : null;

    private void Sync()
    {
        var live = _store.Sessions.Where(s => !s.IsSide && s.State != LocalSessionState.Archived).ToList();
        var ids = live.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = Sessions.Count - 1; i >= 0; i--)
            if (!ids.Contains(Sessions[i].Id)) Sessions.RemoveAt(i);
        foreach (var info in live)
        {
            var shell = Find(info.Id);
            if (shell is null)
            {
                shell = new ShellSession(info.Id);
                Sessions.Add(shell);
            }
            shell.Title = info.Title;
            shell.Emoji = info.Emoji;
            shell.Folder = info.Folder;
            shell.Branch = info.Branch;
            shell.IsWorktree = info.Worktree;
            shell.ColorIndex = info.Color;
            shell.UpdatedAt = info.UpdatedAt > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(info.UpdatedAt) : shell.UpdatedAt;
            shell.State = info.State switch
            {
                LocalSessionState.Running => ShellSessionState.Running,
                LocalSessionState.Waiting => ShellSessionState.Waiting,
                LocalSessionState.Interrupted => ShellSessionState.Interrupted,
                _ => ShellSessionState.Idle,
            };
            shell.BackgroundTasks = _store.ActiveTaskCountBySession.GetValueOrDefault(info.Id);
            var pending = _store.TranscriptStates.GetValueOrDefault(info.Id)?.PendingApprovals.FirstOrDefault();
            shell.PendingApprovalId = info.State == LocalSessionState.Waiting ? pending?.Approval.Id : null;

            var previous = _states.GetValueOrDefault(info.Id, info.State);
            _states[info.Id] = info.State;
            if (previous == info.State) continue;
            if (info.State == LocalSessionState.Running && previous != LocalSessionState.Waiting)
                SessionEvent?.Invoke(new SessionEvent(SessionEventKind.TurnStarted, info.Id));
            else if (info.State == LocalSessionState.Waiting)
                SessionEvent?.Invoke(new SessionEvent(SessionEventKind.ApprovalRequested, info.Id, info.Title, pending?.Approval.Id));
            else if (previous == LocalSessionState.Waiting && info.State == LocalSessionState.Running)
                SessionEvent?.Invoke(new SessionEvent(SessionEventKind.ApprovalResolved, info.Id));
            else if (previous == LocalSessionState.Running && info.State == LocalSessionState.Idle && !_store.Schedules.IsScheduledSession(info.Id))
                // The body says what was done (the turn's recap, as on macOS); the title already names the session.
                SessionEvent?.Invoke(new SessionEvent(SessionEventKind.TurnFinished, info.Id, Recap(info.Id)));
            else if (info.State == LocalSessionState.Interrupted)
                SessionEvent?.Invoke(new SessionEvent(SessionEventKind.Failed, info.Id));
        }
    }
}
