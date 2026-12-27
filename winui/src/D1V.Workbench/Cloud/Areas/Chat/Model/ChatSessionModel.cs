using D1V.Core.Account;
using D1V.Core.Cloud.Chat;
using D1V.Core.Workbench;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>An image picked for the next prompt. Uploaded when the prompt is dispatched.</summary>
public sealed record ChatAttachment(Guid Id, byte[] Data, string Filename, string ContentType);

/// <summary>A prompt waiting for the workspace or for the current run to finish.</summary>
public sealed record OutboxItem(Guid Id, string Text, IReadOnlyList<ChatAttachment> Attachments);

public enum ChatHistoryPhase { Loading, Loaded, Failed }

/// <summary>Lost: the stream could not be restored; the user can retry.</summary>
public enum ChatConnection { Idle, Connecting, Connected, Reconnecting, Lost }

/// <summary>What the chat needs from the app around it.</summary>
public sealed record ChatHost
{
    public Func<bool> CanUseWorkspace { get; init; } = () => true;
    /// <summary>False once the account that opened the chat signed out: nothing more is sent for it.</summary>
    public Func<bool> IsAlive { get; init; } = () => true;
    /// <summary>The plan's usage changed (the hours ran out).</summary>
    public Action RefreshPlan { get; init; } = () => { };
    /// <summary>A preview deployment succeeded.</summary>
    public Action Deployed { get; init; } = () => { };
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// State and behavior of one project's chat: history, the live stream, the cloud workspace, the
/// outbox and model selection (ChatStore.swift). UI thread only.
/// </summary>
public sealed class ChatSessionModel
{
    public const int MaxAttachments = 4;
    public const string SelectedModelKey = "d1v_selected_model";
    public const string EngineKey = "project_chat_engine_mode";
    private static readonly TimeSpan StaleRunWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan WorkspaceTimeout = TimeSpan.FromSeconds(180);

    private readonly ChatApi _api;
    private readonly IChatStream _stream;
    private readonly ISettingsStore _settings;
    private readonly ChatHost _host;
    private readonly ChatTranscript _transcript;

    private bool _started;
    private bool _attached;
    private string? _sessionId;
    private ChatHistoryEntry? _oldest;
    private CancellationTokenSource? _streamCancel;
    private int _streamGeneration;
    private CancellationTokenSource? _keepalive;
    private Task? _warmup;
    private bool _loadingModels;
    private string _pendingDelta = "";
    private bool _flushScheduled;
    private bool _runEnded = true;
    private readonly List<OutboxItem> _outbox = [];
    private readonly List<ChatAttachment> _attachments = [];
    private readonly Dictionary<string, IReadOnlyList<ChatAttachment>> _sentImages = new(StringComparer.Ordinal);
    private string _draft;

    public ChatSessionModel(string projectId, ChatApi api, IChatStream stream, ISettingsStore settings, ChatHost? host = null)
    {
        ProjectId = projectId;
        _api = api;
        _stream = stream;
        _settings = settings;
        _host = host ?? new ChatHost();
        _transcript = new ChatTranscript(_host.Time);
        Engine = ChatEngines.FromStored(settings.Get(EngineKey));
        _draft = settings.Get(DraftKey(projectId)) ?? "";
    }

    public static string DraftKey(string projectId) => "project_chat_draft:" + projectId;

    /// <summary>Something shown changed. Raised often while a reply streams: coalesce.</summary>
    public event Action? Changed;

