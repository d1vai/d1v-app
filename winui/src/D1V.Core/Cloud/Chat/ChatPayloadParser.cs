using System.Text.Json;
using static D1V.Core.Cloud.Chat.ChatJson;

namespace D1V.Core.Cloud.Chat;

/// <summary>
/// Turns backend chat payloads (history rows and WebSocket frames) into <see cref="ChatMessage"/>
/// values. A port of ChatPayloadParser.swift, so the same history renders the same everywhere.
/// </summary>
public static class ChatPayloadParser
{
    public const int ToolOutputLimit = 120_000;

    private static readonly string[] TurnKeys = ["client_turn_id", "turn_id"];

    private static readonly HashSet<string> PayloadPriorityTypes = new(StringComparer.Ordinal)
    {
        "result", "assistant", "user", "tool_result", "git_commit", "git_push", "assistant_message", "codex_event",
        "tool_start", "tool_end", "tool_output_delta", "session_failure", "deployment_checking", "deployment_success",
        "deployment_failed", "deployment_auto_fixing", "deployment_max_retries_reached", "task_update",
        "content_block_delta", "message_delta", "error", "cancelled",
    };

    /// <summary><c>client_turn_id</c> / <c>turn_id</c>, on the payload or on its <c>message</c>.</summary>
    public static string? TurnId(JsonElement raw)
    {
        var payload = raw.Coerced();
        foreach (var source in new[] { payload, payload.At("message") })
            foreach (var key in TurnKeys)
                if (source.At(key).Text().Trimmed() is { } value) return value;
        return null;
    }

    private static ChatRole? NormalizeRole(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "user" => ChatRole.User,
        "system" => ChatRole.System,
        "assistant" or "ai" or "assistant_message" or "bot" => ChatRole.Assistant,
        "warning" => ChatRole.Warning,
        "error" => ChatRole.Error,
        _ => null,
    };

    /// <summary>Frame types that carry state, not something to show.</summary>
    private static bool IsNonRenderable(string? raw) => (raw ?? "").Trim().ToLowerInvariant()
        is "complete" or "system" or "history" or "history_complete" or "proxy_status" or "deployment_start" or "deployment_complete";

    /// <summary>Types after which a run is over.</summary>
    public static bool IsTerminalType(string? raw) => (raw ?? "").Trim().ToLowerInvariant() is "complete" or "result" or "error" or "cancelled";

    public static bool IsSystemPayload(JsonElement raw)
    {
        var p = raw.Coerced();
        return p.IsObject() && (NormalizeRole(p.At("type").Loose()) == ChatRole.System
            || NormalizeRole(p.At("role").Loose()) == ChatRole.System
            || NormalizeRole(p.At("message").At("role").Loose()) == ChatRole.System);
    }

    /// <summary>The frame type, looking where different senders put it.</summary>
    public static string? FrameType(JsonElement p)
    {
        foreach (var candidate in new[] { p.At("type"), p.At("payload").At("type"), p.At("message").At("type"), p.At("message_type") })
            if (!candidate.IsNull()) return candidate.Loose().Trimmed();
        return null;
    }

    /// <summary>Text carried by a streaming delta or a plain <c>message</c> / <c>detail</c> field.</summary>
    public static string? DeltaText(JsonElement p)
    {
        if (!p.IsObject()) return null;
        var type = p.At("type").Text();
        if (type == "assistant_message" && p.At("content").ValueKind == JsonValueKind.Array)
        {
            var texts = p.At("content").Items()
                .Where(b => b.At("type").Text() == "text" && !b.At("text").IsNull())
                .Select(b => b.At("text").Loose()).ToList();
            return texts.Count == 0 ? null : string.Join("\n", texts);
        }
        var delta = p.At("delta");
        if (type == "content_block_delta" && delta.At("type").Text() == "text_delta" && delta.At("text").Text() is { } block) return block;
        if (type == "message_delta" && delta.At("text").Text() is { } piece) return piece;
        return p.At("message").Text() ?? p.At("detail").Text();
    }

    private static string? PreviewUrl(JsonElement p)
    {
        foreach (var key in new[] { "custom_url", "production_url", "latest_dev_deployment_url", "latest_preview_url", "vercel_url", "url" })
            if (!p.At(key).IsNull() && p.At(key).Loose().Trimmed() is { } url) return url;
        return null;
    }

