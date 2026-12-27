using System.Text.Json;
using static D1V.Core.Cloud.Chat.ChatJson;

namespace D1V.Core.Cloud.Chat;

public enum ChatEventKind { Activity, Finished, Failed, Cancelled, ConnectionRefused, Deployment }

/// <summary>What a frame meant for the run, beyond changing the messages.</summary>
public sealed record ChatEvent(ChatEventKind Kind, DeploymentStatus? Deployment = null);

/// <summary>
/// The message list of one project chat, and the rules for folding stream frames into it
/// (ChatTranscript.swift). No UI or networking.
/// </summary>
public sealed class ChatTranscript(TimeProvider? time = null)
{
    private static readonly TimeSpan FingerprintWindow = TimeSpan.FromSeconds(8);
    private static readonly HashSet<string> AfterTermination = new(StringComparer.Ordinal)
    {
        "history", "history_complete", "proxy_status", "git_commit", "git_push", "deployment_start", "deployment_status",
        "deployment_complete", "deployment_success", "deployment_checking", "deployment_failed", "deployment_auto_fixing",
        "deployment_max_retries_reached",
    };

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _fingerprints = new(StringComparer.Ordinal);
    private List<ChatMessage> _messages = [];
    private string? _sessionId;
    private string? _turnId;
    private bool _terminated;
    /// <summary>The message currently being built from text deltas.</summary>
    private string? _streamingId;
    private DateTimeOffset? _deploymentFinishedAt;
    private int _counter;

    public IReadOnlyList<ChatMessage> Messages => _messages;

    public void Replace(IReadOnlyList<ChatMessage> messages)
    {
        _messages = messages.ToList();
        _streamingId = null;
    }

    /// <summary>Call when a stream opens. Switching session forgets what was seen on the previous one.</summary>
    public void BeginSession(string id)
    {
        if (_sessionId == id) return;
        _sessionId = id;
        _seenKeys.Clear();
        _fingerprints.Clear();
        _turnId = null;
        _terminated = false;
    }

    /// <summary>Call when a prompt is dispatched: frames are accepted again after an earlier run ended.</summary>
    public void BeginRun(string? turnId = null)
    {
        _terminated = false;
        _turnId = turnId.Trimmed();
        _streamingId = null;
    }

    public string AppendUserMessage(string text)
    {
        var id = NextId("user");
        _messages.Add(new ChatMessage(id, ChatRole.User, _time.GetUtcNow(), [new TextContent(text)], Delivery: ChatDelivery.Pending));
        _streamingId = null;
        return id;
    }

    public void SetDelivery(ChatDelivery delivery, string id)
    {
        var i = _messages.FindLastIndex(m => m.Id == id);
        if (i >= 0) _messages[i] = _messages[i] with { Delivery = delivery };
    }

    public void Remove(string id) => _messages.RemoveAll(m => m.Id == id);

    /// <summary>Shows the cancelled notice without waiting for the server to confirm.</summary>
    public void MarkCancelled()
    {
        SetLastToolOutcome(ToolStatus.Warning);
        AppendCancelledNotice();
        EndRun();
    }

    /// <summary>Nothing is running once the stream is gone.</summary>
    public void SettleRunningTools()
    {
        for (var m = 0; m < _messages.Count; m++)
            for (var c = 0; c < _messages[m].Contents.Count; c++)
                if (_messages[m].Contents[c] is ToolContent { Call: { Status: ToolStatus.Processing } call })
                    SetContent(m, c, new ToolContent(call with { Status = ToolStatus.Done }));
    }

    public void AppendDelta(string text)
    {
        if (text.Length == 0) return;
        if (_streamingId is { } id && _messages.Count > 0 && _messages[^1].Id == id && _messages[^1].Contents is [.., TextContent last])
        {
            SetContent(_messages.Count - 1, _messages[^1].Contents.Count - 1, new TextContent(last.Text + text));
            return;
        }
        var next = NextId("asst");
        _messages.Add(new ChatMessage(next, ChatRole.Assistant, _time.GetUtcNow(), [new TextContent(text)]));
        _streamingId = next;
    }