    public string ProjectId { get; }
    public IReadOnlyList<ChatMessage> Messages => _transcript.Messages;
    public ChatHistoryPhase HistoryPhase { get; private set; } = ChatHistoryPhase.Loading;
    public string? HistoryError { get; private set; }
    public bool HasMoreHistory { get; private set; }
    public bool IsLoadingMore { get; private set; }
    public WorkspacePhase WorkspacePhase { get; private set; } = WorkspacePhase.Unknown;
    /// <summary>This month's workspace hours are used up: history stays readable, sending is off.</summary>
    public bool HoursExhausted { get; private set; }
    public string? WorkspaceFailure { get; private set; }
    public bool IsSending { get; private set; }
    public bool IsRunning { get; private set; }
    public bool IsStopping { get; private set; }
    public ChatConnection Connection { get; private set; }
    public IReadOnlyList<OutboxItem> Outbox => _outbox;
    public IReadOnlyList<ChatAttachment> Attachments => _attachments;
    public IReadOnlyList<ChatModel> Models { get; private set; } = [];
    public string SelectedModelId { get; private set; } = "";
    public ChatModel? SelectedModel => Models.FirstOrDefault(m => m.Id == SelectedModelId);
    public ChatEngine Engine { get; private set; }
    public DeploymentStatus? Deployment { get; private set; }
    public Uri? PreviewUrl { get; private set; }
    /// <summary>A one-off problem to show; cleared by <see cref="DismissNotice"/> or the next prompt.</summary>
    public string? Notice { get; private set; }
    public ContextNotice? Context { get; private set; }
    public bool CanAttach => _api.CanUpload;

    public string Draft
    {
        get => _draft;
        set
        {
            if (_draft == value) return;
            _draft = value;
            _settings.Set(DraftKey(ProjectId), value.Length == 0 ? null : value);
            Raise();
        }
    }

    public bool CanCompose => !HoursExhausted;
    public bool CanSend => CanCompose && (Draft.Trim().Length > 0 || _attachments.Count > 0);
    /// <summary>The send button turns into a stop button.</summary>
    public bool CanStop => IsRunning && !IsSending && _sessionId is not null;
    public bool IsWorkspaceStarting => WorkspacePhase is WorkspacePhase.Starting or WorkspacePhase.Syncing || _warmup is { IsCompleted: false };

    /// <summary>The images of a prompt sent from this window, shown until history has their addresses.</summary>
    public IReadOnlyList<ChatAttachment> SentImages(string messageId) => _sentImages.GetValueOrDefault(messageId) ?? [];

    // MARK: Lifecycle

    /// <summary>The page is shown: loads everything the first time and resumes later.</summary>
    public void Attach()
    {
        _attached = true;
        if (!_started)
        {
            _started = true;
            RunAsync(LoadHistoryAsync);
            RunAsync(BootstrapWorkspaceAsync);
            return;
        }
        StartKeepalive();
        if (_streamCancel is null && HistoryPhase == ChatHistoryPhase.Loaded) RunAsync(IsRunning ? ResumeIfRunningAsync : LoadHistoryAsync);
    }

    /// <summary>The page went away: the socket and the polling stop. A run goes on at the server.</summary>
    public void Detach()
    {
        _attached = false;
        _keepalive?.Cancel();
        _keepalive = null;
        CloseStream();
    }

    /// <summary>The connection came back, or the user asked to retry.</summary>
    public void Refresh()
    {
        if (!_started) return;
        if (HistoryPhase == ChatHistoryPhase.Failed) RunAsync(LoadHistoryAsync);
        if (WorkspacePhase == WorkspacePhase.Error) RetryWorkspace();
        if (Connection == ChatConnection.Lost) Reconnect();
    }

    public void EntitlementChanged()
    {
        if (!_started) return;
        if (!_host.CanUseWorkspace())
        {
            MarkHoursExhausted(refreshPlan: false);
        }
        else if (HoursExhausted)
        {
            HoursExhausted = false;
            WorkspacePhase = WorkspacePhase.Unknown;
            RunAsync(BootstrapWorkspaceAsync);
        }
        Raise();
    }

    // MARK: History

