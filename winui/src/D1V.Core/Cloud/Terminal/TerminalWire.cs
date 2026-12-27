using System.Globalization;
using System.Text;
using System.Text.Json;

namespace D1V.Core.Cloud.Shells;

/// <summary>
/// The <c>d1v-terminal.v1</c> WebSocket protocol (TerminalProtocol.swift). Binary frames carry
/// terminal bytes behind a one-byte channel prefix (client input 0, server output 1); text frames
/// carry JSON control messages.
/// </summary>
public static class TerminalWire
{
    public const string Subprotocol = "d1v-terminal.v1";
    public const byte InputChannel = 0;
    public const byte OutputChannel = 1;
    public const int MaxPayload = 64 * 1024;
    public const int MaxControlBytes = 8 * 1024;
    public const int MaxColumns = 1000;
    public const int MaxRows = 500;

    /// <summary>Input of any size as frames of at most 64 KB.</summary>
    public static IReadOnlyList<byte[]> InputFrames(ReadOnlySpan<byte> payload)
    {
        var frames = new List<byte[]>();
        for (var offset = 0; offset < payload.Length; offset += MaxPayload)
        {
            var part = payload.Slice(offset, Math.Min(MaxPayload, payload.Length - offset));
            var frame = new byte[part.Length + 1];
            frame[0] = InputChannel;
            part.CopyTo(frame.AsSpan(1));
            frames.Add(frame);
        }
        return frames;
    }

    /// <summary>The terminal bytes of a server frame; null when the frame is not allowed.</summary>
    public static byte[]? Output(ReadOnlySpan<byte> frame) =>
        frame.Length is > 0 and <= MaxPayload + 1 && frame[0] == OutputChannel ? frame[1..].ToArray() : null;

    public static (int Columns, int Rows) Clamp(int columns, int rows) => (Math.Clamp(columns, 20, MaxColumns), Math.Clamp(rows, 5, MaxRows));

    public static string Open(int columns, int rows) =>
        string.Create(CultureInfo.InvariantCulture, $"{{\"type\":\"open\",\"version\":1,\"cols\":{columns},\"rows\":{rows},\"term\":\"xterm-256color\"}}");

    public static string Resize(int columns, int rows) =>
        string.Create(CultureInfo.InvariantCulture, $"{{\"type\":\"resize\",\"cols\":{columns},\"rows\":{rows}}}");

    public static string Ping(long timestamp) => string.Create(CultureInfo.InvariantCulture, $"{{\"type\":\"ping\",\"timestamp\":{timestamp}}}");
    public const string Interrupt = "{\"type\":\"signal\",\"signal\":\"SIGINT\"}";
    public const string Detach = "{\"type\":\"detach\"}";

    /// <summary>A server control message; null when it is not one the protocol knows.</summary>
    public static ServerControl? Control(string frame)
    {
        if (Encoding.UTF8.GetByteCount(frame) > MaxControlBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(frame);
            var e = document.RootElement;
            if (e.ValueKind != JsonValueKind.Object) return null;
            string? Text(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            long? Number(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;
            return Text("type") switch
            {
                "ready" when Text("session_id") is { Length: > 0 } id && Text("cwd") is { Length: > 0 } cwd => new ServerControl.Ready(id, cwd),
                "pong" when Number("timestamp") is { } t => new ServerControl.Pong(t),
                "cwd" when Text("path") is { Length: > 0 } path => new ServerControl.Moved(path),
                "exit" => new ServerControl.Exit((int?)Number("code"), Text("signal")),
                "error" when Text("code") is { Length: > 0 } code && e.TryGetProperty("retryable", out var r)
                    && r.ValueKind is JsonValueKind.True or JsonValueKind.False => new ServerControl.Error(code, r.GetBoolean()),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The URL to connect to: the server's plus the ticket. Only <c>wss</c>, or <c>ws</c> to this
    /// machine when allowed; null otherwise. The result carries the ticket: never log it.
    /// </summary>
    public static Uri? SocketUrl(string? address, string ticket, bool allowLocalhost = false)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Host.Length == 0 || url.UserInfo.Length > 0 || url.Fragment.Length > 0) return null;
        if (url.Scheme != "wss" && !(allowLocalhost && url.Scheme == "ws" && url.IsLoopback)) return null;
        var query = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(q => q != "ticket" && !q.StartsWith("ticket=", StringComparison.Ordinal))
            .Append("ticket=" + Uri.EscapeDataString(ticket));
        return new UriBuilder(url) { Query = string.Join('&', query) }.Uri;
    }
}

public abstract record ServerControl
{
    public sealed record Ready(string SessionId, string Cwd) : ServerControl;
    public sealed record Pong(long Timestamp) : ServerControl;
    public sealed record Moved(string Path) : ServerControl;
    public sealed record Exit(int? Code, string? Signal) : ServerControl;
    public sealed record Error(string Code, bool Retryable) : ServerControl;
}
