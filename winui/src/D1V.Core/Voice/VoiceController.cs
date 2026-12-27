using D1V.Core.Localization;

namespace D1V.Core.Voice;

/// <summary>How the last sentence went, for Settings.</summary>
public sealed record VoiceReport(string Transcript, string Outcome, bool Failed);

/// <summary>
/// Hold the talk key, say what you want, let go: voice control of the PC (VoiceControlCenter.swift).
///
/// The path of a sentence, fastest first:
/// 1. Speech is recognized on this PC while the key is held.
/// 2. <see cref="VoiceCommandRouter"/> recognizes commands exactly and the executor runs them at once.
/// 3. Only what is not a command goes to an agent session.
///
/// Things that cannot be undone wait for a tap of the talk key; permission requests are never
/// answered; pressing Esc twice stops the agent. Lives on the UI thread.
/// </summary>
public sealed class VoiceController(VoiceSettings settings, IVoiceSpeech speech, IVoiceExecutor executor, IVoiceHud hud, IVoiceAgent agent)
{
    // Timings, shortened by the tests.
    public TimeSpan ShowDelay { get; set; } = TimeSpan.FromMilliseconds(280);
    public TimeSpan PollEvery { get; set; } = TimeSpan.FromMilliseconds(60);
    public TimeSpan SettleCommand { get; set; } = TimeSpan.FromMilliseconds(450);
    public TimeSpan SettleSentence { get; set; } = TimeSpan.FromMilliseconds(1000);
    public TimeSpan BetweenSentences { get; set; } = TimeSpan.FromMilliseconds(900);
    public TimeSpan ConfirmFor { get; set; } = TimeSpan.FromSeconds(6);
    public TimeSpan StepPause { get; set; } = TimeSpan.FromMilliseconds(160);

    /// <summary>Windows' recognizers report a real confidence in every language: below this it was noise.</summary>
    private const double NoiseFloor = 0.2;

    /// <summary>The installed apps; the platform rebuilds it.</summary>
    public VoiceAppIndex Apps { get; set; } = new();
    public VoiceApp? DefaultBrowser { get; set; }
    public string SystemLanguage { get; set; } = "en-US";
    public VoiceHistory? History { get; set; }

    public VoiceReport? LastReport { get; private set; }
    public event Action? Reported;
    /// <summary>The pill was closed while the key was held: the key reader drops the hold.</summary>
    public event Action? HoldCancelled;

    /// <summary>Whether the microphone is open.</summary>
    public bool IsListening => _listening is not null;
    public bool IsContinuous => _continuous is not null;
    public bool IsConfirming => _pending is not null;

    private IVoiceListening? _listening;
    private VoiceMode _mode;
    private VoiceContext _context = new();
    private readonly VoiceCaption _caption = new();
    private CancellationTokenSource? _show;
    private CancellationTokenSource? _continuous;
    private Pending? _pending;
    private bool _unsure;
    private bool _working;
    private VoiceHudMode _hudMode = VoiceHudMode.Control;

    private sealed record Pending(IReadOnlyList<VoiceStep> Steps, string Transcript, CancellationTokenSource Expires);

    private static string TalkKey(VoiceHotkey key) => key == VoiceHotkey.RightAlt ? L.T("Right Alt") : L.T("Right Ctrl");

    private VoiceContext Context()
    {
        var index = Apps;
        var browser = DefaultBrowser;
        return new VoiceContext
        {
            AgentRunning = agent.IsRunning,
            App = spoken => VoiceText.Normal(spoken) is "浏览器" or "默认浏览器" or "browser" or "webbrowser" or "defaultbrowser" && browser is not null
                ? browser : index.Find(spoken),
        };
    }

    private IReadOnlyList<string> Hints() => VoiceCommandRouter.PhraseNames
        .Concat(Apps.DisplayNames.SelectMany(n => new[] { "open " + n, "打开" + n }))
        .Concat(VoiceSites.Names.SelectMany(n => new[] { "open " + n, "打开" + n }))
        .Distinct().ToList();

    // MARK: The key

