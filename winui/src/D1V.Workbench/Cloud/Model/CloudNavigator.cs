namespace D1V.Workbench.Cloud;

/// <summary>One page on the stack. Its view lives as long as the entry, so going back finds it as it was.</summary>
public sealed class CloudEntry(CloudRoute route)
{
    public CloudRoute Route { get; internal set; } = route;
}

/// <summary>The back stack of the cloud pages of one window (the Mac's <c>projectsPath</c>). UI thread only.</summary>
public sealed class CloudNavigator
{
    private readonly List<CloudEntry> _stack;

    public CloudNavigator(CloudRoute root) => _stack = [new CloudEntry(root)];

    public IReadOnlyList<CloudEntry> Stack => _stack;
    public CloudEntry Current => _stack[^1];
    public bool CanGoBack => _stack.Count > 1;

    /// <summary>The page on top changed.</summary>
    public event Action? Changed;

    public void Push(CloudRoute route)
    {
        if (Current.Route == route) return;
        _stack.Add(new CloudEntry(route));
        Changed?.Invoke();
    }

    public bool Back()
    {
        if (!CanGoBack) return false;
        _stack.RemoveAt(_stack.Count - 1);
        Changed?.Invoke();
        return true;
    }

    public void PopToRoot()
    {
        if (!CanGoBack) return;
        _stack.RemoveRange(1, _stack.Count - 1);
        Changed?.Invoke();
    }

    /// <summary>Changes the current page in place (another tab): going back leaves the page, not the tab.</summary>
    public void Replace(CloudRoute route)
    {
        if (Current.Route == route) return;
        Current.Route = route;
        Changed?.Invoke();
    }
}
