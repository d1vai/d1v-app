using D1V.Core.Cloud.Shells;

namespace D1V.Workbench.Cloud.Areas.Terminal;

/// <summary>
/// The account's open cloud shells (TerminalStore.swift), shared by every terminal page. Shells
/// keep running on the server while no page shows them: the sockets close with the last page and
/// reopen with the next. UI thread only.
/// </summary>
public sealed class TerminalStore
{
    private readonly Func<string?, string, RemoteShell> _create;
    private readonly List<RemoteShell> _shells = [];
    private RemoteShell? _selected;
    private int _viewers;

    public TerminalStore(Func<string?, string, RemoteShell> create) => _create = create;

    public IReadOnlyList<RemoteShell> Shells => _shells;
    public RemoteShell? Selected => _selected;
    /// <summary>The list or the selection changed (a shell's own state is its <see cref="RemoteShell.Changed"/>).</summary>
    public event Action? Changed;
    /// <summary>A shell was removed: its screen can go.</summary>
    public event Action<RemoteShell>? Removed;

    public RemoteShell Open(string? projectId, string name)
    {
        var shell = _create(projectId, name);
        _shells.Add(shell);
        _selected = shell;
        Changed?.Invoke();
        _ = shell.StartAsync();
        return shell;
    }

    public void Select(RemoteShell shell)
    {
        if (_selected == shell || !_shells.Contains(shell)) return;
        _selected = shell;
        Changed?.Invoke();
    }

    /// <summary>Shows the project's newest shell when the selected one belongs elsewhere.</summary>
    public void Prefer(string? projectId)
    {
        if (_selected?.ProjectId != projectId && _shells.LastOrDefault(s => s.ProjectId == projectId) is { } shell) Select(shell);
    }

    public async Task CloseAsync(RemoteShell shell)
    {
        var index = _shells.IndexOf(shell);
        if (index < 0) return;
        _shells.RemoveAt(index);
        if (_selected == shell) _selected = _shells.Count == 0 ? null : _shells[Math.Min(index, _shells.Count - 1)];
        Removed?.Invoke(shell);
        Changed?.Invoke();
        await shell.EndAsync();
    }

    /// <summary>A page started showing shells.</summary>
    public void Attach()
    {
        if (_viewers++ > 0) return;
        foreach (var shell in _shells.Where(s => s.Phase == ShellPhase.Detached)) _ = shell.RetryAsync();
    }

    public void Detach()
    {
        if (_viewers == 0 || --_viewers > 0) return;
        foreach (var shell in _shells) shell.Detach();
    }

    /// <summary>The account's session ended: everything goes, without requests.</summary>
    public void Reset()
    {
        foreach (var shell in _shells.ToList())
        {
            shell.Abandon();
            _shells.Remove(shell);
            Removed?.Invoke(shell);
        }
        _selected = null;
        Changed?.Invoke();
    }
}