    public Task HandleAsync(VoiceKeyOutput output)
    {
        if (!settings.Enabled) return Task.CompletedTask;
        switch (output.Kind)
        {
            case VoiceKeyKind.Begin when !IsContinuous:
                _mode = output.Mode;
                _hudMode = _mode == VoiceMode.Dictation ? VoiceHudMode.Dictation : VoiceHudMode.Control;
                Begin();
                break;
            case VoiceKeyKind.Cancel when !IsContinuous:
                CancelListening();
                break;
            case VoiceKeyKind.Tap:
                if (!IsContinuous) CancelListening();
                return ConfirmPendingAsync();
            case VoiceKeyKind.TripleTap:
                if (IsContinuous) StopContinuous();
                else
                {
                    CancelListening();
                    return StartContinuousAsync();
                }
                break;
            case VoiceKeyKind.End when !IsContinuous:
                return EndAsync();
        }
        return Task.CompletedTask;
    }

    public void Escape()
    {
        if (IsContinuous) StopContinuous();
    }

    public void DoubleEscape() => StopAgent(announce: true);

    /// <summary>The close button on the pill: stop listening, drop the question, or stop the agent.</summary>
    public void ClosePill()
    {
        if (IsContinuous) StopContinuous();
        else if (IsListening)
        {
            HoldCancelled?.Invoke();
            CancelListening();
        }
        else if (_pending is not null) DropPending();
        else if (_working) StopAgent(announce: false);
        hud.Hide();
    }

    /// <summary>Voice control was turned off (or the app quits): the microphone closes now.</summary>
    public void TurnOff()
    {
        StopContinuous(quietly: true);
        CancelListening();
        DropPending();
        hud.Hide();
    }

    // MARK: Listening

    /// <summary>The languages to listen in, or null after saying on screen why there are none.</summary>
    private IReadOnlyList<string>? Available()
    {
        var availability = speech.Check(settings.Languages(SystemLanguage));
        if (availability.Problem == VoiceProblem.None && availability.Languages.Count > 0) return availability.Languages;
        ShowProblem(availability.Problem == VoiceProblem.None ? VoiceProblem.NoRecognizer : availability.Problem, availability.Missing);
        return null;
    }

    /// <summary>What is wrong and which Windows settings page fixes it.</summary>
    public static (string Message, string SettingsUri) Describe(VoiceProblem problem, IReadOnlyList<string> missing) => problem switch
    {
        VoiceProblem.NoRecognizer => (L.T("Windows speech recognition isn’t installed for {0}. Add the language with speech in Windows settings.",
            missing.Count == 0 ? "en-US" : string.Join(", ", missing)), "ms-settings:speech"),
        VoiceProblem.MicrophoneDenied => (L.T("Allow desktop apps to use the microphone in Windows settings."), "ms-settings:privacy-microphone"),
        VoiceProblem.NoMicrophone => (L.T("No microphone was found."), "ms-settings:sound"),
        _ => (L.T("Could not start listening"), "ms-settings:speech"),
    };

    private void ShowProblem(VoiceProblem problem, IReadOnlyList<string> missing)
    {
        var (message, uri) = Describe(problem, missing);
        Note("problem", problem.ToString(), message);
        hud.Show(new VoiceHudState(VoiceHudPhase.Failed, _hudMode) { Message = message, SettingsUri = uri, HideAfter = TimeSpan.FromSeconds(8) });
    }

    private bool Open(IReadOnlyList<string> languages)
    {
        _context = Context();
        _caption.Reset();
        try
        {
            _listening = speech.Listen(new VoiceListenRequest(languages, Hints(), _mode == VoiceMode.Dictation));
        }
        catch (VoiceSpeechException e)
        {
            ShowProblem(e.Problem, []);
            return false;
        }
        _listening.Heard += OnHeard;
        _listening.Level += hud.Level;
        return true;
    }

    private void OnHeard(IReadOnlyList<VoiceHeard> heard)
    {
        var context = _context;
        var pick = VoiceLanguageChoice.Pick(heard, text => VoiceCommandRouter.Route(text, context) is VoiceIntent.Local);
        if (pick is null) return;
        _caption.Feed(pick.Text);
        hud.Update(_caption.Settled, _caption.Draft);
    }

    private IVoiceListening? Take()
    {
        var listening = _listening;
        if (listening is null) return null;
        _listening = null;
        listening.Heard -= OnHeard;
        listening.Level -= hud.Level;
        return listening;
    }