    /// <summary>The summary text of a <c>result</c> payload.</summary>
    public static string ResultText(JsonElement raw)
    {
        var p = raw.Coerced();
        if (p.Text() is { } value) return value.Trim();
        if (!p.IsObject()) return "";
        if ((p.At("result").Text() ?? p.At("output").Text()) is { } direct) return direct.Trim();
        if (p.At("message").Text() is { } message) return message.Trim();
        return (DeltaText(p) ?? "").Trim();
    }

    private static string ToolResultOne(JsonElement item) => item.Text() ?? item.At("text").Text() ?? item.Loose();

    private static string ToolResultBody(JsonElement value) =>
        value.IsNull() ? ""
        : value.ValueKind == JsonValueKind.Array ? string.Join("\n", value.Items().Select(ToolResultOne))
        : ToolResultOne(value);

    private static string ToolResultSubtype(bool isError, string? toolUseId)
    {
        var name = isError ? "tool_result_error" : "tool_result";
        return toolUseId.Trimmed() is { } id ? $"{name}:{id}" : name;
    }

    private static List<ChatContent> AssistantContents(JsonElement blocks, bool asThinking)
    {
        var total = blocks.Items().Count(b => b.At("type").Text() == "tool_use");
        var seen = 0;
        var contents = new List<ChatContent>();
        foreach (var block in blocks.Items())
        {
            switch (block.At("type").Text())
            {
                case "text" when !block.At("text").IsNull():
                    var text = block.At("text").Loose();
                    contents.Add(asThinking ? new ThinkingContent(text) : new TextContent(text));
                    break;
                case "thinking" when !block.At("thinking").IsNull():
                    contents.Add(new ThinkingContent(block.At("thinking").Loose()));
                    break;
                case "tool_use" when !block.At("name").IsNull():
                    seen++;
                    // Only the newest call of a message can still be running.
                    contents.Add(new ToolContent(new ToolCall(block.At("id").Scalar(), block.At("name").Loose(), Input(block.At("input")),
                        seen >= total ? ToolStatus.Processing : ToolStatus.Done)));
                    break;
            }
        }
        return contents;
    }

    private static string? Input(JsonElement value) => value.IsNull() ? null : value.Stable();

    private static List<ChatContent> UserContents(JsonElement blocks)
    {
        var contents = new List<ChatContent>();
        foreach (var block in blocks.Items())
        {
            if (block.At("type").Text() == "tool_result")
                contents.Add(new CodeContent(ToolResultBody(block.At("content")),
                    ToolResultSubtype(block.At("is_error").Flag() == true, block.At("tool_use_id").Scalar())));
            else if (block.At("type").Text() == "text")
                contents.Add(new TextContent(ToolResultBody(block.At("text"))));
        }
        return contents;
    }

    private static string? Clipped(JsonElement value, int limit = 800)
    {
        if (value.IsNull() || value.Loose().NonEmpty() is not { } text) return null;
        return text.Length > limit ? text[..limit] : text;
    }

    private static List<ChatContent>? DeploymentContents(string type, JsonElement fields)
    {
        var inner = fields.At("payload");
        var retry = inner.At("retry_count").Int();
        DeploymentStatus? status = type switch
        {
            "deployment_start" => new(DeploymentPhase.Started),
            "deployment_checking" => new(DeploymentPhase.Checking, RetryCount: retry),
            "deployment_auto_fixing" => new(DeploymentPhase.AutoFixing, RetryCount: retry),
            "deployment_success" or "deployment_complete" => new(DeploymentPhase.Succeeded,
                inner.At("custom_url").Text() ?? inner.At("vercel_url").Text()
                ?? PreviewUrl(fields.At("message")) ?? PreviewUrl(inner) ?? PreviewUrl(fields)),
            "deployment_failed" => new(DeploymentPhase.Failed, RetryCount: retry, MaxRetries: inner.At("max_retries").Int(),
                Detail: Clipped(inner.At("error_logs"))),
            "deployment_max_retries_reached" => new(DeploymentPhase.GaveUp, RetryCount: retry, Detail: Clipped(inner.At("last_error"))),
            _ => null,
        };
        return status is null ? null : [new DeploymentContent(status)];
    }

