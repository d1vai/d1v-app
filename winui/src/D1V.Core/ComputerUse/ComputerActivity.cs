namespace D1V.Core.ComputerUse;

/// <summary>One question: may the agent do this, once? It lapses before the daemon gives up on the call.</summary>
public sealed record ComputerConfirmation(Guid Id, Guid RunId, string AppName, string Action);

/// <summary>One stretch of work in one app during one turn (ComputerUseActivityCenter.Run).</summary>
public sealed record ComputerRun(Guid Id, string SessionId, string AppName, long Window, string Label, int Steps)
{
    public ComputerConfirmation? Confirmation { get; init; }
}

/// <summary>
/// What the agent is doing in other apps, for the overlay. Only runs that are in progress are kept.
/// Thread-safe; <see cref="Changed"/> is raised on the thread that made the change.
/// </summary>
public sealed class ComputerActivity
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ComputerRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, TaskCompletionSource<bool>> _waiting = [];

    public event Action? Changed;

    public IReadOnlyList<ComputerRun> Runs
    {
        get { lock (_gate) return [.. _runs.Values]; }
    }

    public Guid Step(string session, string appName, long window, string label)
    {
        ComputerRun run;
        TaskCompletionSource<bool>? dropped = null;
        lock (_gate)
        {
            if (_runs.TryGetValue(session, out var last) && last.AppName == appName)
                run = last with { Window = window, Label = label, Steps = last.Steps + 1 };
            else
            {
                if (last?.Confirmation is { } old) _waiting.Remove(old.Id, out dropped);
                run = new(Guid.NewGuid(), session, appName, window, label, 1);
            }
            _runs[session] = run;
        }
        dropped?.TrySetResult(false);
        Changed?.Invoke();
        return run.Id;
    }

    public void SetLabel(Guid run, string label) => Update(run, r => r with { Label = label });

    public bool IsActive(Guid run)
    {
        lock (_gate) return _runs.Values.Any(r => r.Id == run);
    }

    /// <summary>Asks the user to allow one action. False when they decline, the run ends or time runs out.</summary>
    public async Task<bool> ConfirmAsync(Guid runId, string action, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (limit <= TimeSpan.Zero) return false;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ComputerConfirmation confirmation;
        lock (_gate)
        {
            var run = _runs.Values.FirstOrDefault(r => r.Id == runId);
            if (run is null || run.Confirmation is not null) return false;
            confirmation = new(Guid.NewGuid(), runId, run.AppName, action.Length > 240 ? action[..240] : action);
            _waiting[confirmation.Id] = answer;
            _runs[run.SessionId] = run with { Confirmation = confirmation };
        }
        Changed?.Invoke();
        using var lapse = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lapse.CancelAfter(limit);
        using (lapse.Token.Register(() => Answer(confirmation.Id, false)))
            return await answer.Task.ConfigureAwait(false);
    }

    /// <summary>The user's answer. Late or repeated answers do nothing.</summary>
    public void Answer(Guid confirmation, bool allow)
    {
        TaskCompletionSource<bool>? answer;
        lock (_gate)
        {
            if (!_waiting.Remove(confirmation, out answer)) return;
            foreach (var run in _runs.Values.Where(r => r.Confirmation?.Id == confirmation).ToArray())
                _runs[run.SessionId] = run with { Confirmation = null };
        }
        answer.TrySetResult(allow);
        Changed?.Invoke();
    }

    public void End(string session)
    {
        TaskCompletionSource<bool>? answer = null;
        lock (_gate)
        {
            if (!_runs.Remove(session, out var run)) return;
            if (run.Confirmation is { } open) _waiting.Remove(open.Id, out answer);
        }
        answer?.TrySetResult(false);
        Changed?.Invoke();
    }

    public void EndAll()
    {
        foreach (var run in Runs) End(run.SessionId);
    }

    private void Update(Guid id, Func<ComputerRun, ComputerRun> change)
    {
        lock (_gate)
        {
            var run = _runs.Values.FirstOrDefault(r => r.Id == id);
            if (run is null) return;
            _runs[run.SessionId] = change(run);
        }
        Changed?.Invoke();
    }
}