    private void Begin()
    {
        CancelListening();
        if (Available() is not { } languages || !Open(languages)) return;
        // The pill appears once the press is clearly a hold, so a tap never flashes it.
        _show?.Cancel();
        _show = new CancellationTokenSource();
        _ = ShowListeningAsync(_show.Token);
    }

    private async Task ShowListeningAsync(CancellationToken cancel)
    {
        try { await Task.Delay(ShowDelay, cancel); }
        catch (OperationCanceledException) { return; }
        if (cancel.IsCancellationRequested || !IsListening) return;
        DropPending();
        ShowListening();
    }

    private void ShowListening()
    {
        hud.Show(new VoiceHudState(VoiceHudPhase.Listening, _hudMode)
        {
            Message = _hudMode switch
            {
                VoiceHudMode.Dictation => L.T("Speak to type"),
                VoiceHudMode.Control => L.T("Say a command"),
                _ => L.T("Listening"),
            },
            Hint = _hudMode == VoiceHudMode.Continuous ? L.T("{0} ×3 to stop", TalkKey(settings.Hotkey)) : "",
        });
        if (_caption.Text.Length > 0) hud.Update(_caption.Settled, _caption.Draft);
    }

    private void CancelListening()
    {
        _show?.Cancel();
        if (Take() is not { } listening) return;
        listening.Dispose();
        hud.Hide();
    }

    private async Task<IReadOnlyList<VoiceHeard>> FinishListeningAsync()
    {
        if (Take() is not { } listening) return [];
        try { return await listening.FinishAsync(); }
        finally { listening.Dispose(); }
    }

    private async Task EndAsync()
    {
        _show?.Cancel();
        if (!IsListening) return;
        if (_mode == VoiceMode.Dictation) await FinishDictationAsync();
        else await FinishCommandAsync(continuous: false);
    }

    private void NoteHeard(IReadOnlyList<VoiceHeard> heard, VoiceHeard? picked) =>
        Note("heard", _mode.ToString(), string.Join(" | ", heard.Select(h => $"{h.Language} “{h.Text}” {h.Confidence:0.00}")), picked?.Language ?? "-");

    private void Note(string kind, params string[] fields)
    {
        if (History is not { } history) return;
        var line = VoiceHistory.Line(DateTimeOffset.Now, "mic", kind, fields);
        _ = Task.Run(() => history.Add(line));
    }

    // MARK: Dictation

    private async Task FinishDictationAsync()
    {
        var heard = await FinishListeningAsync();
        var picked = VoiceLanguageChoice.PickDictation(heard);
        NoteHeard(heard, picked);
        _unsure = false;
        // A line break would press Enter, and Enter sends and approves things.
        var text = (picked?.Text ?? "").Replace("\r", " ").Replace('\n', ' ').Trim();
        if (text.Length == 0)
        {
            Fail("", L.T("Didn’t catch that"));
            return;
        }
        var front = await executor.FrontAsync();
        if (VoiceSafety.Refusal(new VoiceStep.Type(text), front) is { } refusal && refusal != VoiceSafety.SelfReason)
        {
            Fail(text, L.T(refusal));
            return;
        }
        try
        {
            if ((front.IsSelf && !front.FocusIsText) || !await executor.InsertAsync(text))
            {
                executor.CopyText(text);
                Fail(text, L.T("Copied. Press Ctrl+V to paste."));
                return;
            }
            Report(text, L.T("Pasted"));
        }
        catch (VoiceFailure e)
        {
            Fail(text, e.Message);
        }
    }

    // MARK: Commands

    private bool IsCommand(string text) => VoiceCommandRouter.Route(text, _context) is VoiceIntent.Local;