    public async Task LoadHistoryAsync()
    {
        if (Messages.Count == 0) HistoryPhase = ChatHistoryPhase.Loading;
        HistoryError = null;
        Raise();
        try
        {
            var entries = await _api.HistoryAsync(ProjectId);
            if (!_host.IsAlive()) return;
            var prepared = ChatPayloadParser.PrepareHistory(entries);
            _transcript.Replace(ChatPayloadParser.MergeRefreshedHistory(prepared, Messages));
            HistoryPhase = ChatHistoryPhase.Loaded;
            HasMoreHistory = entries.Count >= ChatApi.HistoryPageSize;
            _oldest = entries.FirstOrDefault();
            Raise();

            var tail = ChatPayloadParser.Tail(entries);
            if (tail.SessionId is { Length: > 0 } session) _sessionId = session;
            var stale = tail.LastMeaningfulAt is { } at && _host.Time.GetUtcNow() - at > StaleRunWindow;
            if (!tail.EndedRun && !stale && !IsRunning) await ResumeIfRunningAsync();
        }
        catch (AccountApiException e)
        {
            if (e.IsCancelled) return;
            if (Messages.Count == 0)
            {
                HistoryPhase = ChatHistoryPhase.Failed;
                HistoryError = AccountStrings.Message(e);
            }
            else HistoryPhase = ChatHistoryPhase.Loaded;
            Raise();
        }
    }

    public async Task LoadMoreHistoryAsync()
    {
        if (!HasMoreHistory || IsLoadingMore || HistoryPhase != ChatHistoryPhase.Loaded || _oldest is null) return;
        IsLoadingMore = true;
        Raise();
        try
        {
            var entries = await _api.HistoryAsync(ProjectId, _oldest);
            var existing = Messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var older = ChatPayloadParser.PrepareHistory(entries).Where(m => !existing.Contains(m.Id)).ToList();
            var merged = ChatPayloadParser.MergeToolResults(ChatPayloadParser.PrependOlder(older, Messages));
            _transcript.Replace(ChatPayloadParser.DedupeRepeatedResults(merged));
            HasMoreHistory = entries.Count >= ChatApi.HistoryPageSize;
            _oldest = entries.FirstOrDefault() ?? _oldest;
        }
        catch (AccountApiException e)
        {
            // Kept available: the button tries again.
            if (!e.IsCancelled) Notice = AccountStrings.Message(e);
        }
        finally
        {
            IsLoadingMore = false;
            Raise();
        }
    }

    /// <summary>Reattaches to a run still going on the server.</summary>
    private async Task ResumeIfRunningAsync()
    {
        ActiveSession? active;
        try { active = await _api.ActiveSessionAsync(ProjectId); }
        catch (AccountApiException) { return; }
        if (!_host.IsAlive()) return;
        if (active is not { IsRunning: true })
        {
            if (IsRunning && _streamCancel is null)
            {
                // It ended while nobody was listening: history has the rest.
                FinishRun();
                await LoadHistoryAsync();
            }
            return;
        }
        _sessionId = active.SessionId;
        IsRunning = true;
        _runEnded = false;
        _transcript.BeginRun();
        OpenStream(active.SessionId, active.WebSocketUrl);
        Raise();
    }

    /// <summary>Manual retry after the connection was lost.</summary>
    public void Reconnect()
    {
        Connection = ChatConnection.Connecting;
        Raise();
        RunAsync(async () =>
        {
            await LoadHistoryAsync();
            if (Connection == ChatConnection.Connecting && _streamCancel is null) Connection = ChatConnection.Idle;
            Raise();
        });
    }

    // MARK: Workspace

    private async Task BootstrapWorkspaceAsync()
    {
        if (!_host.CanUseWorkspace())
        {
            MarkHoursExhausted(refreshPlan: false);
            return;
        }
        try
        {
            Apply(await _api.WorkspaceStatusAsync(ProjectId));
            if (HoursExhausted) return;
            if (WorkspacePhase == WorkspacePhase.Ready) WorkspaceBecameReady();
            else await EnsureWorkspaceReadyAsync();
        }
        catch (AccountApiException e)
        {
            HandleWorkspaceError(e);
        }
        finally
        {
            StartKeepalive();
        }
    }

    private void Apply(WorkspaceState state)
    {
        var phase = state.Phase;
        if (phase == WorkspacePhase.HoursExhausted)
        {
            MarkHoursExhausted(refreshPlan: true);
            return;
        }
        WorkspacePhase = phase;
        if (phase == WorkspacePhase.Ready) WorkspaceFailure = null;
        Raise();
    }

