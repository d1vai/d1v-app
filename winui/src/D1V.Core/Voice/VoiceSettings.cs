using D1V.Core.Workbench;

namespace D1V.Core.Voice;

/// <summary>Voice control's choices, in the workbench settings. Off until the user turns it on.</summary>
public sealed class VoiceSettings(ISettingsStore store)
{
    public const string EnabledKey = "local.voice.enabled";
    public const string HotkeyKey = "local.voice.hotkey";
    public const string LanguageKey = "local.voice.language";
    public const string AgentKey = "local.voice.agent";

    public static readonly IReadOnlyList<string> SupportedLanguages = ["en-US", "zh-CN"];

    public event Action? Changed;

    public bool Enabled { get => store.GetBool(EnabledKey); set { store.SetBool(EnabledKey, value); Changed?.Invoke(); } }

    public VoiceHotkey Hotkey
    {
        get => Enum.TryParse<VoiceHotkey>(store.Get(HotkeyKey), out var key) && Enum.IsDefined(key) ? key : VoiceHotkey.RightCtrl;
        set { store.Set(HotkeyKey, value.ToString()); Changed?.Invoke(); }
    }

    /// <summary>"auto", or one of <see cref="SupportedLanguages"/>.</summary>
    public string Language
    {
        get => store.Get(LanguageKey) is { } value && SupportedLanguages.Contains(value) ? value : "auto";
        set { store.Set(LanguageKey, value); Changed?.Invoke(); }
    }

    /// <summary>Whether what is not a command goes to an agent session.</summary>
    public bool HandsToAgent
    {
        get => store.Get(AgentKey) is null || store.GetBool(AgentKey);
        set { store.SetBool(AgentKey, value); Changed?.Invoke(); }
    }

    public string? SessionId { get => store.Get(VoiceSession.StorageKey); set => store.Set(VoiceSession.StorageKey, value); }

    /// <summary>The languages to listen in, the system's own first.</summary>
    public IReadOnlyList<string> Languages(string systemLanguage)
    {
        if (Language != "auto") return [Language];
        return systemLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? ["zh-CN", "en-US"] : ["en-US", "zh-CN"];
    }
}