    private async Task FinishCommandAsync(bool continuous)
    {
        var heard = await FinishListeningAsync();
        var picked = VoiceLanguageChoice.Pick(heard, IsCommand);
        NoteHeard(heard, picked);
        var transcript = picked?.Text ?? "";
        // A spoken yes or no to what is waiting.
        if (_pending is not null && VoiceCommandRouter.Answer(transcript) is { } yes)
        {
            if (yes) await ConfirmPendingAsync();
            else
            {
                DropPending();
                hud.Show(new VoiceHudState(VoiceHudPhase.Done, _hudMode) { Message = L.T("Cancelled"), HideAfter = TimeSpan.FromSeconds(1.2) });
            }
            return;
        }
        if (continuous && VoiceCommandRouter.IsStopListening(transcript))
        {
            StopContinuous();
            return;
        }
        _unsure = picked is not null && VoiceLanguageChoice.IsUnsure(picked);
        var confidence = picked?.Confidence ?? 0;
        var noise = picked is not null && (VoiceLanguageChoice.IsTooDoubtfulToRun(picked) || confidence is > 0 and < NoiseFloor);
        if (!noise && await ScheduleAsync(transcript)) return;
        switch (VoiceCommandRouter.Route(transcript, _context))
        {
            case VoiceIntent.Empty:
                if (!continuous) Fail("", L.T("Didn’t catch that"));
                break;
            case VoiceIntent.Local local:
                if (noise) Fail(transcript, L.T("Didn’t catch that"));
                else await RunAsync(local.Steps, transcript, confirmed: false);
                break;
            case VoiceIntent.Agent request:
                // Words the recognizer itself doubts are noise or a misheard command: a model would
                // only guess. Hands-free mode hears the room too, so it asks for more certainty.
                if (confidence > 0 && confidence < (continuous ? 0.6 : 0.3)) Fail(request.Request, L.T("Didn’t catch that"));
                else await AskAsync(request.Request);
                break;
        }
    }

    /// <summary>Runs a scheduled task by name, or opens the form for a new one. False for anything else.</summary>
    private async Task<bool> ScheduleAsync(string transcript)
    {
        switch (VoiceScheduleCommand.Match(transcript, agent.Schedules))
        {
            case VoiceScheduleCommand.Run run:
                if (await agent.RunScheduleAsync(run.Id))
                {
                    var line = L.T("Started “{0}”", run.Name);
                    Report(transcript, line);
                    hud.Show(new VoiceHudState(VoiceHudPhase.Done, _hudMode) { Transcript = transcript, Message = line, HideAfter = TimeSpan.FromSeconds(1.8) });
                }
                else Fail(transcript, L.T("Could not start “{0}”", run.Name));
                return true;
            case VoiceScheduleCommand.Draft draft:
                agent.DraftSchedule(draft.Rule, draft.Prompt);
                hud.Show(new VoiceHudState(VoiceHudPhase.Done, _hudMode) { Transcript = transcript, Message = L.T("Choose its permissions, then save"), HideAfter = TimeSpan.FromSeconds(2.4) });
                return true;
            default:
                return false;
        }
    }

    // MARK: Hands-free

    /// <summary>Listens until turned off: each sentence is a command, run when the speaker pauses.</summary>
    private Task StartContinuousAsync()
    {
        if (IsContinuous) return Task.CompletedTask;
        DropPending();
        _mode = VoiceMode.Control;
        _hudMode = VoiceHudMode.Continuous;
        if (Available() is not { } languages)
        {
            _hudMode = VoiceHudMode.Control;
            return Task.CompletedTask;
        }
        _continuous = new CancellationTokenSource();
        return ContinuousLoopAsync(languages, _continuous.Token);
    }

    public void StopContinuous(bool quietly = false)
    {
        if (_continuous is not { } running) return;
        _continuous = null;
        running.Cancel();
        CancelListening();
        _hudMode = VoiceHudMode.Control;
        if (quietly) hud.Hide();
        else hud.Show(new VoiceHudState(VoiceHudPhase.Done, _hudMode) { Message = L.T("Voice control is off"), HideAfter = TimeSpan.FromSeconds(1.5) });
    }