    private void MarkHoursExhausted(bool refreshPlan)
    {
        var was = HoursExhausted;
        HoursExhausted = true;
        WorkspacePhase = WorkspacePhase.HoursExhausted;
        WorkspaceFailure = null;
        if (refreshPlan && !was) _host.RefreshPlan();
        Raise();
    }

    private void HandleWorkspaceError(AccountApiException e)
    {
        if (e.Kind == AccountErrorKind.WorkspaceHoursExhausted) MarkHoursExhausted(refreshPlan: true);
        else if (!e.IsCancelled && !HoursExhausted)
        {
            WorkspacePhase = WorkspacePhase.Error;
            WorkspaceFailure = AccountStrings.Message(e);
            Raise();
        }
    }

    /// <summary>Starts the workspace if needed and waits for the agent. Concurrent callers share one attempt.</summary>
    private Task EnsureWorkspaceReadyAsync()
    {
        if (HoursExhausted) return Task.FromException(new AccountApiException(AccountErrorKind.WorkspaceHoursExhausted, code: AccountApiException.WorkspaceHoursCode));
        if (WorkspacePhase == WorkspacePhase.Ready) return Task.CompletedTask;
        if (_warmup is { IsCompleted: false } running) return running;
        return _warmup = WarmUpAsync();
    }

    private async Task WarmUpAsync()
    {
        // Lets _warmup be set before anything is shown.
        await Task.Yield();
        var started = _host.Time.GetUtcNow();
        WorkspacePhase = WorkspacePhase.Starting;
        WorkspaceFailure = null;
        Raise();
        try
        {
            var state = await _api.DiscoverWorkspaceAsync(ProjectId);
            while (!state.IsReady)
            {
                if (state.Phase == WorkspacePhase.HoursExhausted || HoursExhausted)
                    throw new AccountApiException(AccountErrorKind.WorkspaceHoursExhausted, code: AccountApiException.WorkspaceHoursCode);
                var elapsed = _host.Time.GetUtcNow() - started;
                if (elapsed > WorkspaceTimeout) throw new AccountApiException(AccountErrorKind.Business, CloudStrings.T("Chat_WorkspaceSlow"));
                await _host.Delay(TimeSpan.FromSeconds(elapsed.TotalSeconds < 30 ? 3 : 5), default);
                if (!_host.IsAlive()) throw new AccountApiException(AccountErrorKind.Cancelled);
                state = await _api.WorkspaceStatusAsync(ProjectId);
            }
            Apply(state);
        }
        catch (AccountApiException e)
        {
            HandleWorkspaceError(e);
            throw;
        }
        WorkspaceBecameReady();
    }

    public void RetryWorkspace() => RunAsync(async () =>
    {
        try { await EnsureWorkspaceReadyAsync(); }
        catch (AccountApiException) { } // shown by the status bar
    });

    private void WorkspaceBecameReady()
    {
        RunAsync(LoadModelsAsync);
        DrainOutbox();
    }

    /// <summary>A periodic status call keeps the workspace from idling out while the chat is open.</summary>
    private void StartKeepalive()
    {
        if (!_attached || _keepalive is not null || HoursExhausted) return;
        var cancel = _keepalive = new CancellationTokenSource();
        RunAsync(async () =>
        {
            while (!cancel.IsCancellationRequested)
            {
                var seconds = WorkspacePhase switch
                {
                    WorkspacePhase.Ready => 600,
                    WorkspacePhase.Standby or WorkspacePhase.Archived or WorkspacePhase.Error => 60,
                    _ => 20,
                };
                await _host.Delay(TimeSpan.FromSeconds(seconds), cancel.Token);
                if (cancel.IsCancellationRequested || !_host.IsAlive()) return;
                if (HoursExhausted || _warmup is { IsCompleted: false }) continue;
                try
                {
                    Apply(await _api.WorkspaceStatusAsync(ProjectId));
                    if (WorkspacePhase == WorkspacePhase.Ready) WorkspaceBecameReady();
                }
                catch (AccountApiException e)
                {
                    if (e.Kind == AccountErrorKind.WorkspaceHoursExhausted) MarkHoursExhausted(refreshPlan: true);
                }
            }
        });
    }

