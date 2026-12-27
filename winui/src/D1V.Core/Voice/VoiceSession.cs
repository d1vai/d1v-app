using D1V.Core.Protocol;

namespace D1V.Core.Voice;

/// <summary>
/// The one session that voice requests go to: kept across restarts, shown on its own sidebar row
/// instead of under a project.
/// </summary>
public static class VoiceSession
{
    public const string StorageKey = "local.voice.sessionId";

    /// <summary>Titles voice sessions are given (English and Chinese), to find one that was not remembered.</summary>
    public static readonly IReadOnlySet<string> Titles = new HashSet<string>(StringComparer.Ordinal) { "Voice Control", "语音控制" };

    /// <summary>
    /// The voice session: the remembered one while it lives, else the latest older voice session,
    /// else none. "" means the remembered one could not answer: start a new one.
    /// </summary>
    public static LocalSessionInfo? Current(IReadOnlyList<LocalSessionInfo> sessions, string? storedId)
    {
        if (storedId == "") return null;
        if (storedId is not null && sessions.FirstOrDefault(s => s.Id == storedId) is { State: not LocalSessionState.Archived } session) return session;
        return sessions.Where(s => s.ParentId is null && s.State != LocalSessionState.Archived && Titles.Contains(s.Title)).MaxBy(s => s.UpdatedAt);
    }

    /// <summary>Sessions listed under their projects: all but voice sessions and the sessions they started.</summary>
    public static IReadOnlyList<LocalSessionInfo> Listed(IReadOnlyList<LocalSessionInfo> sessions, string? storedId)
    {
        var voice = sessions.Where(s => s.Id == storedId || (s.ParentId is null && Titles.Contains(s.Title))).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        if (voice.Count == 0) return sessions;
        var parents = sessions.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First().ParentId, StringComparer.Ordinal);
        bool UnderVoice(string id)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (string? next = id; next is not null && seen.Add(next); next = parents.GetValueOrDefault(next))
                if (voice.Contains(next)) return true;
            return false;
        }
        return sessions.Where(s => !UnderVoice(s.Id)).ToList();
    }
}
