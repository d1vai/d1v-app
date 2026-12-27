using System.Text.Json;

namespace D1V.Core.Cloud.Chat;

public enum WorkspacePhase { Unknown, Starting, Ready, Syncing, Standby, Archived, Error, HoursExhausted }

/// <summary>From <c>GET /api/workspace/status</c> and <c>POST /api/workspace/discover</c>.</summary>
public sealed record WorkspaceState(string? Status = null, string? Ip = null, int? Port = null, string? ErrorCode = null,
    string? ErrorMessage = null, bool? WorkspaceReady = null)
{
    public const string HoursExhaustedCode = "workspace_hours_exhausted";

    public static WorkspaceState Read(JsonElement e) => new(e.At("status").Scalar(), e.At("ip").Scalar(), e.At("port").Int(),
        e.At("error_code").Scalar(), e.At("error_message").Scalar(), e.At("workspace_ready").Flag());

    public bool IsReady => (!string.IsNullOrEmpty(Ip) && Port > 0) || WorkspaceReady == true;

    public WorkspacePhase Phase
    {
        get
        {
            if (ErrorCode == HoursExhaustedCode) return WorkspacePhase.HoursExhausted;
            if (IsReady) return WorkspacePhase.Ready;
            var raw = (Status ?? "").Trim().ToUpperInvariant();
            if (raw is "ACTIVE" or "READY" or "RUNNING") return WorkspacePhase.Ready;
            if (raw == "SYNCING") return WorkspacePhase.Syncing;
            if (raw == "STANDBY") return WorkspacePhase.Standby;
            if (raw == "ARCHIVED") return WorkspacePhase.Archived;
            if (raw.Contains("PENDING") || raw.Contains("START") || raw.Contains("CREAT") || raw.Contains("QUEUE")) return WorkspacePhase.Starting;
            if (raw.Contains("FAIL") || raw.Contains("ERROR")) return WorkspacePhase.Error;
            return WorkspacePhase.Unknown;
        }
    }
}

/// <summary>Which agent runs the prompt: quick edits, or slower with more reasoning.</summary>
public enum ChatEngine { Claude, Codex }

public static class ChatEngines
{
    /// <summary>The value stored by earlier versions and the Mac.</summary>
    public static ChatEngine FromStored(string? stored) =>
        (stored ?? "").Trim().ToLowerInvariant() is "fast" or "claude" ? ChatEngine.Claude : ChatEngine.Codex;

    public static string Stored(this ChatEngine engine) => engine == ChatEngine.Claude ? "fast" : "think_hard";
    public static string Wire(this ChatEngine engine) => engine == ChatEngine.Claude ? "claude" : "codex";
}

/// <summary>Body of <c>POST /api/projects/{id}/sessions/execute</c>.</summary>
public sealed record ExecuteSessionRequest(string Prompt, string? ContinueSession, string? Model, ChatEngine Engine)
{
    public byte[] ToJson() => ProjectsApi.Json(w =>
    {
        w.WriteString("prompt", Prompt);
        if (ContinueSession.Trimmed() is { } session)
        {
            w.WriteString("session_type", "continue");
            w.WriteString("session_id", session);
        }
        if (Model.Trimmed() is { } model) w.WriteString("model", model);
        w.WriteString("engine", Engine.Wire());
        w.WriteString("optimistic_message", Prompt);
    });
}

/// <summary>What to say when the server carried the earlier conversation into a new session.</summary>
public enum ContextNotice { Carried, Condensed, Dropped }

public sealed record ExecuteSessionResponse(string SessionId, string? WebSocketUrl, string? TurnId, ContextNotice? Notice)
{
    public static ExecuteSessionResponse? Read(JsonElement e)
    {
        var nested = e.At("session");
        var id = e.At("session_id").Scalar().NonEmpty() ?? nested.At("session_id").Scalar().NonEmpty();
        if (id is null) return null;
        var handoff = e.At("context_handoff");
        var reason = handoff.At("reason").Scalar();
        var mode = handoff.At("mode").Scalar();
        ContextNotice? notice = mode == "dropped" ? ContextNotice.Dropped
            : mode is "trimmed" or "summarized" ? ContextNotice.Condensed
            : reason is "session_expired" or "session_unavailable" ? ContextNotice.Carried
            : null;
        return new ExecuteSessionResponse(id, e.At("websocket_url").Scalar() ?? nested.At("websocket_url").Scalar(), e.At("turn_id").Scalar(), notice);
    }
}

/// <summary>From <c>GET /api/projects/{id}/sessions/active</c>; the server answers null when nothing runs.</summary>
public sealed record ActiveSession(string SessionId, string Status, string? WebSocketUrl = null)
{
    public bool IsRunning => SessionId.Length > 0 && Status == "running";

    public static ActiveSession Read(JsonElement e) => new((e.At("session_id").Scalar() ?? "").Trim(), (e.At("status").Scalar() ?? "").Trim(),
        e.At("websocket_url").Scalar());
}

public sealed record ChatModel(string Id, string Name)
{
    private string Source => Id.Contains('/') || Id.EndsWith("-free", StringComparison.OrdinalIgnoreCase) || Name.Trim().Length == 0 ? Id : Name.Trim();

    public bool IsFreeTier => Source.EndsWith("-free", StringComparison.OrdinalIgnoreCase) || Source.EndsWith(" free", StringComparison.OrdinalIgnoreCase);

    /// <summary>The model name without its provider prefix or the free-tier suffix.</summary>
    public string DisplayName
    {
        get
        {
            var leaf = (Source.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? Source).Trim();
            var name = leaf.EndsWith("-free", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(" free", StringComparison.OrdinalIgnoreCase)
                ? leaf[..^5] : leaf;
            return name.Length == 0 ? Source : name;
        }
    }
}

/// <summary>From <c>GET /api/model-config</c>.</summary>
public sealed record ModelConfig(string Model, IReadOnlyList<ChatModel> Available)
{
    public static ModelConfig Read(JsonElement e) => new((e.At("model").Scalar() ?? "").Trim(),
        e.At("available_models").Items()
            .Select(m => (Id: (m.At("id").Scalar() ?? "").Trim(), Name: m.At("name").Scalar()))
            .Where(m => m.Id.Length > 0)
            .Select(m => new ChatModel(m.Id, m.Name ?? m.Id))
            .ToList());
}
