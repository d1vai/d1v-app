using D1V.Core.Protocol;

namespace D1V.Core.Workbench;

/// <summary>A background task that just ended and may be announced.</summary>
public sealed record TaskEnded(LocalTaskInfo Task, bool Failed);

/// <summary>
/// The background-task rules of SystemNotificationPolicy.swift: which changes are news, and when a
/// notification about one may be shown.
/// </summary>
public sealed class TaskNotificationPolicy
{
    private Dictionary<string, LocalTaskState>? _known;
    private bool _wasConnected;

    /// <summary>
    /// The tasks that went from queued, running or waiting to succeeded, failed or lost since the
    /// last call. A stopped task was ended on purpose and is not news. The first look after
    /// connecting is a baseline.
    /// </summary>
    public IReadOnlyList<TaskEnded> Update(bool connected, IReadOnlyList<LocalTaskInfo> tasks)
    {
        var ended = new List<TaskEnded>();
        if (connected && _wasConnected && _known is not null)
            foreach (var task in tasks)
            {
                if (!_known.TryGetValue(task.Id, out var before) || !before.IsActive()) continue;
                if (task.State == LocalTaskState.Succeeded) ended.Add(new TaskEnded(task, false));
                else if (task.State is LocalTaskState.Failed or LocalTaskState.Lost) ended.Add(new TaskEnded(task, true));
            }
        _wasConnected = connected;
        _known = tasks.ToDictionary(t => t.Id, t => t.State, StringComparer.Ordinal);
        return ended;
    }

    /// <summary>
    /// A failure is shown unless the person is looking at its session; a success only while D1V is
    /// in the background.
    /// </summary>
    public static bool ShouldNotify(bool failed, bool appIsActive, bool sessionOnScreen) =>
        failed ? !(appIsActive && sessionOnScreen) : !appIsActive;
}