    private async Task ContinuousLoopAsync(IReadOnlyList<string> languages, CancellationToken cancel)
    {
        var quietSince = DateTime.UtcNow;
        while (!cancel.IsCancellationRequested)
        {
            if (!Open(languages))
            {
                _continuous = null;
                _hudMode = VoiceHudMode.Control;
                return;
            }
            // A question that waits for "confirm" stays on screen.
            if (_pending is null) ShowListening();
            // The sentence ends when the words stop changing: sooner when they already are a command.
            var words = "";
            var changed = DateTime.UtcNow;
            var opened = changed;
            while (!cancel.IsCancellationRequested && _listening is { } listening)
            {
                await Task.Delay(PollEvery);
                var now = DateTime.UtcNow;
                var text = VoiceLanguageChoice.Pick(listening.Current, IsCommand)?.Text ?? "";
                if (text != words) (words, changed) = (text, now);
                if (words.Length > 0)
                {
                    var complete = IsCommand(words) || (_pending is not null && VoiceCommandRouter.Answer(words) is not null);
                    if (now - changed > (complete ? SettleCommand : SettleSentence)) break;
                }
                else if (listening.HasEnded || now - opened > TimeSpan.FromSeconds(45)) break;
            }
            if (cancel.IsCancellationRequested) return;
            if (words.Length == 0)
            {
                Take()?.Dispose();
                if (DateTime.UtcNow - quietSince > TimeSpan.FromMinutes(10))
                {
                    StopContinuous(quietly: true);
                    hud.Show(new VoiceHudState(VoiceHudPhase.Done, _hudMode) { Message = L.T("Voice control turned off after ten quiet minutes"), HideAfter = TimeSpan.FromSeconds(3) });
                    return;
                }
                await Task.Delay(PollEvery);
                continue;
            }
            quietSince = DateTime.UtcNow;
            await FinishCommandAsync(continuous: true);
            if (cancel.IsCancellationRequested) return;
            // Leave the result up for a moment before listening again.
            await Task.Delay(_pending is null ? BetweenSentences : PollEvery);
        }
    }

    // MARK: Local commands

    private async Task RunAsync(IReadOnlyList<VoiceStep> steps, string transcript, bool confirmed)
    {
        var last = "";
        try
        {
            for (var offset = 0; offset < steps.Count; offset++)
            {
                var step = steps[offset];
                var approved = confirmed && offset == 0;
                var front = await executor.FrontAsync();
                if (VoiceSafety.Refusal(step, front) is { } refusal)
                {
                    Fail(transcript, L.T(refusal));
                    return;
                }
                var rest = steps.Skip(offset).ToList();
                if (step is VoiceStep.Click click)
                {
                    var control = await executor.FindControlAsync(VoiceCommandRouter.ClickNames(click.Label));
                    if (control is null)
                    {
                        // The window does not name it; an agent that can look may still find it.
                        if (settings.HandsToAgent) await AskAsync(transcript);
                        else Fail(transcript, L.T("No “{0}” in this window", click.Label));
                        return;
                    }
                    // "click all" finds "Allow": what was found is judged, not only what was said.
                    if (VoiceSafety.IsApproval(control.Name))
                    {
                        Fail(transcript, L.T(VoiceSafety.ApprovalReason));
                        return;
                    }
                    if (!approved && (VoiceSafety.IsDestructive(click.Label) || VoiceSafety.IsDestructive(control.Name)))
                    {
                        Hold(rest, transcript, L.T("Click “{0}”?", control.Name));
                        return;
                    }
                    last = await executor.PressAsync(control);
                }
                else if (!approved && VoiceSafety.Confirmation(step) is { } subject)
                {
                    Hold(rest, transcript, step is VoiceStep.QuitApp ? L.T("Quit {0}?", subject) : L.T("{0}?", L.T(subject)));
                    return;
                }
                else if (!approved && step is VoiceStep.Key key && VoiceSafety.Activates(key.Chord) && VoiceSafety.IsDestructive(front.Focused))
                {
                    Hold(rest, transcript, L.T("Click “{0}”?", front.Focused));
                    return;
                }
                else if (step is VoiceStep.StopAgent)
                {
                    StopAgent(announce: false);
                    last = L.T("Stopped");
                }
                else last = await executor.RunAsync(step);
                // Nobody can see the microphone indicator behind the lock screen.
                if (step is VoiceStep.LockScreen) StopContinuous(quietly: true);
                if (offset < steps.Count - 1) await Task.Delay(step is VoiceStep.OpenApp or VoiceStep.OpenUrl ? StepPause * 3 : StepPause);
            }
        }
        catch (VoiceFailure e)
        {
            Fail(transcript, e.Message);
            return;
        }
        Report(transcript, last);
    }

    private void Hold(IReadOnlyList<VoiceStep> steps, string transcript, string question)
    {
        DropPending();
        var expires = new CancellationTokenSource();
        _pending = new Pending(steps, transcript, expires);
        hud.Show(new VoiceHudState(VoiceHudPhase.Confirm, _hudMode)
        {
            Transcript = transcript,
            Message = question,
            Hint = IsContinuous ? L.T("say “confirm” or tap {0}", TalkKey(settings.Hotkey)) : L.T("tap {0} to confirm", TalkKey(settings.Hotkey)),
        });
        _ = ExpireAsync(expires.Token);
    }

