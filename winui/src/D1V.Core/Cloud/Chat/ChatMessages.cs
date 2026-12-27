using System.Text.Json;

namespace D1V.Core.Cloud.Chat;

/// <summary>Who a chat message is from, or what kind of notice it is.</summary>
public enum ChatRole { User, Assistant, System, Warning, Error }

/// <summary>Delivery state of a message the user sent from this device.</summary>
public enum ChatDelivery { Pending, Sent, Failed }

public enum ToolStatus { Processing, Done, Error, Warning }

/// <summary>One tool invocation by the agent, with its output once the result arrives.</summary>
/// <param name="Input">The arguments as canonical JSON, or null.</param>
public sealed record ToolCall(string? Id, string Name, string? Input = null, ToolStatus Status = ToolStatus.Processing,
    string? Output = null, bool OutputIsError = false)
{
    public string? TrimmedId => Id.Trimmed();
}

public enum DeploymentPhase { Started, Checking, AutoFixing, Succeeded, Failed, GaveUp }

/// <summary>Progress of a preview deployment reported in the chat stream.</summary>
public sealed record DeploymentStatus(DeploymentPhase Phase, string? Url = null, int? RetryCount = null, int? MaxRetries = null, string? Detail = null)
{
    public bool InProgress => Phase is DeploymentPhase.Started or DeploymentPhase.Checking or DeploymentPhase.AutoFixing;
}

/// <summary>One renderable piece of a chat message.</summary>
public abstract record ChatContent;

public sealed record TextContent(string Text) : ChatContent;
public sealed record ThinkingContent(string Text) : ChatContent;
/// <summary>Tool output not yet attached to its call. Subtype is <c>tool_result[:id]</c> or <c>tool_result_error[:id]</c>.</summary>
public sealed record CodeContent(string Text, string Subtype) : ChatContent;
public sealed record ToolContent(ToolCall Call) : ChatContent;
/// <summary>The agent's final summary for a run.</summary>
public sealed record ResultContent(string Json) : ChatContent;
public sealed record GitCommitContent(string? ProjectId, string Message, IReadOnlyList<string> Files) : ChatContent
{
    public bool Equals(GitCommitContent? other) =>
        other is not null && other.ProjectId == ProjectId && other.Message == Message && other.Files.SequenceEqual(Files);

    public override int GetHashCode() => HashCode.Combine(ProjectId, Message, Files.Count);
}
public sealed record GitPushContent(string? ProjectId, string Branch, bool Success, string? Error) : ChatContent;
public sealed record DeploymentContent(DeploymentStatus Status) : ChatContent;
public sealed record FailureContent(string Message) : ChatContent;
/// <summary>The run was stopped by the user.</summary>
public sealed record CancelledContent : ChatContent;
/// <summary>A payload the app does not know how to render.</summary>
public sealed record RawContent(string Json) : ChatContent;

public sealed record ChatMessage(string Id, ChatRole Role, DateTimeOffset CreatedAt, IReadOnlyList<ChatContent> Contents,
    string? TurnId = null, string? StreamKey = null, ChatDelivery? Delivery = null)
{
    /// <summary>Image URLs the user attached to this prompt.</summary>
    public IReadOnlyList<string> Attachments { get; init; } = [];

    public bool IsOnlyText => Contents.Count > 0 && Contents.All(c => c is TextContent);

    public IEnumerable<string> Texts => Contents.OfType<TextContent>().Select(t => t.Text);

    /// <summary>Everything a person would read, for copy.</summary>
    public string CopyText => string.Join("\n\n", Contents.Select(Readable).Where(t => !string.IsNullOrWhiteSpace(t)));

    public static string? Readable(ChatContent content) => content switch
    {
        TextContent t => t.Text,
        ThinkingContent t => t.Text,
        FailureContent f => f.Message,
        CodeContent c => c.Text,
        ToolContent t => t.Call.Output,
        ResultContent r => ChatJson.Parse(r.Json) is { } payload ? ChatPayloadParser.ResultText(payload) : null,
        GitCommitContent g => g.Message,
        GitPushContent g => g.Error ?? g.Branch,
        DeploymentContent d => d.Status.Url ?? d.Status.Detail,
        RawContent r => ChatJson.Parse(r.Json) is { } raw ? raw.Pretty() : r.Json,
        _ => null,
    };
}

/// <summary>One row of <c>GET /api/projects/{id}/history</c>.</summary>
public sealed record ChatHistoryEntry(string Id, string Direction, DateTimeOffset CreatedAt)
{
    public string? MessageType { get; init; }
    public string? MessageText { get; init; }
    public JsonElement Payload { get; init; }
    /// <summary>The timestamp exactly as the server sent it: the paging cursor.</summary>
    public string CreatedAtRaw { get; init; } = "";

    public long? NumericId => long.TryParse(Id, out var id) ? id : null;

    /// <summary>
    /// Chronological order. Timestamps have one-second resolution and a streamed reply writes many
    /// rows per second, so rows of the same second are ordered by their numeric id, as the server does.
    /// </summary>
    public static int Compare(ChatHistoryEntry a, ChatHistoryEntry b)
    {
        var byDate = a.CreatedAt.CompareTo(b.CreatedAt);
        if (byDate != 0) return byDate;
        return a.NumericId is { } x && b.NumericId is { } y ? x.CompareTo(y) : string.CompareOrdinal(a.Id, b.Id);
    }

    public static ChatHistoryEntry? Read(JsonElement e)
    {
        if (!e.IsObject()) return null;
        var raw = e.At("created_at").Scalar() ?? "";
        return new ChatHistoryEntry(e.At("id").Scalar() ?? "", e.At("direction").Scalar() ?? "", CloudDates.Parse(raw) ?? DateTimeOffset.MinValue)
        {
            MessageType = e.At("message_type").Scalar(),
            MessageText = e.At("message_text").Scalar(),
            Payload = e.At("payload").IsNull() ? ChatJson.None : e.At("payload").Clone(),
            CreatedAtRaw = raw,
        };
    }
}