    // MARK: Models

    private async Task LoadModelsAsync()
    {
        if (Models.Count > 0 || _loadingModels) return;
        _loadingModels = true;
        try
        {
            // The list is served by the workspace, which may need a moment after it starts.
            for (var attempt = 0; attempt < 3 && _host.IsAlive(); attempt++)
            {
                try
                {
                    var config = await _api.ModelConfigAsync();
                    if (config.Available.Count > 0)
                    {
                        Models = config.Available;
                        var cached = _settings.Get(SelectedModelKey) ?? "";
                        if (Models.Any(m => m.Id == cached))
                        {
                            SelectedModelId = cached;
                            if (cached != config.Model) await _api.SetModelAsync(cached);
                        }
                        else SelectedModelId = config.Model;
                        Raise();
                        return;
                    }
                }
                catch (AccountApiException) { }
                await _host.Delay(TimeSpan.FromSeconds((attempt + 1) * 4), default);
            }
        }
        finally
        {
            _loadingModels = false;
        }
    }

    public void SelectModel(string id)
    {
        if (id == SelectedModelId) return;
        var previous = SelectedModelId;
        SelectedModelId = id;
        _settings.Set(SelectedModelKey, id);
        Raise();
        RunAsync(async () =>
        {
            try { await _api.SetModelAsync(id); }
            catch (AccountApiException e) when (!e.IsCancelled)
            {
                SelectedModelId = previous;
                _settings.Set(SelectedModelKey, previous);
                Notice = AccountStrings.Message(e);
                Raise();
            }
        });
    }

    public void SelectEngine(ChatEngine engine)
    {
        Engine = engine;
        _settings.Set(EngineKey, engine.Stored());
        Raise();
    }

    // MARK: Sending

    public bool AddAttachment(byte[] data, string filename, string contentType)
    {
        if (!CanAttach || _attachments.Count >= MaxAttachments) return false;
        _attachments.Add(new ChatAttachment(Guid.NewGuid(), data, filename, contentType));
        Raise();
        return true;
    }

    public void RemoveAttachment(Guid id)
    {
        _attachments.RemoveAll(a => a.Id == id);
        Raise();
    }

    public void ShowNotice(string message)
    {
        Notice = message;
        Raise();
    }

    public void DismissNotice()
    {
        Notice = null;
        Raise();
    }

    /// <summary>Sends the draft, or queues it while the workspace starts or a run is going.</summary>
    public void Send()
    {
        if (!CanSend) return;
        var item = new OutboxItem(Guid.NewGuid(), Draft.Trim(), _attachments.ToList());
        _attachments.Clear();
        Draft = "";
        Submit(item);
    }

    private void Submit(OutboxItem item)
    {
        Notice = null;
        if (IsRunning || IsSending || _outbox.Count > 0 || WorkspacePhase != WorkspacePhase.Ready)
        {
            _outbox.Add(item);
            if (WorkspacePhase != WorkspacePhase.Ready && !IsRunning && !IsSending) RetryWorkspace();
            else DrainOutbox();
            Raise();
        }
        else Dispatch(item);
    }

    public void CancelQueued(Guid id)
    {
        _outbox.RemoveAll(i => i.Id == id);
        Raise();
    }

    /// <summary>Puts a queued prompt back into the composer.</summary>
    public void EditQueued(Guid id)
    {
        if (_outbox.FirstOrDefault(i => i.Id == id) is not { } item) return;
        _outbox.Remove(item);
        _attachments.Clear();
        _attachments.AddRange(item.Attachments);
        Draft = item.Text;
        Raise();
    }

    private void DrainOutbox()
    {
        if (HoursExhausted || IsRunning || IsSending || WorkspacePhase != WorkspacePhase.Ready || _outbox.Count == 0 || !_host.IsAlive()) return;
        var next = _outbox[0];
        _outbox.RemoveAt(0);
        Dispatch(next);
    }

