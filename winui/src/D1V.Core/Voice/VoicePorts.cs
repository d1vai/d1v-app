using D1V.Core.Protocol;

namespace D1V.Core.Voice;

// What the voice controller needs from the PC. The Windows implementations are in
// D1V.Platform/Voice; the tests use fakes.

public enum VoiceProblem
{
    None,
    /// <summary>No on-device speech recognizer is installed for any wanted language.</summary>
    NoRecognizer,
    /// <summary>Windows' privacy settings keep the microphone from desktop apps.</summary>
    MicrophoneDenied,
    NoMicrophone,
    Failed,
}

/// <param name="Languages">The wanted languages that can be heard on this PC.</param>
/// <param name="Missing">The wanted languages with no recognizer installed.</param>
public sealed record VoiceAvailability(IReadOnlyList<string> Languages, IReadOnlyList<string> Missing, VoiceProblem Problem = VoiceProblem.None);

public sealed class VoiceSpeechException(VoiceProblem problem, string message = "") : Exception(message)
{
    public VoiceProblem Problem { get; } = problem;
}

public sealed record VoiceListenRequest(IReadOnlyList<string> Languages, IReadOnlyList<string> Hints, bool Dictation);

/// <summary>One stretch of listening: the microphone is open from its creation until it is finished or disposed.</summary>
public interface IVoiceListening : IDisposable
{
    /// <summary>What each language has heard so far; raised on the thread that started listening.</summary>
    event Action<IReadOnlyList<VoiceHeard>>? Heard;
    /// <summary>Input level, 0…1.</summary>
    event Action<double>? Level;
    IReadOnlyList<VoiceHeard> Current { get; }
    /// <summary>The recognizer closed by itself: nothing more will come.</summary>
    bool HasEnded { get; }
    /// <summary>Closes the microphone and waits for the recognizers to settle.</summary>
    Task<IReadOnlyList<VoiceHeard>> FinishAsync();
}

/// <summary>Speech recognition on this PC. No implementation may send audio anywhere.</summary>
public interface IVoiceSpeech
{
    VoiceAvailability Check(IReadOnlyList<string> languages);
    /// <summary>Opens the microphone; throws <see cref="VoiceSpeechException"/>.</summary>
    IVoiceListening Listen(VoiceListenRequest request);
}

/// <summary>A control found in the window in front.</summary>
public sealed record VoiceControlMatch(string Name, object Handle);

public sealed class VoiceFailure(string message) : Exception(message);

public interface IVoiceExecutor
{
    Task<VoiceFront> FrontAsync();
    /// <summary>Runs a step (not Click, StopAgent) and returns the line for the pill; throws <see cref="VoiceFailure"/>.</summary>
    Task<string> RunAsync(VoiceStep step);
    Task<VoiceControlMatch?> FindControlAsync(IReadOnlyList<string> names);
    Task<string> PressAsync(VoiceControlMatch control);
    /// <summary>Types <paramref name="text"/> where the cursor is, never pressing Enter; false when the window cannot be typed into.</summary>
    Task<bool> InsertAsync(string text);
    void CopyText(string text);
}

public enum VoiceHudPhase { Listening, Working, Done, Failed, Confirm }

public enum VoiceHudMode { Dictation, Control, Continuous }

public sealed record VoiceHudState(VoiceHudPhase Phase, VoiceHudMode Mode)
{
    public string Transcript { get; init; } = "";
    public string Message { get; init; } = "";
    /// <summary>A second, quieter line.</summary>
    public string Hint { get; init; } = "";
    /// <summary>A Windows settings page that fixes the problem shown.</summary>
    public string? SettingsUri { get; init; }
    public TimeSpan? HideAfter { get; init; }
    /// <summary>Whether it can be closed now (it shows a close button).</summary>
    public bool IsClosable => Phase is VoiceHudPhase.Listening or VoiceHudPhase.Working or VoiceHudPhase.Confirm || SettingsUri is not null;
}

/// <summary>The pill on the screen. It never takes the focus.</summary>
public interface IVoiceHud
{
    void Show(VoiceHudState state);
    void Update(string settled, string draft);
    void Level(double level);
    void Hide();
}

public enum VoiceAgentOutcome { Done, Failed, NeedsAnswer }

public sealed record VoiceAgentUpdate(VoiceAgentOutcome Outcome, string Message);

public interface IVoiceAgent
{
    bool IsRunning { get; }
    /// <summary>Hands a sentence to the voice session; <paramref name="update"/> is called when it ends or needs the user.</summary>
    Task<bool> AskAsync(string request, VoiceFront front, Action<VoiceAgentUpdate> update);
    void Stop();
    IReadOnlyList<(string Id, string Name)> Schedules { get; }
    Task<bool> RunScheduleAsync(string id);
    void DraftSchedule(LocalScheduleRule rule, string prompt);
}
