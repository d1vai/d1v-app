namespace D1V.Core.Voice;

/// <summary>What one language's recognizer heard. Confidence is 0…1; 0 until one is reported.</summary>
public sealed record VoiceHeard(string Language, string Text, double Confidence);

/// <summary>Picks between the languages that listened to the same sentence, without asking a model.</summary>
public static class VoiceLanguageChoice
{
    /// <summary>From here up the first seconds of a dictation were English.</summary>
    public const double SpokenEnglish = 0.6;
    /// <summary>Below this a sentence may be another language's words bent into this one.</summary>
    public const double Doubtful = 0.4;

    private static bool IsEnglish(string language) => language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
    private static int Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>
    /// A single English word the recognizer hardly believes itself is not run; neither are several
    /// words it gives next to nothing for.
    /// </summary>
    public static bool IsTooDoubtfulToRun(VoiceHeard heard)
    {
        if (!IsEnglish(heard.Language) || heard.Confidence <= 0 || heard.Confidence >= Doubtful) return false;
        return heard.Confidence < 0.1 || Words(heard.Text) == 1;
    }

    /// <summary>Heard, but not clearly: the command runs and the pill says what was done.</summary>
    public static bool IsUnsure(VoiceHeard heard) => IsEnglish(heard.Language) && heard.Confidence < 0.8;

    /// <summary>Confidence, with "not reported yet" (0) in the middle.</summary>
    private static double Sureness(VoiceHeard heard) => heard.Confidence > 0 ? heard.Confidence : 0.5;

    /// <summary>Latin-script words from a recognizer that is not listening for English.</summary>
    private static bool IsForeignEnglish(VoiceHeard heard)
    {
        if (IsEnglish(heard.Language)) return false;
        var letters = heard.Text.Where(char.IsLetter).ToArray();
        return letters.Length > 0 && letters.All(char.IsAscii);
    }

    /// <summary>
    /// A sentence that is a known command wins (a recognizer of the wrong language produces words,
    /// but hardly ever a command); else the clearly more confident one; else the first.
    /// </summary>
    public static VoiceHeard? Pick(IReadOnlyList<VoiceHeard> heard, Func<string, bool> isCommand)
    {
        var said = heard.Where(h => !string.IsNullOrWhiteSpace(h.Text)).ToList();
        if (said.Count == 0) return null;
        var first = said[0];
        var commands = said.Where(h => isCommand(h.Text)).ToList();
        // English words are the English recognizer's to judge when it heard a command too.
        var native = commands.Where(h => !IsForeignEnglish(h)).ToList();
        if (commands.Count > 0) return (native.Count == 0 ? commands : native).MaxBy(Sureness);
        var best = said.MaxBy(h => h.Confidence)!;
        return best.Confidence > first.Confidence + 0.08 ? best : first;
    }

    /// <summary>
    /// Which language a dictation is in, from how the English recognizer heard it: clear English
    /// with several words is English; doubted words are another language bent into English.
    /// Null when there is nothing to go by.
    /// </summary>
    public static string? Spoken(VoiceHeard? english, IReadOnlyList<string> languages)
    {
        if (english is null || languages.FirstOrDefault(l => !IsEnglish(l)) is not { } other || !languages.Contains(english.Language)) return null;
        var words = Words(english.Text);
        if (words == 0 || english.Confidence <= 0) return null;
        return english.Confidence >= SpokenEnglish && words >= 2 ? english.Language : other;
    }

    /// <summary>The words of a dictation, from what every language heard.</summary>
    public static VoiceHeard? PickDictation(IReadOnlyList<VoiceHeard> heard)
    {
        var said = heard.Where(h => !string.IsNullOrWhiteSpace(h.Text)).ToList();
        if (said.Count < 2) return said.FirstOrDefault();
        var english = said.FirstOrDefault(h => IsEnglish(h.Language));
        var spoken = Spoken(english, said.Select(h => h.Language).ToList());
        return said.FirstOrDefault(h => h.Language == spoken) ?? Pick(said, _ => false);
    }
}

/// <summary>
/// Joins the sentences a recognizer reports one after another (it closes one at every pause) into
/// one dictation: a space between words written with spaces, a comma between two Chinese parts.
/// </summary>
public static class VoiceTranscript
{
    public static string Join(string kept, string next)
    {
        if (kept.Length == 0) return next;
        if (next.Length == 0) return kept;
        char last = kept[^1], first = next[0];
        static bool Han(char c) => c >= '\u4e00' && c <= '\u9fff';
        if (Han(last) && Han(first)) return kept + "，" + next;
        if (char.IsAscii(first) && char.IsLetterOrDigit(first) && char.IsAscii(last) && !char.IsWhiteSpace(last)) return kept + " " + next;
        return kept + next;
    }
}

/// <summary>
/// Splits what the recognizer has heard so far into the words it has stopped changing and the
/// words it may still revise, so the caption can show the second lighter.
/// </summary>
public sealed class VoiceCaption
{
    private string _previous = "";

    public string Settled { get; private set; } = "";
    public string Draft { get; private set; } = "";
    public string Text => Settled + Draft;

    public void Feed(string text)
    {
        var cut = 0;
        while (cut < _previous.Length && cut < text.Length && _previous[cut] == text[cut]) cut++;
        // Inside a word written with spaces, step back to its start: half a word is not settled.
        static bool Spaced(char c) => char.IsAscii(c) && (char.IsLetterOrDigit(c) || c == '\'');
        if (cut < text.Length)
            while (cut > 0 && Spaced(text[cut - 1]) && Spaced(text[cut])) cut--;
        Settled = text[..cut];
        Draft = text[cut..];
        _previous = text;
    }

    public void Reset() => Settled = Draft = _previous = "";
}
