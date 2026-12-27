using D1V.Core.Localization;
using D1V.Core.Protocol;
using D1V.Core.Store;
using D1V.Core.Transcript;

namespace D1V.Core.Voice;

/// <summary>
/// The agent behind voice control: the one voice session on the local daemon. It is created in
/// Ask mode and voice never changes a session's mode or answers its requests.
/// </summary>
/// <param name="show">Opens a session in D1V (it needs an answer there).</param>
/// <param name="draft">Opens the form for a new scheduled task.</param>
public sealed class VoiceStoreAgent(LocalAgentStore store, VoiceSettings settings, Action<string> show, Action<LocalScheduleRule, string> draft) : IVoiceAgent
{
    public TimeSpan PollEvery { get; set; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private string? _sessionId;
    private CancellationTokenSource? _watch;
    private Task<string?>? _creating;

    public bool IsRunning => _sessionId is { } id && store.Session(id)?.State is LocalSessionState.Running or LocalSessionState.Waiting;

    public IReadOnlyList<(string Id, string Name)> Schedules =>
        store.Schedules.IsSupported ? store.Schedules.All.Where(s => s.Id.Length > 0).Select(s => (s.Id, s.Spec.Name)).ToList() : [];

    public Task<bool> RunScheduleAsync(string id) => store.Schedules.RunAsync(id);

    public void DraftSchedule(LocalScheduleRule rule, string prompt) => draft(rule, prompt);

    public void Stop()
    {
        if (_sessionId is not { } id) return;
        _watch?.Cancel();
        store.Interrupt(id);
    }

    private async Task<bool> ConnectAsync()
    {
        store.Connect(launchDaemon: true);
        var deadline = DateTime.UtcNow + ConnectTimeout;
        while (!store.Connection.IsConnected && DateTime.UtcNow < deadline) await Task.Delay(PollEvery);
        return store.Connection.IsConnected;
    }

    /// <summary>The voice session, created once; the sidebar row and the talk key share this.</summary>
    public Task<string?> OpenSessionAsync()
    {
        if (_creating is { IsCompleted: false } running) return running;
        return _creating = OpenAsync();
    }

    private async Task<string?> OpenAsync()
    {
        if (!await ConnectAsync()) return null;
        if (VoiceSession.Current(store.Sessions, settings.SessionId) is { } session)
        {
            settings.SessionId = session.Id;
            store.Open(session.Id);
            return session.Id;
        }
        var id = await store.CreateQuietSessionAsync(Folder(), L.T("Voice Control"));
        if (id is not null) settings.SessionId = id;
        return id;
    }

    /// <summary>The folder of the latest session with a model: the home folder often has none.</summary>
    private string Folder() => store.Sessions
        .Where(s => s.Model.Length > 0 && s.State != LocalSessionState.Archived && Directory.Exists(s.Cwd))
        .MaxBy(s => s.UpdatedAt)?.Cwd ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>What the agent is told besides the words: where the user is, and to be brief.</summary>
    public static string Prompt(string request, VoiceFront front)
    {
        var lines = new List<string> { $"[Voice command] {request}" };
        if (!front.IsSelf && front.App.Length > 0)
        {
            var window = front.Window.Length > 80 ? front.Window[..80] + "…" : front.Window;
            lines.Add($"The app in front is {front.App}" + (window.Length > 0 ? $", window “{window}”" : "") + ".");
        }
        lines.Add("The user said this aloud and is not reading along: act directly with your tools, do not ask for clarification unless the action cannot be undone, and answer in one short sentence in the user's language.");
        return string.Join("\n", lines);
    }

    public async Task<bool> AskAsync(string request, VoiceFront front, Action<VoiceAgentUpdate> update)
    {
        if (await OpenSessionAsync() is not { } id) return false;
        _sessionId = id;
        // A session waiting for an answer gets none from voice: what was said could be read as one.
        if (store.Session(id)?.State == LocalSessionState.Waiting)
        {
            show(id);
            update(new(VoiceAgentOutcome.NeedsAnswer, L.T("D1V needs your answer")));
            return true;
        }
        var after = store.TranscriptFor(id).LastSeq;
        store.Send(Prompt(request, front), id, LocalDelivery.Steer);
        _watch?.Cancel();
        _watch = new CancellationTokenSource();
        _ = WatchAsync(id, after, update, _watch.Token);
        return true;
    }

    private async Task WatchAsync(string id, long after, Action<VoiceAgentUpdate> update, CancellationToken cancel)
    {
        var started = false;
        var begun = DateTime.UtcNow;
        while (!cancel.IsCancellationRequested)
        {
            await Task.Delay(PollEvery);
            if (cancel.IsCancellationRequested) return;
            var state = store.Session(id)?.State;
            if (state == LocalSessionState.Running) started = true;
            if (state == LocalSessionState.Waiting)
            {
                // An approval or a question: that is answered in D1V.
                show(id);
                update(new(VoiceAgentOutcome.NeedsAnswer, L.T("D1V needs your answer")));
                return;
            }
            var items = store.TranscriptFor(id).Items;
            var recent = items.Where(i => i.Seq > after).ToList();
            // A turn that fails at once (no model for the folder) never shows as running.
            if (recent.Select(i => i.Kind).OfType<LocalTranscriptKind.Error>().LastOrDefault() is { } problem)
            {
                var noModel = problem.MessageText.Contains("no model", StringComparison.OrdinalIgnoreCase);
                // Without a model the session cannot answer: next time a new one starts in a folder that has one.
                if (noModel) settings.SessionId = "";
                update(new(VoiceAgentOutcome.Failed, noModel ? L.T("No model is set up for the agent. Open D1V and choose one.") : Preview(problem.MessageText)));
                return;
            }
            var finished = recent.Any(i => i.Kind is LocalTranscriptKind.TurnFinished && !i.IsFromSubagent);
            if (finished) started = true;
            if (!((started && state == LocalSessionState.Idle) || state is LocalSessionState.Interrupted or null || (!started && DateTime.UtcNow - begun > TimeSpan.FromSeconds(20))))
                continue;
            var answer = "";
            if (LocalTurnAnswer.EndSeqs(items).LastOrDefault(end => end is not null) is { } last)
                answer = LocalTurnAnswer.Spoken(LocalTurnAnswer.Text(last, items));
            var failed = state != LocalSessionState.Idle || !started;
            update(new(failed ? VoiceAgentOutcome.Failed : VoiceAgentOutcome.Done, answer.Length > 0 ? Preview(answer) : L.T(failed ? "Stopped" : "Done")));
            return;
        }
    }

    private static string Preview(string text) => text.Length > 160 ? text[..160] + "…" : text;
}
