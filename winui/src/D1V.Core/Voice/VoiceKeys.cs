namespace D1V.Core.Voice;

/// <summary>The key held to talk (the Mac's fn / right ⌥ / right ⌘).</summary>
public enum VoiceHotkey { RightCtrl, RightAlt }

/// <summary>What a press of the talk key is for.</summary>
public enum VoiceMode
{
    /// <summary>Hold: the words are typed where the cursor is.</summary>
    Dictation,
    /// <summary>Tap, then hold within a second: the words are a command for the PC.</summary>
    Control,
}

public enum VoiceKeyKind { None, Begin, End, Cancel, Tap, TripleTap }

public readonly record struct VoiceKeyOutput(VoiceKeyKind Kind, VoiceMode Mode = VoiceMode.Dictation)
{
    public static implicit operator VoiceKeyOutput(VoiceKeyKind kind) => new(kind);
}

/// <summary>
/// Reads the talk key:
/// - hold it: dictation, until it is let go;
/// - tap it, then hold it within <see cref="ArmWindow"/>: a voice command;
/// - tap it three times quickly: hands-free voice control on (or off);
/// - a single tap also confirms what is waiting for a yes.
///
/// A press starts listening at once (Begin), since only its end tells a tap from a hold; a tap
/// then cancels what it began. Times are in seconds.
/// </summary>
public sealed class VoiceHoldRecognizer
{
    public double MinimumHold { get; set; } = 0.28;
    public double MaximumHold { get; set; } = 120;
    /// <summary>A hold this soon after a tap is a command.</summary>
    public double ArmWindow { get; set; } = 1.0;
    /// <summary>Taps this close together count as one run.</summary>
    public double TapGap { get; set; } = 0.5;

    private double? _downAt;
    private bool _cancelled;
    private double? _lastTapUp;
    private int _taps;

    public bool IsHeld => _downAt is not null && !_cancelled;

    public VoiceKeyOutput Hotkey(bool down, double time)
    {
        if (down)
        {
            if (_downAt is not null) return VoiceKeyKind.None;
            _downAt = time;
            _cancelled = false;
            var armed = _lastTapUp is { } last && time - last <= ArmWindow;
            return new(VoiceKeyKind.Begin, armed ? VoiceMode.Control : VoiceMode.Dictation);
        }
        if (_downAt is not { } start) return VoiceKeyKind.None;
        _downAt = null;
        if (_cancelled) return VoiceKeyKind.None;
        if (time - start >= MinimumHold)
        {
            _lastTapUp = null;
            _taps = 0;
            return VoiceKeyKind.End;
        }
        var continues = _lastTapUp is { } tap && start - tap <= TapGap;
        _taps = continues ? _taps + 1 : 1;
        _lastTapUp = time;
        if (_taps < 3) return VoiceKeyKind.Tap;
        _taps = 0;
        _lastTapUp = null;
        return VoiceKeyKind.TripleTap;
    }

    /// <summary>Another key went down.</summary>
    public VoiceKeyOutput OtherKey()
    {
        _lastTapUp = null;
        _taps = 0;
        if (_downAt is null || _cancelled) return VoiceKeyKind.None;
        _cancelled = true;
        return VoiceKeyKind.Cancel;
    }

    /// <summary>Called now and then while held: a stuck key ends.</summary>
    public VoiceKeyOutput Tick(double time)
    {
        if (_downAt is not { } start || _cancelled || time - start <= MaximumHold) return VoiceKeyKind.None;
        _downAt = null;
        return VoiceKeyKind.End;
    }
}

/// <summary>Two presses of Escape close together stop the voice agent.</summary>
public sealed class VoiceDoubleEscape
{
    public double Window { get; set; } = 0.45;
    private double? _last;

    public bool Escape(double time)
    {
        if (_last is { } last && time - last <= Window)
        {
            _last = null;
            return true;
        }
        _last = time;
        return false;
    }
}
