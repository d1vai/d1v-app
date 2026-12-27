using D1V.Core.Account;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud;

/// <summary>
/// One thing loaded from the server: its value, state and error. A newer load or a reset discards
/// an older answer, and a failed reload keeps what is shown. UI thread only.
/// </summary>
public sealed class CloudRemote<T> where T : class
{
    private int _sequence;

    public CloudLoad State { get; private set; }
    public T? Value { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;

    public async Task LoadAsync(Func<Task<T>> fetch)
    {
        var sequence = ++_sequence;
        if (Value is null) State = CloudLoad.Loading;
        Error = null;
        Changed?.Invoke();
        try
        {
            var value = await fetch();
            if (sequence != _sequence) return;
            Value = value;
            State = CloudLoad.Loaded;
        }
        catch (AccountApiException e)
        {
            if (sequence != _sequence) return;
            if (!e.IsCancelled) Error = AccountStrings.Message(e);
            if (Value is null) State = e.IsCancelled ? CloudLoad.Idle : CloudLoad.Failed;
        }
        Changed?.Invoke();
    }

    public void Set(T value)
    {
        Value = value;
        State = CloudLoad.Loaded;
        Changed?.Invoke();
    }

    public void Reset()
    {
        _sequence++;
        Value = null;
        Error = null;
        State = CloudLoad.Idle;
        Changed?.Invoke();
    }
}

public static class CloudAction
{
    /// <summary>Runs a change on the server: null when it worked, else what to tell the user.</summary>
    public static async Task<string?> RunAsync(Func<Task> work)
    {
        try
        {
            await work();
            return null;
        }
        catch (AccountApiException e)
        {
            return e.IsCancelled ? "" : AccountStrings.Message(e);
        }
    }
}
