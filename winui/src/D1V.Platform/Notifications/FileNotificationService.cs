using D1V.Platform.Activation;

namespace D1V.Platform.Notifications;

/// <summary>
/// Test seam (<c>D1V_TEST_TOAST_FILE</c>, isolated test instances only): an isolated instance never
/// registers Windows toasts, so this one writes what a toast's buttons would carry to
/// <c>&lt;file&gt;.shown</c> and takes an activation from <c>&lt;file&gt;</c> (line 1: the argument
/// string, line 2: what was typed in the reply box), parsed as a real activation is.
/// </summary>
public sealed class FileNotificationService(string file) : INotificationService, IApprovalNotifications
{
    private readonly object _gate = new();
    private Timer? _timer;
    private Action<NotificationAction>? _invoked;

    public event Action<NotificationAction>? Invoked
    {
        add
        {
            lock (_gate)
            {
                _invoked += value;
                _timer ??= new Timer(_ => Read(), null, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300));
            }
        }
        remove { lock (_gate) _invoked -= value; }
    }

    public void Register() { }

    public void Show(SessionNotification notification) =>
        Write(new NotificationAction(NotificationVerb.Open, notification.SessionId));

    public void ShowApproval(ApprovalToast toast) =>
        Write(new NotificationAction(NotificationVerb.RejectWithNote, toast.SessionId, toast.Ticket));

    public Task ClearSessionAsync(string sessionId) => Task.CompletedTask;

    public Task ClearAllAsync() => Task.CompletedTask;

    public void Unregister()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Write(NotificationAction action)
    {
        try
        {
            lock (_gate) File.AppendAllText(file + ".shown", action.ToArguments() + "\n");
        }
        catch (IOException) { }
    }

    private void Read()
    {
        NotificationAction? action;
        lock (_gate)
        {
            if (!File.Exists(file)) return;
            try
            {
                var lines = File.ReadAllLines(file);
                File.Delete(file);
                action = lines.Length == 0 ? null : NotificationAction.Parse(lines[0])
                    ?.WithInput(lines.Length > 1 ? [new(NotificationAction.NoteInputId, lines[1])] : null);
            }
            catch (IOException) { return; }
        }
        if (action is not null) _invoked?.Invoke(action);
    }
}
