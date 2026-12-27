using D1V.Core.Cloud.Chat;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>
/// One row of the transcript (ChatRows.swift): assistant messages are split into their parts, and
/// consecutive tool calls, even across messages, are folded into one group.
/// </summary>
public abstract record ChatRow(string Id);

public sealed record UserRow(ChatMessage Message) : ChatRow(Message.Id);
public sealed record ContentRow(string Id, ChatContent Content) : ChatRow(Id);
public sealed record ToolsRow(string Id, IReadOnlyList<ToolCall> Calls) : ChatRow(Id)
{
    public bool Equals(ToolsRow? other) => other is not null && other.Id == Id && other.Calls.SequenceEqual(Calls);
    public override int GetHashCode() => HashCode.Combine(Id, Calls.Count);
}

public static class ChatRows
{
    public static List<ChatRow> From(IReadOnlyList<ChatMessage> messages)
    {
        var rows = new List<ChatRow>();
        var tools = new List<ToolCall>();
        var toolsId = "";

        void Flush()
        {
            if (tools.Count == 0) return;
            rows.Add(new ToolsRow(toolsId, tools.ToList()));
            tools.Clear();
        }

        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                Flush();
                rows.Add(new UserRow(message));
                continue;
            }
            for (var i = 0; i < message.Contents.Count; i++)
            {
                var id = $"{message.Id}#{i}";
                switch (message.Contents[i])
                {
                    case ToolContent tool:
                        if (tools.Count == 0) toolsId = id;
                        tools.Add(tool.Call);
                        break;
                    case TextContent text when string.IsNullOrWhiteSpace(text.Text):
                    case CodeContent code when string.IsNullOrWhiteSpace(code.Text):
                        break;
                    default:
                        Flush();
                        rows.Add(new ContentRow(id, message.Contents[i]));
                        break;
                }
            }
        }
        Flush();
        return rows;
    }

    public static string CopyText(ChatRow row) => row switch
    {
        UserRow u => u.Message.CopyText,
        ContentRow c => ChatMessage.Readable(c.Content) ?? "",
        ToolsRow t => string.Join("\n\n", t.Calls.Select(call =>
            string.Join("\n", new[] { call.Name, ToolSummary.Subtitle(call), call.Output }.Where(s => !string.IsNullOrEmpty(s))))),
        _ => "",
    };
}

/// <summary>Short descriptions of tool calls for the collapsed card.</summary>
public static class ToolSummary
{
    private static readonly string[] Keys = ["command", "file_path", "path", "pattern", "query", "url", "description", "prompt", "notebook_path", "name"];

    /// <summary>The most telling argument: the command, the file, the pattern…</summary>
    public static string? Subtitle(ToolCall call)
    {
        if (call.Input is null || ChatJson.Parse(call.Input) is not { } input) return null;
        if (!input.IsObject()) return input.Text().NonEmpty();
        foreach (var key in Keys)
            if (input.At(key).Text().Trimmed() is { } value) return value.Split('\n')[0].TrimEnd('\r');
        return input.At("todos").ValueKind == System.Text.Json.JsonValueKind.Array
            ? CloudStrings.TF("Chat_Items", input.At("todos").GetArrayLength()) : null;
    }

    /// <summary>The input as readable text for the expanded card.</summary>
    public static string? InputText(ToolCall call)
    {
        if (call.Input is null || ChatJson.Parse(call.Input) is not { } input) return null;
        if (input.Text() is { } text) return text.NonEmpty();
        if (!input.IsObject()) return input.Pretty();
        var fields = input.EnumerateObject().ToList();
        if (fields.Count == 0) return null;
        return fields.Count == 1 && fields[0].Value.Text() is { } only ? only : input.Pretty();
    }
}
