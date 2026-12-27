using D1V.Core.Protocol;

namespace D1V.Workbench.Tasks;

/// <summary>A scheduled task asked for from outside the page (voice control): the page opens its form.</summary>
public static class ScheduleDraftRequest
{
    private static (LocalScheduleRule Rule, string Prompt)? _pending;

    public static event Action? Posted;

    public static bool IsPending => _pending is not null;

    public static void Post(LocalScheduleRule rule, string prompt)
    {
        _pending = (rule, prompt);
        Posted?.Invoke();
    }

    public static (LocalScheduleRule Rule, string Prompt)? Take()
    {
        var taken = _pending;
        _pending = null;
        return taken;
    }
}
