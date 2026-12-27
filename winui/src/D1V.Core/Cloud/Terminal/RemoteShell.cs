using System.Text;
using System.Threading.Channels;
using D1V.Core.Account;
using D1V.Core.Store;

namespace D1V.Core.Cloud.Shells;

public enum ShellPhase
{
    /// <summary>Asking the server for a session.</summary>
    Starting,
    Connecting,
    Ready,
    Reconnecting,
    /// <summary>Nothing is shown: the socket is closed and the shell keeps running on the server.</summary>
    Detached,
    /// <summary>The shell process ended.</summary>
    Exited,
    Failed,
    /// <summary>This month's cloud workspace hours are used up.</summary>
    QuotaExhausted,
    /// <summary>Closed by the user.</summary>
    Ended,
}

/// <summary>Why a shell failed; the view turns it into text.</summary>
public enum ShellFailure { None, ConnectionLost, Unresponsive, Insecure, Unexpected, Request }

/// <summary>Timing of one shell; tests shorten it.</summary>
public sealed record ShellTiming
{
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan Delay(int attempt) => TimeSpan.FromTicks(Math.Min(MaxDelay.Ticks, BaseDelay.Ticks << Math.Clamp(attempt, 0, 20)));
}

/// <summary>
/// One cloud shell (TerminalSession.swift without its view): the session on the server, its
/// socket, reconnecting and ending. State lives on the dispatcher's thread; <see cref="Output"/>
/// is raised on the socket's thread. Nothing typed, printed or ticketed is ever logged.
/// </summary>
public sealed class RemoteShell
{
    private readonly ShellSessionsApi _api;
    private readonly Func<ITerminalSocket> _sockets;
    private readonly IUiDispatcher _ui;
    private readonly ShellTiming _timing;
    private readonly bool _allowLocalhost;
    private Connection? _connection;
    private ShellConnection? _ticket;
    private CancellationTokenSource? _work;
    private int _attempt;
    private int _columns = 100, _rows = 30;

    public RemoteShell(ShellSessionsApi api, Func<ITerminalSocket> sockets, IUiDispatcher ui, string? projectId, string name,
        ShellTiming? timing = null, bool allowLocalhost = false)
    {
        _api = api;
        _sockets = sockets;
        _ui = ui;
        _timing = timing ?? new ShellTiming();
        _allowLocalhost = allowLocalhost;
        ProjectId = projectId;
        Name = name;
    }

    /// <summary>Null for the account's workspace.</summary>
    public string? ProjectId { get; }
    public string Name { get; }
    public ShellPhase Phase { get; private set; } = ShellPhase.Detached;
    public ShellFailure Failure { get; private set; }
    /// <summary>The server's words or code of the failure, when it has them.</summary>
    public string? FailureDetail { get; private set; }
    public int Attempt => _attempt;
    public string Cwd { get; private set; } = "";
    public int? ExitCode { get; private set; }
    public string? ExitSignal { get; private set; }
    public bool AcceptsInput => Phase == ShellPhase.Ready;
    public bool IsLive => Phase is ShellPhase.Starting or ShellPhase.Connecting or ShellPhase.Ready or ShellPhase.Reconnecting or ShellPhase.Detached;

    public event Action? Changed;
    public event Action<ReadOnlyMemory<byte>>? Output;

    /// <summary>Creates a session on the server and connects to it.</summary>
    public Task StartAsync()
    {
        _attempt = 0;
        _ticket = null;
        Set(ShellPhase.Starting);
        return RunAsync(async ct =>
        {
            var (columns, rows) = (_columns, _rows);
            var created = await _api.CreateAsync(ProjectId, columns, rows, CancellationToken.None);
            if (ct.IsCancellationRequested)
            {
                // Left while the server was making it: keep it to return to. Closed or replaced: end it.
                if (Phase == ShellPhase.Detached && _ticket is null) _ticket = created;
                else await CloseQuietly(created.SessionId);
                return;
            }
            _ticket = created;
            Cwd = created.Cwd;
            Connect(used: false);
        });
    }

    /// <summary>Reconnects after a failure or a detach, or starts over when there is no session to return to.</summary>
    public Task RetryAsync()
    {
        if (Phase is ShellPhase.Starting or ShellPhase.Connecting or ShellPhase.Ready or ShellPhase.Reconnecting or ShellPhase.Ended) return Task.CompletedTask;
        _attempt = 0;
        return _ticket is null || Phase is ShellPhase.Exited ? StartAsync() : ReconnectAsync(TimeSpan.Zero);
    }

    /// <summary>Closes the socket and leaves the shell running; <see cref="RetryAsync"/> returns to it.</summary>
    public void Detach()
    {
        if (Phase is not (ShellPhase.Starting or ShellPhase.Connecting or ShellPhase.Ready or ShellPhase.Reconnecting)) return;
        _work?.Cancel();
        Drop(detach: true);
        Set(ShellPhase.Detached);
    }