    private async Task ExpireAsync(CancellationToken cancel)
    {
        try { await Task.Delay(IsContinuous ? ConfirmFor * 1.6 : ConfirmFor, cancel); }
        catch (OperationCanceledException) { return; }
        if (cancel.IsCancellationRequested || _pending is null) return;
        _pending = null;
        if (IsContinuous) ShowListening();
        else hud.Hide();
    }

    private void DropPending()
    {
        _pending?.Expires.Cancel();
        _pending = null;
    }

    private Task ConfirmPendingAsync()
    {
        if (_pending is not { } held) return Task.CompletedTask;
        DropPending();
        if (!IsContinuous) hud.Hide();
        return RunAsync(held.Steps, held.Transcript, confirmed: true);
    }

    private void Report(string transcript, string outcome, bool failed = false)
    {
        LastReport = new VoiceReport(transcript, outcome, failed);
        Note("result", outcome, failed ? "failed" : "ok", transcript);
        Reported?.Invoke();
        // Done is done: the PC shows the result itself, so the pill just leaves. It stays to say what
        // went wrong, or what was done when the words were heard with a doubt.
        if (failed) hud.Show(new VoiceHudState(VoiceHudPhase.Failed, _hudMode) { Transcript = transcript, Message = outcome, HideAfter = TimeSpan.FromSeconds(2.6) });
        else if (_unsure) hud.Show(new VoiceHudState(VoiceHudPhase.Done, _hudMode) { Transcript = transcript, Message = outcome, HideAfter = TimeSpan.FromSeconds(1.4) });
        else if (!IsContinuous) hud.Hide();
    }

    private void Fail(string transcript, string outcome) => Report(transcript, outcome, failed: true);

    // MARK: The agent

    private async Task AskAsync(string request)
    {
        if (!settings.HandsToAgent || !VoiceCommandRouter.IsRequest(request))
        {
            Fail(request, L.T("Not a command I know"));
            return;
        }
        _working = true;
        hud.Show(new VoiceHudState(VoiceHudPhase.Working, _hudMode) { Transcript = request, Message = request, Hint = L.T("Esc Esc to stop") });
        var handed = await agent.AskAsync(request, await executor.FrontAsync(), update =>
        {
            _working = false;
            var phase = update.Outcome switch { VoiceAgentOutcome.Done => VoiceHudPhase.Done, VoiceAgentOutcome.NeedsAnswer => VoiceHudPhase.Confirm, _ => VoiceHudPhase.Failed };
            // The pill must not cover the mic indicator of a sentence being heard.
            // Hands-free the microphone is almost always open: the answer is shown and stays up.
            if (IsListening && !IsContinuous) return;
            hud.Show(new VoiceHudState(phase, _hudMode)
            {
                Transcript = request, Message = update.Message,
                HideAfter = IsContinuous ? null : TimeSpan.FromSeconds(update.Outcome == VoiceAgentOutcome.NeedsAnswer || update.Message.Length > 40 ? 6 : 3),
            });
        });
        if (!handed)
        {
            _working = false;
            Fail(request, L.T("Could not start a session"));
            return;
        }
        LastReport = new VoiceReport(request, L.T("Handed to the agent"), false);
        Reported?.Invoke();
    }

    private void StopAgent(bool announce)
    {
        _working = false;
        if (!agent.IsRunning) return;
        agent.Stop();
        if (announce) hud.Show(new VoiceHudState(VoiceHudPhase.Failed, _hudMode) { Message = L.T("Stopped"), HideAfter = TimeSpan.FromSeconds(1.2) });
    }

    /// <summary>Runs a sentence as if it had just been said (tests and "Try a command").</summary>
    public async Task PerformAsync(string sentence)
    {
        _context = Context();
        _unsure = false;
        switch (VoiceCommandRouter.Route(sentence, _context))
        {
            case VoiceIntent.Local local: await RunAsync(local.Steps, sentence, confirmed: false); break;
            case VoiceIntent.Agent request: await AskAsync(request.Request); break;
        }
    }
}