    /// <summary>Folds one WebSocket frame into the transcript.</summary>
    public IReadOnlyList<ChatEvent> Apply(JsonElement frame)
    {
        var payload = frame.Coerced();
        if (!payload.IsObject() || ChatPayloadParser.FrameType(payload) is not { } type) return [];
        var now = _time.GetUtcNow();

        if (ChatPayloadParser.Fingerprint(payload, type) is { } fingerprint)
        {
            if (_fingerprints.TryGetValue(fingerprint, out var seenAt) && now - seenAt < FingerprintWindow) return [];
            _fingerprints[fingerprint] = now;
            if (_fingerprints.Count > 400)
                foreach (var old in _fingerprints.Where(f => now - f.Value > TimeSpan.FromSeconds(15)).Select(f => f.Key).ToList())
                    _fingerprints.Remove(old);
        }

        if (type == "system" || ChatPayloadParser.IsSystemPayload(payload)) return [];

        var key = ChatPayloadParser.StreamKey(payload, type);
        var turn = ChatPayloadParser.TurnId(payload);

        if (_terminated && !AfterTermination.Contains(type)) return [];

        if (type == "turn_started" && turn is not null)
        {
            _turnId = turn;
            return [];
        }
        var skipsTurnGate = type is "history" or "history_complete" or "proxy_status";
        if (turn is not null && _turnId is not null && turn != _turnId && !skipsTurnGate) return [];

        // History is loaded over HTTP; replaying it from the socket would duplicate it.
        if (type is "history" or "history_complete") return [];
        if (type == "proxy_status")
            return payload.At("status").Loose() == "remote_connect_failed" ? [new(ChatEventKind.ConnectionRefused)] : [];

        var isDelta = type is "content_block_delta" or "message_delta";
        if (!isDelta && type != "assistant_message" && key is not null)
        {
            if (!_seenKeys.Add(key)) return [];
            if (_seenKeys.Count > 500) _seenKeys.Clear();
        }

        IReadOnlyList<ChatEvent> activity = [new(ChatEventKind.Activity)];
        switch (type)
        {
            case "content_block_delta" or "message_delta":
                if (ChatPayloadParser.DeltaText(payload) is not { Length: > 0 } delta) return [];
                AppendDelta(delta);
                return activity;

            case "assistant_message" or "assistant":
            {
                FinishLastRunningTool();
                var contents = ChatPayloadParser.Contents(payload);
                if (contents.Count == 0) return [];
                var messageKey = contents.All(c => c is ThinkingContent) ? null : ContentKey(contents, key);
                UpsertAssistant(contents, messageKey, turn);
                _messages = ChatPayloadParser.DedupeRepeatedResults(_messages);
                return activity;
            }

            case "codex_event":
            {
                FinishLastRunningTool();
                var contents = ChatPayloadParser.Contents(payload);
                if (contents.Count == 0) return [];
                var prose = contents.Where(c => c is not ToolContent).ToList();
                if (prose.Count > 0)
                {
                    var messageKey = prose.All(c => c is ThinkingContent) ? null : ContentKey(prose, key);
                    AppendUnlessSeen(new ChatMessage(NextId("codex"), ChatRole.Assistant, now, prose, turn, messageKey));
                }
                foreach (var call in contents.OfType<ToolContent>().Select(t => t.Call))
                    UpsertTool(call, call.TrimmedId is { } id ? "tool_use:" + id : key, turn);
                return activity;
            }

            case "tool_start" or "tool_output_delta" or "tool_end":
            {
                if (ChatPayloadParser.Contents(payload).OfType<ToolContent>().FirstOrDefault() is not { } tool) return [];
                UpsertTool(tool.Call, key, turn);
                return activity;
            }

            case "deployment_start" or "deployment_checking" or "deployment_auto_fixing" or "deployment_failed"
                or "deployment_max_retries_reached" or "deployment_complete" or "deployment_success":
            {
                if (ChatPayloadParser.Contents(payload).OfType<DeploymentContent>().FirstOrDefault()?.Status is not { } status) return [];
                // A late "start" after "complete" would leave the card stuck in progress.
                if (status.Phase == DeploymentPhase.Started && now - _deploymentFinishedAt < TimeSpan.FromSeconds(12)) return [];
                FinishLastRunningTool();
                if (status.Phase == DeploymentPhase.Succeeded) _deploymentFinishedAt = now;
                UpsertDeployment(status, turn);
                return [new(ChatEventKind.Deployment, status)];
            }

            case "deployment_status":
                return [];

            case "tool_result" or "task_update":
            {
                if (type == "task_update") FinishLastRunningTool();
                else SetLastToolOutcome(payload.At("is_error").Flag() == true ? ToolStatus.Error : ToolStatus.Done);
                var contents = ChatPayloadParser.Contents(payload);
                if (contents.Count == 0 || contents.Any(c => c is RawContent)) return activity;
                _messages = ChatPayloadParser.MergeToolResults([.. _messages, new ChatMessage(NextId("tool"), ChatRole.Assistant, now, contents)]);
                return activity;
            }

            case "result":
            {
                FinishLastRunningTool();
                var contents = ChatPayloadParser.Contents(payload);
                var messageKey = ContentKey(contents, key) ?? (turn is null ? null : "result:" + turn);
                if (contents.Count > 0 && !(messageKey is not null && _messages.Any(m => m.StreamKey == messageKey))
                    && !(_messages.Count > 0 && _messages[^1].Contents.SequenceEqual(contents)))
                {
                    var message = new ChatMessage(NextId("res"), ChatRole.Assistant, now, contents, turn, messageKey);
                    _messages = ChatPayloadParser.DedupeRepeatedResults(DroppingRepeatedSummary([.. _messages, message]));
                }
                EndRun();
                return [new(ChatEventKind.Finished)];
            }

            case "complete":
                FinishLastRunningTool();
                EndRun();
                return [new(ChatEventKind.Finished)];

            case "error" or "session_failure":
            {
                SetLastToolOutcome(ToolStatus.Error);
                var text = ChatPayloadParser.Contents(payload).FirstOrDefault() is FailureContent f ? f.Message : "";
                if (!(_messages.Count > 0 && _messages[^1].Contents is [.., FailureContent previous] && previous.Message == text))
                    _messages.Add(new ChatMessage(NextId("err"), ChatRole.Error, now, [new FailureContent(text)], turn));
                EndRun();
                return [new(ChatEventKind.Failed)];
            }

            case "cancelled":
                SetLastToolOutcome(ToolStatus.Warning);
                AppendCancelledNotice();
                EndRun();
                return [new(ChatEventKind.Cancelled)];

            case "user":
            {
                var contents = ChatPayloadParser.Contents(payload);
                // Otherwise the server echoes the prompt back: already shown as the user's own message.
                if (!contents.Any(c => c is CodeContent)) return [];
                var failed = contents.Any(c => c is CodeContent code && code.Subtype.StartsWith("tool_result_error", StringComparison.Ordinal));
                SetLastToolOutcome(failed ? ToolStatus.Error : ToolStatus.Done);
                var message = new ChatMessage(NextId("ws"), ChatRole.Assistant, now, contents, turn);
                _messages = ChatPayloadParser.DedupeRepeatedResults(ChatPayloadParser.MergeToolResults([.. _messages, message]));
                return activity;
            }

            default:
            {
                var contents = ChatPayloadParser.Contents(payload);
                if (contents.Count == 0 || contents is [RawContent]) return [];
                var messageKey = ContentKey(contents, key) ?? (turn is null ? null : $"{type}:{turn}");
                AppendUnlessSeen(new ChatMessage(NextId("ws"), ChatRole.Assistant, now, contents, turn, messageKey));
                return activity;
            }
        }
    }