    /// <summary>Ends the shell on the server.</summary>
    public async Task EndAsync()
    {
        if (Phase == ShellPhase.Ended) return;
        var alive = Phase != ShellPhase.Exited;
        _work?.Cancel();
        Drop(detach: false);
        var session = _ticket?.SessionId;
        _ticket = null;
        Set(ShellPhase.Ended);
        if (alive && session is not null) await CloseQuietly(session);
    }

    /// <summary>The account's session ended: lets go without any request.</summary>
    public void Abandon()
    {
        _work?.Cancel();
        Drop(detach: false);
        _ticket = null;
        Set(ShellPhase.Ended);
    }

    /// <summary>Terminal input. Safe from any thread; dropped unless connected.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _connection) is not { IsReady: true } connection) return;
        foreach (var frame in TerminalWire.InputFrames(data)) connection.Send(new SocketMessage(true, frame));
    }

    /// <summary>Ctrl-C as a signal too, so it works when the program ignores the key.</summary>
    public void Interrupt()
    {
        if (_connection is not { IsReady: true } connection) return;
        connection.Send(TerminalWire.Interrupt);
        Write([0x03]);
    }

    public void Resize(int columns, int rows)
    {
        (columns, rows) = TerminalWire.Clamp(columns, rows);
        _columns = columns;
        _rows = rows;
        if (_connection is { IsReady: true } connection) connection.Send(TerminalWire.Resize(columns, rows));
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        _work?.Cancel();
        var work = _work = new CancellationTokenSource();
        try
        {
            await action(work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
        }
        catch (AccountApiException e)
        {
            if (work.IsCancellationRequested || e.IsCancelled) return;
            if (e.Kind == AccountErrorKind.WorkspaceHoursExhausted) Set(ShellPhase.QuotaExhausted);
            else if (e.Kind == AccountErrorKind.Transport && _ticket is not null) Failed(ShellFailure.ConnectionLost, null, retryable: true);
            else
            {
                // The session is gone on the server: retrying would fail again, so the next try starts a new one.
                if (Phase == ShellPhase.Reconnecting) _ticket = null;
                Fail(ShellFailure.Request, e.ServerMessage);
            }
        }
    }

    private Task ReconnectAsync(TimeSpan delay)
    {
        var session = _ticket!.SessionId;
        _attempt++;
        Set(ShellPhase.Reconnecting);
        return RunAsync(async ct =>
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            // Tickets are single use.
            var fresh = await _api.TicketAsync(session, ct);
            if (ct.IsCancellationRequested) return;
            _ticket = fresh;
            Connect(used: true);
        });
    }

    private void Connect(bool used)
    {
        Drop(detach: false);
        var ticket = _ticket!;
        if (TerminalWire.SocketUrl(ticket.WebSocketUrl, ticket.Ticket, _allowLocalhost) is not { } url)
        {
            Fail(ShellFailure.Insecure, null);
            return;
        }
        if (!used) Set(ShellPhase.Connecting);
        var connection = new Connection(this, _sockets(), ticket.SessionId);
        Volatile.Write(ref _connection, connection);
        _ = Task.Run(() => connection.RunAsync(url));
    }

    private void Drop(bool detach)
    {
        if (Interlocked.Exchange(ref _connection, null) is { } connection) connection.Close(detach);
    }

    private void Handle(Connection from, ServerControl control)
    {
        if (_connection != from) return;
        switch (control)
        {
            case ServerControl.Ready ready when ready.SessionId != from.SessionId:
                Drop(detach: false);
                Fail(ShellFailure.Insecure, null);
                break;
            case ServerControl.Ready ready:
                _attempt = 0;
                Cwd = ready.Cwd;
                from.IsReady = true;
                from.Send(TerminalWire.Resize(_columns, _rows));
                from.StartHeartbeat(_timing);
                Set(ShellPhase.Ready);
                break;
            case ServerControl.Moved moved:
                Cwd = moved.Path;
                Changed?.Invoke();
                break;
            case ServerControl.Exit exit:
                Drop(detach: false);
                ExitCode = exit.Code;
                ExitSignal = exit.Signal;
                Set(ShellPhase.Exited);
                break;
            case ServerControl.Error error:
                Drop(detach: false);
                Failed(ShellFailure.Unexpected, error.Code, error.Retryable);
                break;
        }
    }

    private void Lost(Connection from, ShellFailure failure, bool retryable)
    {
        if (_connection != from) return;
        Drop(detach: false);
        Failed(failure, null, retryable);
    }

    private void Failed(ShellFailure failure, string? detail, bool retryable)
    {
        if (Phase == ShellPhase.Ended) return;
        if (retryable && _attempt < _timing.MaxAttempts && _ticket is not null) _ = ReconnectAsync(_timing.Delay(_attempt));
        else Fail(failure, detail);
    }

    private void Fail(ShellFailure failure, string? detail)
    {
        Failure = failure;
        FailureDetail = detail;
        Set(ShellPhase.Failed);
    }

    private void Set(ShellPhase phase)
    {
        Phase = phase;
        Changed?.Invoke();
    }

    private async Task CloseQuietly(string session)
    {
        try { await _api.CloseAsync(session); }
        catch (AccountApiException) { /* the server ends idle sessions by itself */ }
    }

    /// <summary>One socket: a single writer in order, a reader, and the heartbeat.</summary>
    private sealed class Connection(RemoteShell owner, ITerminalSocket socket, string sessionId)
    {
        private readonly Channel<SocketMessage> _outbox = Channel.CreateUnbounded<SocketMessage>(new() { SingleReader = true });
        private readonly CancellationTokenSource _cancel = new();
        private long _expectedPong;

        public string SessionId { get; } = sessionId;
        public volatile bool IsReady;

        public void Send(SocketMessage message) => _outbox.Writer.TryWrite(message);
        public void Send(string control) => Send(new SocketMessage(false, Encoding.UTF8.GetBytes(control)));

        /// <summary>Sends what is queued (and the detach), then closes.</summary>
        public void Close(bool detach)
        {
            if (detach && IsReady) Send(TerminalWire.Detach);
            IsReady = false;
            _outbox.Writer.TryComplete();
            _cancel.CancelAfter(TimeSpan.FromMilliseconds(detach ? 500 : 0));
        }

        public async Task RunAsync(Uri url)
        {
            var connected = false;
            try
            {
                if (await socket.ConnectAsync(url, TerminalWire.Subprotocol, _cancel.Token).ConfigureAwait(false) != TerminalWire.Subprotocol)
                {
                    Report(ShellFailure.Insecure, retryable: false);
                    return;
                }
                connected = true;
                var (columns, rows) = (owner._columns, owner._rows);
                Send(TerminalWire.Open(columns, rows));
                var writer = WriteAsync();
                var reader = ReadAsync();
                await writer.ConfigureAwait(false);
                await _cancel.CancelAsync().ConfigureAwait(false);
                await reader.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The exception may quote the URL with its ticket: not logged.
                if (!connected || !_cancel.IsCancellationRequested) Report(ShellFailure.ConnectionLost, retryable: true);
            }
            finally
            {
                socket.Dispose();
            }
        }

        private async Task WriteAsync()
        {
            try
            {
                await foreach (var message in _outbox.Reader.ReadAllAsync(_cancel.Token).ConfigureAwait(false))
                    await socket.SendAsync(message, _cancel.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                if (!_cancel.IsCancellationRequested) Report(ShellFailure.ConnectionLost, retryable: true);
            }
        }

        private async Task ReadAsync()
        {
            try
            {
                while (await socket.ReceiveAsync(_cancel.Token).ConfigureAwait(false) is { } message)
                {
                    if (message.IsBinary)
                    {
                        if (TerminalWire.Output(message.Data) is not { } output) { Report(ShellFailure.Insecure, retryable: false); return; }
                        if (owner._connection == this) owner.Output?.Invoke(output);
                        continue;
                    }
                    switch (TerminalWire.Control(Encoding.UTF8.GetString(message.Data)))
                    {
                        case null:
                            Report(ShellFailure.Insecure, retryable: false);
                            return;
                        case ServerControl.Pong pong:
                            Interlocked.CompareExchange(ref _expectedPong, 0, pong.Timestamp);
                            break;
                        case { } control:
                            owner._ui.Post(() => owner.Handle(this, control));
                            break;
                    }
                }
                if (!_cancel.IsCancellationRequested) Report(ShellFailure.ConnectionLost, retryable: true);
            }
            catch (Exception)
            {
                if (!_cancel.IsCancellationRequested) Report(ShellFailure.ConnectionLost, retryable: true);
            }
        }

        public async void StartHeartbeat(ShellTiming timing)
        {
            try
            {
                while (IsReady)
                {
                    var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    Interlocked.Exchange(ref _expectedPong, stamp);
                    Send(TerminalWire.Ping(stamp));
                    await Task.Delay(timing.HeartbeatTimeout, _cancel.Token).ConfigureAwait(false);
                    if (Interlocked.Read(ref _expectedPong) != 0)
                    {
                        Report(ShellFailure.Unresponsive, retryable: true);
                        return;
                    }
                    await Task.Delay(timing.HeartbeatInterval, _cancel.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void Report(ShellFailure failure, bool retryable) => owner._ui.Post(() => owner.Lost(this, failure, retryable));
    }
}
