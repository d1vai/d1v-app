using D1V.Core.Account;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>
/// A value loaded on demand and kept while it is refreshed (Loader in ProjectDetailStore.swift).
/// The newest load wins; a failed refresh keeps what is shown. UI thread only.
/// </summary>
public sealed class Loader<T>(Func<Task<T>> fetch) where T : class
{
    private int _generation;

    public T? Value { get; private set; }
    public CloudLoad State { get; private set; }
    /// <summary>Why the last load failed.</summary>
    public string? Error { get; private set; }
    public bool IsLoading { get; private set; }
    public event Action? Changed;

    public async Task LoadAsync()
    {
        var generation = ++_generation;
        IsLoading = true;
        Error = null;
        if (Value is null) State = CloudLoad.Loading;
        Changed?.Invoke();
        try
        {
            var value = await fetch();
            if (generation != _generation) return;
            Value = value;
            State = CloudLoad.Loaded;
        }
        catch (AccountApiException e)
        {
            if (generation != _generation) return;
            if (!e.IsCancelled) Error = AccountStrings.Message(e);
            if (Value is null) State = e.IsCancelled ? CloudLoad.Idle : CloudLoad.Failed;
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoading = false;
                Changed?.Invoke();
            }
        }
    }

    /// <summary>Forgets the value (another environment or branch) and loads again.</summary>
    public Task ReloadAsync()
    {
        Value = null;
        State = CloudLoad.Idle;
        return LoadAsync();
    }
}

/// <summary>How an action (save, delete, sync) ended.</summary>
/// <param name="Error">What to say; null when it worked or was cancelled.</param>
/// <param name="PlanLimit">The plan's limit was hit: offer the plans.</param>
public sealed record ActionResult(bool Ok, string? Error = null, bool PlanLimit = false)
{
    public static readonly ActionResult Done = new(true);

    public static async Task<ActionResult> RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            return Done;
        }
        catch (AccountApiException e)
        {
            var limit = e.Kind is AccountErrorKind.ProjectLimitReached or AccountErrorKind.WorkspaceHoursExhausted;
            return new(false, e.IsCancelled ? null : AccountStrings.Message(e), limit);
        }
    }
}