    /// <summary>Sends a failed prompt again.</summary>
    public void Retry(string messageId)
    {
        if (Messages.FirstOrDefault(m => m.Id == messageId) is not { Delivery: ChatDelivery.Failed } message || !CanCompose) return;
        var images = SentImages(messageId);
        _transcript.Remove(messageId);
        _sentImages.Remove(messageId);
        Submit(new OutboxItem(Guid.NewGuid(), string.Join("\n", message.Texts), images));
    }

    private void Dispatch(OutboxItem item)
    {
        IsSending = true;
        IsRunning = true;
        IsStopping = false;
        _runEnded = false;
        Context = null;
        var messageId = _transcript.AppendUserMessage(item.Text);
        if (item.Attachments.Count > 0) _sentImages[messageId] = item.Attachments;
        Raise();

        RunAsync(async () =>
        {
            try
            {
                var urls = new List<string>();
                foreach (var attachment in item.Attachments)
                    urls.Add(await _api.UploadImageAsync(attachment.Data, attachment.Filename, attachment.ContentType));
                await EnsureWorkspaceReadyAsync();
                if (!_host.IsAlive()) return;
                // Also after a model or engine change: the server decides whether to start a new
                // session, and then carries the earlier conversation over.
                var request = new ExecuteSessionRequest(ChatPayloadParser.ComposePrompt(item.Text, urls), _sessionId, SelectedModelId, Engine);
                var response = await _api.ExecuteAsync(ProjectId, request);
                if (!_host.IsAlive()) return;
                _sessionId = response.SessionId;
                Context = response.Notice;
                _transcript.SetDelivery(ChatDelivery.Sent, messageId);
                _transcript.BeginRun(response.TurnId);
                IsSending = false;
                OpenStream(response.SessionId, response.WebSocketUrl);
                Raise();
            }
            catch (AccountApiException e)
            {
                IsSending = false;
                IsRunning = false;
                _runEnded = true;
                _transcript.SetDelivery(ChatDelivery.Failed, messageId);
                if (e.Kind == AccountErrorKind.WorkspaceHoursExhausted) MarkHoursExhausted(refreshPlan: true);
                else if (!e.IsCancelled) Notice = AccountStrings.Message(e);
                Raise();
            }
        });
    }

    // MARK: Stopping

    /// <summary>Asks the server to cancel the running session.</summary>
    public void Stop()
    {
        if (!CanStop || IsStopping || _sessionId is not { } session) return;
        IsStopping = true;
        Raise();
        var generation = _streamGeneration;
        RunAsync(async () =>
        {
            try { await _api.CancelAsync(session); }
            catch (AccountApiException e)
            {
                IsStopping = false;
                if (!e.IsCancelled) Notice = AccountStrings.Message(e);
                Raise();
                return;
            }
            // The stream normally confirms with a `cancelled` frame; don't wait for it forever.
            await _host.Delay(TimeSpan.FromSeconds(4), default);
            if (IsStopping && IsRunning && generation == _streamGeneration)
            {
                FlushDelta();
                _transcript.MarkCancelled();
                FinishRun();
            }
        });
    }

    // MARK: Stream

    private void OpenStream(string sessionId, string? url)
    {
        CloseStream();
        // Off screen: Attach asks the server again and reattaches.
        if (!_attached) return;
        _transcript.BeginSession(sessionId);
        var cancel = _streamCancel = new CancellationTokenSource();
        var generation = ++_streamGeneration;
        RunAsync(() => RunStreamAsync(sessionId, url, generation, cancel.Token));
    }

    private void CloseStream()
    {
        _streamCancel?.Cancel();
        _streamCancel = null;
        _streamGeneration++;
        FlushDelta();
        if (Connection != ChatConnection.Lost) Connection = ChatConnection.Idle;
    }

