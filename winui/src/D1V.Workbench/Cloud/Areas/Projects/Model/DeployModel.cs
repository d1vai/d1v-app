using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>
/// The preview deploy and the production release of one project (ProjectDetailStore.swift). The
/// view pauses it when it goes away and resumes it when it comes back. UI thread only.
/// </summary>
public sealed class DeployModel
{
    private readonly ProjectDetailApi _api;
    private readonly Func<Task> _finished;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private CancellationTokenSource? _previewPoll, _releasePoll;
    private PreviewDeployTracker? _tracker;
    private bool _starting, _paused;

    /// <param name="finished">A deployment ended: read the project and its history again.</param>
    public DeployModel(ProjectDetailApi api, Func<Task> finished, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null)
    {
        _api = api;
        _finished = finished;
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    public PreviewDeployState Preview { get; private set; } = new(PreviewDeployPhase.Idle);
    /// <summary>The plan's hours are used up: offer the plans.</summary>
    public bool PlanLimit { get; private set; }
    public ProductionRelease? Release { get; private set; }
    public string? ReleaseError { get; private set; }
    public bool IsSubmitting { get; private set; }
    public event Action? Changed;

    public async Task DeployPreviewAsync()
    {
        if (Preview.Phase == PreviewDeployPhase.Building) return;
        PlanLimit = false;
        _tracker = new PreviewDeployTracker(_now());
        SetPreview(new(PreviewDeployPhase.Building));
        try
        {
            _starting = true;
            await _api.DeployPreviewAsync();
        }
        catch (AccountApiException e)
        {
            _tracker = null;
            PreviewFailed(e);
            return;
        }
        finally
        {
            _starting = false;
        }
        await _finished();
        await FollowPreviewAsync();
    }

    private async Task FollowPreviewAsync()
    {
        if (_paused || _tracker is not { } tracker) return;
        _previewPoll?.Cancel();
        var poll = _previewPoll = new CancellationTokenSource();
        try
        {
            while (true)
            {
                await _delay(PollInterval, poll.Token);
                var response = await _api.PreviewStatusAsync(poll.Token);
                if (poll.IsCancellationRequested) return;
                SetPreview(tracker.Interpret(response, _now()));
                if (Preview.Phase == PreviewDeployPhase.Building) continue;
                _tracker = null;
                await _finished();
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (AccountApiException e)
        {
            if (poll.IsCancellationRequested || e.IsCancelled) return;
            _tracker = null;
            PreviewFailed(e);
        }
    }

    private void PreviewFailed(AccountApiException e)
    {
        PlanLimit = e.Kind == AccountErrorKind.WorkspaceHoursExhausted;
        SetPreview(e.IsCancelled || PlanLimit ? new(PreviewDeployPhase.Idle) : new(PreviewDeployPhase.Failed, AccountStrings.Message(e)));
    }

    public void DismissPreview()
    {
        if (Preview.Phase == PreviewDeployPhase.Building) return;
        PlanLimit = false;
        SetPreview(new(PreviewDeployPhase.Idle));
    }

    /// <summary>Starts a production release. The caller has asked the user to confirm it.</summary>
    public async Task StartReleaseAsync(ReleaseDraft draft)
    {
        if (IsSubmitting || Release?.IsActive == true || !draft.CanSubmit) return;
        await ReleaseCall(() => _api.CreateReleaseAsync(draft.ToJson(_api.ProjectId, _now())));
    }

    public async Task RetryReleaseAsync()
    {
        if (IsSubmitting || Release is not { IsFailed: true } failed) return;
        await ReleaseCall(() => _api.RetryReleaseAsync(failed.Id));
    }

    private async Task ReleaseCall(Func<Task<ProductionRelease>> call)
    {
        ReleaseError = null;
        IsSubmitting = true;
        Changed?.Invoke();
        try
        {
            Release = await call();
        }
        catch (AccountApiException e)
        {
            if (!e.IsCancelled) ReleaseError = AccountStrings.Message(e);
            return;
        }
        finally
        {
            IsSubmitting = false;
            Changed?.Invoke();
        }
        await FollowReleaseAsync();
    }

    /// <summary>Forgets a finished release, so the next one starts from the checks again.</summary>
    public void ClearRelease()
    {
        if (Release?.IsActive == true) return;
        Release = null;
        ReleaseError = null;
        Changed?.Invoke();
    }

    private async Task FollowReleaseAsync()
    {
        if (_paused || Release is not { IsActive: true, Id.Length: > 0 } started) return;
        _releasePoll?.Cancel();
        var poll = _releasePoll = new CancellationTokenSource();
        var failures = 0;
        while (true)
        {
            try
            {
                await _delay(PollInterval, poll.Token);
                var current = await _api.ReleaseAsync(started.Id, poll.Token);
                if (poll.IsCancellationRequested) return;
                failures = 0;
                ReleaseError = null;
                Release = current;
                Changed?.Invoke();
                if (current.IsActive) continue;
                await _finished();
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (AccountApiException e)
            {
                if (poll.IsCancellationRequested || e.IsCancelled) return;
                // A dropped poll is not a failed release; give up only after several in a row.
                if (++failures < 5) continue;
                ReleaseError = AccountStrings.Message(e);
                Changed?.Invoke();
                return;
            }
        }
    }

    public void Pause()
    {
        _paused = true;
        _previewPoll?.Cancel();
        _releasePoll?.Cancel();
        _previewPoll = _releasePoll = null;
    }

    public void Resume()
    {
        _paused = false;
        // Not while a request is still starting one: that call follows it itself.
        if (_previewPoll is null && !_starting && _tracker is not null) _ = FollowPreviewAsync();
        if (_releasePoll is null && !IsSubmitting) _ = FollowReleaseAsync();
    }

    private void SetPreview(PreviewDeployState state)
    {
        Preview = state;
        Changed?.Invoke();
    }
}
