namespace D1V.Core.Voice;

// Port of apple/D1V/Core/Voice. Key chords are written for Windows (ctrl, alt, shift, win).

public enum VoiceDirection { Up, Down, Left, Right }

public enum VoiceVolumeKind { Up, Down, Mute, Unmute, Set }

public enum VoiceMediaKind { PlayPause, Next, Previous }

/// <summary>An app voice control can open: what the index knows about it.</summary>
/// <param name="Id">AppUserModelID of a packaged app, else the executable or shortcut name.</param>
/// <param name="Path">What the shell is asked to open: a shortcut file or <c>shell:AppsFolder\…</c>.</param>
public sealed record VoiceApp(string Name, string Id, string Path);

/// <summary>One thing voice control does on this PC without asking a model.</summary>
public abstract record VoiceStep
{
    public sealed record OpenApp(VoiceApp App) : VoiceStep;
    public sealed record QuitApp(VoiceApp App) : VoiceStep;
    public sealed record OpenUrl(string Url) : VoiceStep;
    /// <summary>A key chord ("ctrl+shift+t") with the name shown in the HUD.</summary>
    public sealed record Key(string Chord, string Name) : VoiceStep;
    /// <summary><see cref="Amount"/> is in lines.</summary>
    public sealed record Scroll(VoiceDirection Direction, int Amount) : VoiceStep;
    public sealed record Type(string Text) : VoiceStep;
    /// <summary>Presses the control with this label in the window in front.</summary>
    public sealed record Click(string Label) : VoiceStep;
    public sealed record Volume(VoiceVolumeKind Kind, int Value = 0) : VoiceStep;
    public sealed record Media(VoiceMediaKind Kind) : VoiceStep;
    public sealed record Brightness(bool Up) : VoiceStep;
    public sealed record Minimize : VoiceStep;
    public sealed record LockScreen : VoiceStep;
    /// <summary>Stops the agent a previous voice command started.</summary>
    public sealed record StopAgent : VoiceStep;
}

/// <summary>What a spoken sentence turns into.</summary>
public abstract record VoiceIntent
{
    /// <summary>Recognized exactly: run these now, no model.</summary>
    public sealed record Local(IReadOnlyList<VoiceStep> Steps) : VoiceIntent;
    /// <summary>Not a known command: hand the sentence to the agent.</summary>
    public sealed record Agent(string Request) : VoiceIntent;
    /// <summary>Nothing was said.</summary>
    public sealed record Empty : VoiceIntent;
}

/// <summary>What the router may look at besides the words.</summary>
public sealed record VoiceContext
{
    /// <summary>Whether a voice agent is running (so "stop" means something).</summary>
    public bool AgentRunning { get; init; }
    /// <summary>Finds an installed app by its spoken name.</summary>
    public Func<string, VoiceApp?> App { get; init; } = _ => null;
}