    // MARK: Internals

    /// <summary>Identity for content that has no id of its own.</summary>
    private static string? ContentKey(IReadOnlyList<ChatContent> contents, string? fallback) =>
        fallback.Trimmed() ?? contents.FirstOrDefault() switch
        {
            GitCommitContent g => $"git_commit:{g.ProjectId}:{g.Message}:{string.Join(",", g.Files)}",
            GitPushContent g => $"git_push:{g.ProjectId}:{g.Branch}:{g.Success}:{g.Error}",
            ResultContent r => "result_content:" + r.Json,
            _ => null,
        };

    /// <summary>A result whose text the assistant already said as its last message adds nothing.</summary>
    private static List<ChatMessage> DroppingRepeatedSummary(List<ChatMessage> messages)
    {
        if (messages.Count == 0 || messages[^1].Contents.OfType<ResultContent>().FirstOrDefault() is not { } result
            || Parse(result.Json) is not { } payload) return messages;
        var summary = ChatPayloadParser.ResultText(payload);
        if (summary.Length == 0) return messages;
        for (var i = messages.Count - 2; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User) break;
            if (messages[i].Role != ChatRole.Assistant) continue;
            var texts = messages[i].Texts.Select(t => t.Trim()).ToList();
            if (texts.Contains(summary)) return messages.GetRange(0, messages.Count - 1);
            if (texts.Count > 0) break;
        }
        return messages;
    }

    private string NextId(string prefix) => $"{prefix}-local-{++_counter}";

    private void EndRun()
    {
        _terminated = true;
        _turnId = null;
        _streamingId = null;
    }

    private void SetContent(int message, int index, ChatContent content)
    {
        var contents = _messages[message].Contents.ToArray();
        contents[index] = content;
        _messages[message] = _messages[message] with { Contents = contents };
    }

    private void AppendUnlessSeen(ChatMessage message)
    {
        if (message.StreamKey is { } key && _messages.Any(m => m.StreamKey == key)) return;
        _messages.Add(message);
        _streamingId = null;
    }

    private void AppendCancelledNotice()
    {
        if (_messages.Count > 0 && _messages[^1].Contents is [CancelledContent]) return;
        _messages.Add(new ChatMessage(NextId("cancelled"), ChatRole.Warning, _time.GetUtcNow(), [new CancelledContent()]));
    }

    /// <summary>A whole assistant message replaces the text streamed so far or a snapshot of itself, else is appended.</summary>
    private void UpsertAssistant(IReadOnlyList<ChatContent> contents, string? key, string? turn)
    {
        var streamingId = _streamingId;
        _streamingId = null;
        if (key is not null)
        {
            var i = _messages.FindLastIndex(m => m.StreamKey == key);
            if (i >= 0)
            {
                // Refresh prose; never reset a tool call that already has its result.
                if (_messages[i].Contents.All(c => c is not ToolContent) && contents.All(c => c is not ToolContent))
                    _messages[i] = _messages[i] with { Contents = contents };
                return;
            }
        }
        if (_messages.Count > 0 && _messages[^1] is { Role: ChatRole.Assistant, IsOnlyText: true } last)
        {
            var previous = string.Concat(last.Texts);
            var incoming = contents.OfType<TextContent>().FirstOrDefault()?.Text ?? "";
            var grows = last.StreamKey is null && previous.Length > 0 && incoming.StartsWith(previous, StringComparison.Ordinal);
            if (last.Id == streamingId || grows)
            {
                _messages[^1] = last with
                {
                    Contents = contents, CreatedAt = _time.GetUtcNow(), StreamKey = key ?? last.StreamKey, TurnId = turn ?? last.TurnId,
                };
                return;
            }
        }
        _messages.Add(new ChatMessage(NextId("asst"), ChatRole.Assistant, _time.GetUtcNow(), contents, turn, key));
    }

    /// <summary>Updates the call with the same id (appending output), or adds a new tool message.</summary>
    private void UpsertTool(ToolCall call, string? key, string? turn)
    {
        if (call.TrimmedId is { } id)
        {
            for (var m = _messages.Count - 1; m >= 0; m--)
                for (var c = _messages[m].Contents.Count - 1; c >= 0; c--)
                {
                    if (_messages[m].Contents[c] is not ToolContent { Call: var existing } || existing.TrimmedId != id) continue;
                    var previous = existing.Output ?? "";
                    var next = call.Output ?? "";
                    var merged = previous.Length > 0 && next.Length > 0
                        ? (previous.EndsWith(next, StringComparison.Ordinal) ? previous : previous + next)
                        : (next.Length == 0 ? previous : next);
                    if (merged.Length > ChatPayloadParser.ToolOutputLimit) merged = merged[^ChatPayloadParser.ToolOutputLimit..];
                    SetContent(m, c, new ToolContent(existing with
                    {
                        Name = call.Name,
                        Input = call.Input ?? existing.Input,
                        Status = call.Status,
                        Output = merged.Length == 0 ? existing.Output : merged,
                        OutputIsError = call.OutputIsError || existing.OutputIsError,
                    }));
                    return;
                }
        }
        _messages.Add(new ChatMessage(NextId("tool"), ChatRole.Assistant, _time.GetUtcNow(), [new ToolContent(call)], turn, key.Trimmed()));
        _streamingId = null;
    }

    /// <summary>One card per deployment: later updates replace the card shown since the last prompt.</summary>
    private void UpsertDeployment(DeploymentStatus status, string? turn)
    {
        for (var i = _messages.Count - 1; i >= 0; i--)
        {
            if (_messages[i].Role == ChatRole.User) break;
            if (!ChatPayloadParser.IsDeploymentOnly(_messages[i]) || _messages[i].Contents[0] is not DeploymentContent existing) continue;
            if (existing.Status.Phase == DeploymentPhase.Succeeded && status.InProgress) break;
            _messages[i] = _messages[i] with { Contents = [new DeploymentContent(status with { Url = status.Url ?? existing.Status.Url })] };
            return;
        }
        _messages.Add(new ChatMessage(NextId("deploy"), ChatRole.Assistant, _time.GetUtcNow(), [new DeploymentContent(status)], turn));
        _streamingId = null;
    }

    private void FinishLastRunningTool()
    {
        for (var m = _messages.Count - 1; m >= 0; m--)
            for (var c = _messages[m].Contents.Count - 1; c >= 0; c--)
                if (_messages[m].Contents[c] is ToolContent { Call: { Status: ToolStatus.Processing } call })
                {
                    SetContent(m, c, new ToolContent(call with { Status = ToolStatus.Done }));
                    return;
                }
    }

    /// <summary>Sets the outcome of the newest tool call, never downgrading an error.</summary>
    private void SetLastToolOutcome(ToolStatus status)
    {
        for (var m = _messages.Count - 1; m >= 0; m--)
            for (var c = _messages[m].Contents.Count - 1; c >= 0; c--)
            {
                if (_messages[m].Contents[c] is not ToolContent { Call: var call }) continue;
                var update = status == ToolStatus.Error ? call.Status != ToolStatus.Error : call.Status == ToolStatus.Processing;
                if (update) SetContent(m, c, new ToolContent(call with { Status = status }));
                return;
            }
    }
}