    private async Task RunStreamAsync(string sessionId, string? url, int generation, CancellationToken ct)
    {
        var attempts = 0;
        while (!ct.IsCancellationRequested)
        {
            Connection = attempts == 0 ? ChatConnection.Connecting : ChatConnection.Reconnecting;
            Raise();
            var rejected = false;
            try
            {
                var first = true;
                await foreach (var frame in _stream.FramesAsync(sessionId, url, ct))
                {
                    if (ct.IsCancellationRequested || !_host.IsAlive()) return;
                    if (first)
                    {
                        first = false;
                        attempts = 0;
                        Connection = ChatConnection.Connected;
                        Raise();
                    }
                    Handle(frame);
                }
            }
            catch (ChatStreamException e)
            {
                rejected = e.Failure != ChatStreamFailure.Disconnected;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ct.IsCancellationRequested || generation != _streamGeneration || !_host.IsAlive()) return;
            FlushDelta();
            if (_runEnded)
            {
                Connection = ChatConnection.Idle;
                break;
            }
            if (rejected || ++attempts > 3)
            {
                ConnectionLost();
                break;
            }
            // 1 s, 2 s, 4 s.
            try { await _host.Delay(TimeSpan.FromSeconds(1 << (attempts - 1)), ct); }
            catch (OperationCanceledException) { return; }
        }
        if (generation == _streamGeneration) _streamCancel = null;
        Raise();
    }

    private void ConnectionLost()
    {
        Connection = ChatConnection.Lost;
        IsRunning = false;
        IsStopping = false;
        _runEnded = true;
        _transcript.SettleRunningTools();
        Raise();
    }

    private void Handle(System.Text.Json.JsonElement frame)
    {
        var type = ChatPayloadParser.FrameType(frame);
        if (type is "content_block_delta" or "message_delta")
        {
            if (ChatPayloadParser.DeltaText(frame) is not { Length: > 0 } delta) return;
            _pendingDelta += delta;
            // Tokens arrive faster than the screen needs to redraw.
            if (_flushScheduled) return;
            _flushScheduled = true;
            RunAsync(async () =>
            {
                await _host.Delay(TimeSpan.FromMilliseconds(50), default);
                _flushScheduled = false;
                FlushDelta();
            });
            return;
        }
        FlushDelta();
        var events = _transcript.Apply(frame);
        Raise();
        foreach (var e in events) Process(e);
    }

    private void FlushDelta()
    {
        if (_pendingDelta.Length == 0) return;
        _transcript.AppendDelta(_pendingDelta);
        _pendingDelta = "";
        Raise();
    }

    private void Process(ChatEvent e)
    {
        switch (e.Kind)
        {
            case ChatEventKind.Finished or ChatEventKind.Failed or ChatEventKind.Cancelled:
                FinishRun();
                break;
            case ChatEventKind.ConnectionRefused:
                CloseStream();
                ConnectionLost();
                break;
            case ChatEventKind.Deployment when e.Deployment is { } status:
                Deployment = status;
                if (status.Phase == DeploymentPhase.Succeeded)
                {
                    PreviewUrl = D1V.Core.Cloud.CloudLinks.Web(status.Url) ?? PreviewUrl;
                    _host.Deployed();
                }
                Raise();
                break;
        }
    }

    private void FinishRun()
    {
        _runEnded = true;
        IsRunning = false;
        IsStopping = false;
        IsSending = false;
        Raise();
        // Commits and deployment updates can still follow the result for a while.
        var generation = _streamGeneration;
        RunAsync(async () =>
        {
            var waited = 0;
            while (generation == _streamGeneration)
            {
                await _host.Delay(TimeSpan.FromSeconds(10), default);
                waited += 10;
                if (generation != _streamGeneration) return;
                if (Deployment?.InProgress == true && waited < 300) continue;
                if (!IsRunning) CloseStream();
                Raise();
                return;
            }
        });
        DrainOutbox();
    }

    private void Raise() => Changed?.Invoke();

    /// <summary>Background work of the chat: a surprise is shown, never thrown at the dispatcher.</summary>
    private async void RunAsync(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (AccountApiException e) when (e.IsCancelled) { }
        catch (Exception e)
        {
            Notice = AccountStrings.Message(e);
            Raise();
        }
    }
}