    private static List<ChatContent>? CodexContents(JsonElement fields)
    {
        var ev = fields.At("event");
        if (!ev.IsObject()) return null;
        var eventType = ev.At("type").Loose().Trim();
        if (eventType.Length == 0) return null;
        if (eventType is "thread.started" or "turn.started" or "turn.completed") return [];

        var item = ev.At("item");
        var itemType = item.At("type").Loose().Trim();
        string Arguments() => Input(item.At("arguments")) ?? "{}";

        static string ResultBody(JsonElement result)
        {
            if (result.IsNull()) return "";
            if (result.Text() is { } text) return text;
            if (result.At("content").ValueKind == JsonValueKind.Array)
            {
                var texts = result.At("content").Items().Select(p => p.At("text").Text() ?? p.Loose()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                if (texts.Count > 0) return string.Join("\n", texts);
            }
            return result.At("text").Text() ?? result.Loose();
        }

        if (eventType == "item.started" && itemType == "mcp_tool_call")
            return [new ToolContent(new ToolCall(item.At("id").Scalar(), item.At("tool").Scalar() ?? "mcp_tool", Arguments()))];
        if (eventType != "item.completed") return null;
        if (itemType == "reasoning")
        {
            var reasoning = item.At("text").Loose().Trim();
            return reasoning.Length == 0 ? [] : [new ThinkingContent(reasoning)];
        }
        if (itemType == "mcp_tool_call")
        {
            var failed = !item.At("error").IsNull();
            var output = ResultBody(item.At("result"));
            var merged = output.Length == 0 ? item.At("error").Loose() : output;
            return [new ToolContent(new ToolCall(item.At("id").Scalar(), item.At("tool").Scalar() ?? "mcp_tool", Arguments(),
                failed ? ToolStatus.Error : ToolStatus.Done, merged.NonEmpty(), failed))];
        }
        var message = item.At("text").Loose().Trim();
        return message.Length == 0 ? [] : [new TextContent(message)];
    }

    /// <summary>Contents of one payload. An empty result means "show nothing".</summary>
    public static IReadOnlyList<ChatContent> Contents(JsonElement raw)
    {
        var p = raw.Coerced();
        if (p.IsNull()) return [new TextContent("")];
        if (!p.IsObject()) return [new TextContent(p.Loose())];
        if (IsSystemPayload(p)) return [];

        var type = p.At("type").Text();
        var asThinking = p.At("render_as").Loose().Trim().Equals("thinking", StringComparison.OrdinalIgnoreCase);
        var wrapped = p.At("message");

        // Some senders wrap the blocks in `message` under an unrelated type, so the wrapped role decides first.
        if (wrapped.At("content").ValueKind == JsonValueKind.Array)
        {
            var blocks = NormalizeRole(wrapped.At("role").Loose()) switch
            {
                ChatRole.Assistant => AssistantContents(wrapped.At("content"), asThinking),
                ChatRole.User => UserContents(wrapped.At("content")),
                _ => [],
            };
            if (blocks.Count > 0) return blocks;
        }

        // A stored prompt has no type, only the text the user sent.
        if (type is null && p.At("prompt").Text() is { } prompt) return [new TextContent(prompt)];

        ToolCall Tool(ToolStatus status, string? output = null) => new(p.At("tool_call_id").Scalar(), p.At("tool_name").Scalar() ?? "unknown",
            Input(p.At("input")), status, output);

        switch (type)
        {
            case "git_commit":
                return [new GitCommitContent(p.At("project_id").Text(), p.At("message").Loose(), p.At("files").Items().Select(f => f.Loose()).ToList())];
            case "git_push":
                return [new GitPushContent(p.At("project_id").Text(), p.At("branch").Loose(), p.At("success").Flag() ?? false, p.At("error").Text())];
            case "assistant_message":
            {
                var contents = AssistantContents(p.At("content"), asThinking);
                return contents.Count == 0 ? [new TextContent("")] : contents;
            }
            case "codex_event":
                if (CodexContents(p) is { } codex) return codex;
                break;
            case "tool_start":
                return [new ToolContent(Tool(ToolStatus.Processing))];
            case "tool_end":
                return [new ToolContent(Tool(p.At("success").Flag() == false ? ToolStatus.Error : ToolStatus.Done))];
            case "tool_output_delta":
            {
                var delta = p.At("delta").Loose();
                return [new ToolContent(Tool(ToolStatus.Processing, string.IsNullOrWhiteSpace(delta) ? null : delta))];
            }
            case "deployment_start" or "deployment_checking" or "deployment_success" or "deployment_complete" or "deployment_failed"
                or "deployment_auto_fixing" or "deployment_max_retries_reached":
                if (DeploymentContents(type, p) is { } deployment) return deployment;
                break;
            case "result":
                return [new ResultContent(p.Stable())];
            case "assistant":
            case "user":
                if (wrapped.At("content").ValueKind == JsonValueKind.Array)
                {
                    var contents = type == "assistant" ? AssistantContents(wrapped.At("content"), asThinking) : UserContents(wrapped.At("content"));
                    return contents.Count == 0 ? [new TextContent("")] : contents;
                }
                break;
            case "error":
                return [new FailureContent(new[] { p.At("message"), p.At("error") }.FirstOrDefault(v => !v.IsNull()).Loose())];
            case "session_failure":
                return [new FailureContent(p.At("message").Text()
                    ?? (p.At("error").At("message").IsNull() ? p.At("error").Text() ?? "" : p.At("error").At("message").Loose()))];
            case "cancelled":
                return [new CancelledContent()];
            case "complete":
                return [];
            case "tool_result":
            {
                var text = ToolResultBody(new[] { p.At("content"), p.At("message") }.FirstOrDefault(v => !v.IsNull()));
                if (!string.IsNullOrWhiteSpace(text))
                    return [new CodeContent(text, ToolResultSubtype(p.At("is_error").Flag() == true, p.At("tool_use_id").Scalar()))];
                break;
            }
            case "task_update":
                if ((p.At("content").Text() ?? p.At("message").Text()) is { } update)
                    return [new CodeContent(update, p.At("is_error").Flag() == true ? "tool_result_error" : "tool_result")];
                break;
            case "content_block_delta":
            case "message_delta":
                if (p.At("delta").At("text").Text() is { } piece) return [new TextContent(piece)];
                break;
            default:
            {
                var content = wrapped.At("content");
                if (!content.IsNull())
                {
                    if (content.Text() is { } plain) return [new TextContent(plain)];
                    var blocks = new List<ChatContent>();
                    foreach (var block in content.Items())
                    {
                        if (block.At("type").Text() == "text" && block.At("text").Text() is { } t) blocks.Add(new TextContent(t));
                        else if (block.At("type").Text() == "thinking" && block.At("thinking").Text() is { } th) blocks.Add(new ThinkingContent(th));
                    }
                    if (blocks.Count > 0) return blocks;
                }
                if (DeltaText(p)?.Trim().NonEmpty() is { } fallback) return [new TextContent(fallback)];
                break;
            }
        }
        return [new RawContent(p.Stable())];
    }

    /// <summary>Contents of a history row: structured payloads win over the flattened <c>message_text</c>.</summary>
    public static IReadOnlyList<ChatContent> Contents(string? messageText, JsonElement raw)
    {
        var p = raw.Coerced();
        if (p.IsObject())
        {
            var type = p.At("type").Text();
            if (type == "complete") return [];
            if (type is not null && PayloadPriorityTypes.Contains(type)) return Contents(p);
            if (p.At("message").At("content").Items().Any(b => b.At("type").Text() is "tool_use" or "tool_result")) return Contents(p);
        }
        return messageText?.Trim().NonEmpty() is { } text ? [new TextContent(text)] : Contents(p);
    }

    // MARK: History

    private static bool IsBlank(IReadOnlyList<ChatContent> contents) =>
        contents.Count == 0 || contents.All(c => c is TextContent t && string.IsNullOrWhiteSpace(t.Text));

    /// <summary>A history row as a message, or null when it has nothing to show.</summary>
    public static ChatMessage? Message(ChatHistoryEntry entry)
    {
        var payload = entry.Payload.Coerced();
        var payloadType = payload.IsObject() ? payload.At("type").Loose() : "";
        var entryType = entry.MessageType?.Trim() ?? "";
        if (IsNonRenderable(entryType.Length == 0 ? payloadType : entryType)) return null;

        // Some rows carry the type only on the row itself.
        if (payload.IsObject() && payloadType.Trim().Length == 0 && entryType.Length > 0)
        {
            payload = payload.With("type", entryType);
            payloadType = entryType;
        }

        var role = NormalizeRole(payload.At("message").At("role").Loose())
            ?? NormalizeRole(payload.At("role").Loose())
            ?? NormalizeRole(payloadType)
            ?? NormalizeRole(entry.MessageType)
            ?? NormalizeRole(entry.Direction)
            ?? (entry.Direction == "user" ? ChatRole.User : ChatRole.Assistant);
        if (role == ChatRole.System) return null;

        // History never looks "in progress".
        var contents = Contents(entry.MessageText, payload)
            .Select(c => c is ToolContent { Call.Status: ToolStatus.Processing } t ? new ToolContent(t.Call with { Status = ToolStatus.Done }) : c)
            .ToList();
        if (IsBlank(contents)) return null;
        if (contents.Any(c => c is CancelledContent)) role = ChatRole.Warning;

        var message = new ChatMessage(entry.Id, role, entry.CreatedAt, contents, TurnId(payload));
        if (role == ChatRole.User && contents is [TextContent text])
        {
            var (prompt, urls) = SplitAttachments(text.Text);
            if (urls.Count > 0) message = message with { Contents = [new TextContent(prompt)], Attachments = urls };
        }
        return message;
    }

    /// <summary>The prompt sent to the agent: the text followed by one Markdown image per attachment.</summary>
    public static string ComposePrompt(string prompt, IReadOnlyList<string> imageUrls)
    {
        var text = prompt.Trim();
        if (imageUrls.Count == 0) return text;
        var images = string.Join("\n", imageUrls.Select(u => $"![image]({u})"));
        return text.Length == 0 ? images : $"{text}\n\n{images}";
    }

    /// <summary>Splits a stored prompt into its text and the trailing image attachments.</summary>
    public static (string Prompt, IReadOnlyList<string> Urls) SplitAttachments(string text)
    {
        var lines = text.Split('\n').ToList();
        var urls = new List<string>();
        while (lines.Count > 0)
        {
            var line = lines[^1].Trim();
            if (line.Length == 0 && (urls.Count > 0 || lines.Count > 1))
            {
                lines.RemoveAt(lines.Count - 1);
                continue;
            }
            var open = line.IndexOf("](", StringComparison.Ordinal);
            if (!line.StartsWith("![", StringComparison.Ordinal) || !line.EndsWith(')') || open < 0) break;
            var url = line[(open + 2)..^1];
            if (!(url.StartsWith("http://", StringComparison.Ordinal) || url.StartsWith("https://", StringComparison.Ordinal)) || url.Contains(' ')) break;
            urls.Insert(0, url);
            lines.RemoveAt(lines.Count - 1);
        }
        return urls.Count == 0 ? (text, urls) : (string.Join("\n", lines).Trim(), urls);
    }

    private static string? EntryType(ChatHistoryEntry entry)
    {
        var p = entry.Payload.Coerced();
        var fromPayload = p.IsObject() && !p.At("type").IsNull() ? p.At("type").Loose() : null;
        var nested = p.At("message").At("type").IsNull() ? null : p.At("message").At("type").Loose();
        return (fromPayload ?? entry.MessageType ?? (p.IsObject() ? nested : null))?.Trim().ToLowerInvariant().NonEmpty();
    }

    /// <summary>Keeps what belongs to one turn next to its prompt, and drops a prompt stored twice.</summary>
    private static IReadOnlyList<ChatHistoryEntry> RegroupTurns(IReadOnlyList<ChatHistoryEntry> entries)
    {
        var standalone = new HashSet<int>();
        var grouped = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var promptTurns = new HashSet<string>(StringComparer.Ordinal);
        var turns = entries.Select(e => TurnId(e.Payload)).ToList();
        for (var i = 0; i < entries.Count; i++)
        {
            var turn = turns[i];
            if (entries[i].MessageType == "prompt")
            {
                if (turn is null) { standalone.Add(i); continue; }
                var text = entries[i].MessageText?.Trim() ?? "";
                if (!grouped.TryGetValue(turn, out var group)) grouped[turn] = group = [];
                if (!group.Any(o => entries[o].MessageType == "prompt" && (entries[o].MessageText?.Trim() ?? "") == text)) group.Add(i);
                promptTurns.Add(turn);
            }
            else if (turn is not null && promptTurns.Contains(turn)) grouped[turn].Add(i);
            else standalone.Add(i);
        }
        var result = new List<ChatHistoryEntry>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].MessageType == "prompt" && turns[i] is { } turn)
            {
                if (grouped.Remove(turn, out var group)) result.AddRange(group.Select(x => entries[x]));
                continue;
            }
            if (standalone.Contains(i)) result.Add(entries[i]);
        }
        return result.Count == 0 ? entries : result;
    }

    private static string? PrimaryText(ChatMessage message)
    {
        if (!message.IsOnlyText) return null;
        return string.Join("\n", message.Texts.Select(t => t.Trim()).Where(t => t.Length > 0)).Trim().NonEmpty();
    }

    private static string? ComparableText(ChatMessage message)
    {
        if (PrimaryText(message) is not { } text) return null;
        var normalized = string.Join("\n", text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()));
        while (normalized.Contains("\n\n\n", StringComparison.Ordinal)) normalized = normalized.Replace("\n\n\n", "\n\n");
        return normalized.Trim();
    }

    private static JsonElement? ResultOf(ChatMessage message) =>
        message.Contents.OfType<ResultContent>().FirstOrDefault() is { } r ? Parse(r.Json) : null;

    /// <summary>Drops an assistant text repeated within a turn, and a result that only repeats it.</summary>
    public static List<ChatMessage> DedupeRepeatedResults(IReadOnlyList<ChatMessage> messages)
    {
        var output = new List<ChatMessage>();
        var assistantTexts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var resultKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            var result = ResultOf(message);
            var turn = message.TurnId.Trimmed() ?? (result is { } r ? TurnId(r) : null);
            if (message.Role == ChatRole.Assistant && turn is not null && PrimaryText(message) is { } text)
            {
                if (!assistantTexts.TryGetValue(turn, out var seen)) assistantTexts[turn] = seen = new(StringComparer.Ordinal);
                if (seen.Add(text)) output.Add(message);
                continue;
            }
            if (result is { } payload)
            {
                var summary = ResultText(payload);
                if (!resultKeys.Add($"{turn}|{summary}")) continue;
                if (turn is not null && summary.Length > 0 && assistantTexts.TryGetValue(turn, out var said) && said.Contains(summary)) continue;
            }
            output.Add(message);
        }
        return output;
    }

    public static bool IsDeploymentOnly(ChatMessage message) => message.Contents.Count > 0 && message.Contents.All(c => c is DeploymentContent);

    private static List<ChatMessage> CollapseDeploymentRuns(IReadOnlyList<ChatMessage> messages)
    {
        var output = new List<ChatMessage>();
        foreach (var message in messages)
        {
            if (IsDeploymentOnly(message) && output.Count > 0 && IsDeploymentOnly(output[^1])) output[^1] = message;
            else output.Add(message);
        }
        return output;
    }

    /// <summary>History rows (oldest first) as the messages to show.</summary>
    public static List<ChatMessage> PrepareHistory(IReadOnlyList<ChatHistoryEntry> entries)
    {
        var mapped = RegroupTurns(entries)
            .Where(e => EntryType(e) is not ("deployment_start" or "deployment_status" or "deployment_complete" or "system"))
            .Select(Message).OfType<ChatMessage>().ToList();
        return CollapseDeploymentRuns(DedupeRepeatedResults(MergeToolResults(mapped))).Where(m => !IsBlank(m.Contents)).ToList();
    }

    /// <summary>After a history refresh, keeps prompts sent from this device that are not stored yet.</summary>
    public static List<ChatMessage> MergeRefreshedHistory(IReadOnlyList<ChatMessage> history, IReadOnlyList<ChatMessage> local)
    {
        var transient = local.Where(m => m.Role == ChatRole.User && m.Delivery is ChatDelivery.Pending or ChatDelivery.Failed).ToList();
        if (transient.Count == 0) return history.ToList();
        var merged = history.ToList();
        foreach (var message in transient)
        {
            var text = ComparableText(message);
            var present = merged.Any(o => o.Role == message.Role && text is not null && ComparableText(o) == text
                && o.CreatedAt >= message.CreatedAt.AddSeconds(-30) && o.CreatedAt <= message.CreatedAt.AddSeconds(600));
            if (!present) merged.Add(message);
        }
        return merged.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Puts an older page in front of the current list without repeating messages.</summary>
    public static List<ChatMessage> PrependOlder(IReadOnlyList<ChatMessage> older, IReadOnlyList<ChatMessage> current)
    {
        var seen = new HashSet<(ChatRole, string, DateTimeOffset, string?)>();
        return older.Concat(current).Where(m => seen.Add((m.Role, m.Id, m.CreatedAt, PrimaryText(m)))).ToList();
    }

    /// <summary>What the newest rows say about the session: whether it ended and how to continue it.</summary>
    public sealed record HistoryTail(bool EndedRun, DateTimeOffset? LastMeaningfulAt, string? SessionId);

    public static HistoryTail Tail(IReadOnlyList<ChatHistoryEntry> entries)
    {
        ChatHistoryEntry? latest = null, meaningful = null, withSession = null;
        foreach (var entry in entries)
        {
            if (latest is null || entry.CreatedAt > latest.CreatedAt) latest = entry;
            if (EntryType(entry) is { } type && type is not ("history_complete" or "deployment_start" or "deployment_complete")
                && (meaningful is null || entry.CreatedAt > meaningful.CreatedAt)) meaningful = entry;
            if (entry.Payload.Coerced().At("session_id").Text().NonEmpty() is not null
                && (withSession is null || entry.CreatedAt > withSession.CreatedAt)) withSession = entry;
        }

        static string? RowType(ChatHistoryEntry? entry)
        {
            if (entry is null) return null;
            var p = entry.Payload.Coerced();
            var raw = p.At("type").IsNull() ? entry.MessageType : p.At("type").Loose();
            return raw?.Trim().ToLowerInvariant().NonEmpty();
        }

        return new HistoryTail(IsTerminalType(RowType(latest)) || IsTerminalType(RowType(meaningful)), meaningful?.CreatedAt,
            withSession?.Payload.Coerced().At("session_id").Text());
    }

    // MARK: Stream identity

    /// <summary>Tool frames are keyed by their tool id, so one call under two message ids is still recognized.</summary>
    private static string? RenderableKey(JsonElement p, string? fallback, string? type)
    {
        static string? ToolUse(JsonElement blocks) => blocks.Items()
            .Where(b => b.At("type").Text() == "tool_use" && !b.At("id").IsNull())
            .Select(b => "tool_use:" + b.At("id").Loose()).FirstOrDefault();

        switch (type)
        {
            case "assistant": return ToolUse(p.At("message").At("content")) ?? fallback;
            case "assistant_message": return ToolUse(p.At("content")) ?? fallback;
            case "tool_result":
                if ((p.At("tool_use_id").Text() ?? p.At("parent_tool_use_id").Text()).Trimmed() is { } direct) return "tool_result:" + direct;
                foreach (var block in p.At("message").At("content").Items())
                    if (block.At("type").Text() == "tool_result" && block.At("tool_use_id").Text().Trimmed() is { } id) return "tool_result:" + id;
                return fallback;
            default: return fallback;
        }
    }

    /// <summary><c>uuid</c>, then <c>message.id</c>, then <c>id</c>.</summary>
    public static string? StreamKey(JsonElement p, string? type)
    {
        if (!p.IsObject()) return null;
        var key = p.At("uuid").Text().Trimmed() ?? p.At("message").At("id").Text().Trimmed() ?? p.At("id").Text().Trimmed();
        if (key is null && type == "cancelled" && p.At("session_id").Text().Trimmed() is { } session) key = "cancelled:" + session;
        return RenderableKey(p, key, type);
    }

    /// <summary>Content-based identity, for frames the server sends twice within a few seconds.</summary>
    public static string? Fingerprint(JsonElement p, string type)
    {
        if (!p.IsObject()) return null;
        var session = p.At("session_id").Loose();
        static string Stable(params JsonElement[] candidates)
        {
            var found = candidates.FirstOrDefault(c => !c.IsNull());
            return found.IsNull() ? "[]" : found.Stable();
        }
        string Loose(string key) => p.At(key).Loose();
        var content = p.At("message").At("content");
        switch (type)
        {
            case "assistant_message": return $"{type}:{session}:{Stable(p.At("content"), content)}";
            case "assistant": return $"{type}:{session}:{Stable(content, p.At("content"))}";
            case "tool_start" or "tool_end": return $"{type}:{session}:{Loose("tool_call_id")}:{Loose("tool_name")}";
            case "tool_output_delta": return $"{type}:{session}:{Loose("tool_call_id")}:{Loose("delta")}";
            case "tool_result":
                var id = p.At("tool_use_id").IsNull() ? Loose("parent_tool_use_id") : Loose("tool_use_id");
                return $"{type}:{session}:{id}:{Stable(p.At("content"), p.At("message"))}";
            case "user":
                foreach (var block in content.Items())
                    if (block.At("type").Text() == "tool_result")
                        return $"user_tool_result:{session}:{block.At("tool_use_id").Loose()}:{Stable(block.At("content"))}";
                return $"user:{session}:{Stable(content, p.At("message"))}";
            case "result": return $"result:{session}:{(p.At("result").IsNull() ? Loose("output") : Loose("result"))}";
            case "codex_event": return $"{type}:{session}:{Stable(p.At("event"))}";
            case "git_commit": return $"{type}:{session}:{Loose("project_id")}:{Loose("message")}:{Stable(p.At("files"))}";
            case "git_push": return $"{type}:{session}:{Loose("project_id")}:{Loose("branch")}:{Loose("success")}";
            case "deployment_start" or "deployment_status" or "deployment_complete" or "deployment_success": return $"{type}:{session}:{p.Stable()}";
            default: return null;
        }
    }

    // MARK: Tool results

    private static bool IsToolResultSubtype(string subtype)
    {
        var v = subtype.Trim().ToLowerInvariant();
        return v is "tool_result" or "tool_result_error" || v.StartsWith("tool_result:", StringComparison.Ordinal)
            || v.StartsWith("tool_result_error:", StringComparison.Ordinal);
    }

    private static bool IsErrorSubtype(string subtype) => subtype.Trim().StartsWith("tool_result_error", StringComparison.OrdinalIgnoreCase);

    private static string? SubtypeId(string subtype)
    {
        var colon = subtype.IndexOf(':');
        return colon < 0 ? null : subtype[(colon + 1)..].Trimmed();
    }

    private static string Capped(string text) => text.Length > ToolOutputLimit ? text[^ToolOutputLimit..] : text;
    private static string Joined(string previous, string next) => string.IsNullOrWhiteSpace(previous) ? next : $"{previous}\n\n{next}";

    /// <summary>
    /// Moves tool results into the call they belong to. Results are matched by tool id, then to the
    /// nearest earlier call; results with no call at all become a standalone call named <c>output</c>.
    /// </summary>
    public static List<ChatMessage> MergeToolResults(IReadOnlyList<ChatMessage> messages)
    {
        var results = new Dictionary<string, List<(string Text, bool IsError)>>(StringComparer.Ordinal);
        var toolIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in messages.SelectMany(m => m.Contents))
        {
            if (content is CodeContent code && IsToolResultSubtype(code.Subtype) && SubtypeId(code.Subtype) is { } id)
            {
                if (!results.TryGetValue(id, out var list)) results[id] = list = [];
                list.Add((code.Text, IsErrorSubtype(code.Subtype)));
            }
            else if (content is ToolContent { Call.TrimmedId: { } toolId }) toolIds.Add(toolId);
        }
        var attached = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<ChatMessage>();
        foreach (var message in messages)
        {
            var codes = message.Contents.OfType<CodeContent>().Where(c => IsToolResultSubtype(c.Subtype)).ToList();
            var isResultMessage = codes.Count > 0 && message.Contents.All(c =>
                (c is CodeContent code && IsToolResultSubtype(code.Subtype)) || (c is TextContent t && string.IsNullOrWhiteSpace(t.Text)));
            if (isResultMessage)
            {
                var orphans = new List<(string Text, bool IsError, string? Id)>();
                foreach (var code in codes)
                {
                    var id = SubtypeId(code.Subtype);
                    if (id is not null && results.ContainsKey(id) && toolIds.Contains(id)) continue;
                    var isError = IsErrorSubtype(code.Subtype);
                    if (id is null && AttachToNearestTool(output, code.Text, isError)) continue;
                    orphans.Add((code.Text, isError, id));
                }
                var text = string.Join("\n\n", orphans.Select(o => o.Text.TrimEnd()).Where(t => t.Length > 0));
                if (string.IsNullOrWhiteSpace(text)) continue;
                var anyError = orphans.Any(o => o.IsError);
                var call = new ToolCall(orphans.Select(o => o.Id.Trimmed()).FirstOrDefault(i => i is not null), "output", null,
                    anyError ? ToolStatus.Error : ToolStatus.Done, text, anyError);
                output.Add(message with { Role = ChatRole.Assistant, Contents = [new ToolContent(call)] });
                continue;
            }
            var next = message.Contents.ToArray();
            var changed = false;
            for (var i = 0; i < next.Length; i++)
            {
                if (next[i] is not ToolContent { Call: { TrimmedId: { } id } call } || !results.TryGetValue(id, out var found) || !attached.Add(id)) continue;
                var text = call.Output ?? "";
                var sawError = call.OutputIsError;
                foreach (var result in found)
                {
                    sawError |= result.IsError;
                    if (result.Text.TrimEnd() is { Length: > 0 } piece) text = Joined(text, piece);
                }
                next[i] = new ToolContent(call with
                {
                    Status = sawError ? ToolStatus.Error : ToolStatus.Done,
                    Output = string.IsNullOrWhiteSpace(text) ? call.Output : Capped(text),
                    OutputIsError = sawError,
                });
                changed = true;
            }
            output.Add(changed ? message with { Contents = next } : message);
        }
        return output;
    }

    private static bool AttachToNearestTool(List<ChatMessage> messages, string text, bool isError)
    {
        var piece = text.TrimEnd();
        if (piece.Length == 0) return true;
        for (var m = messages.Count - 1; m >= 0; m--)
        {
            for (var c = messages[m].Contents.Count - 1; c >= 0; c--)
            {
                if (messages[m].Contents[c] is not ToolContent { Call: var call }) continue;
                var next = messages[m].Contents.ToArray();
                next[c] = new ToolContent(call with
                {
                    Output = Capped(Joined(call.Output ?? "", piece)),
                    Status = isError ? ToolStatus.Error : ToolStatus.Done,
                    OutputIsError = isError || call.OutputIsError,
                });
                messages[m] = messages[m] with { Contents = next };
                return true;
            }
        }
        return false;
    }
}
