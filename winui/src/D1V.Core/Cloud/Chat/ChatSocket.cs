using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud.Chat;

public enum ChatStreamFailure
{
    /// <summary>Not signed in, or the address could not be built.</summary>
    Unavailable,
    /// <summary>The server refused the connection (sign-in or ownership): reconnecting will not help.</summary>
    Rejected,
    Disconnected,
}

/// <summary>Carries no address and no inner exception: the socket address holds the token.</summary>
public sealed class ChatStreamException(ChatStreamFailure failure) : Exception("chat stream: " + failure)
{
    public ChatStreamFailure Failure { get; } = failure;
}

/// <summary>Frames of one session's stream. The sequence ends when the server closes it normally.</summary>
public interface IChatStream
{
    IAsyncEnumerable<JsonElement> FramesAsync(string sessionId, string? websocketUrl, CancellationToken cancellationToken);
}

/// <summary>One open socket, receive only.</summary>
public interface IChatConnection : IAsyncDisposable
{
    /// <summary>The next text message; null once the server closed the socket.</summary>
    Task<string?> ReceiveAsync(CancellationToken cancellationToken);
    int? CloseCode { get; }
}

public interface IChatConnector
{
    Task<IChatConnection> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

/// <summary>Receive-only WebSocket for <c>/api/projects/ws/session/{session_id}</c>.</summary>
public sealed class ChatSocket(AccountApiClient client, IChatConnector? connector = null) : IChatStream
{
    private readonly IChatConnector _connector = connector ?? new ClientWebSocketConnector();

    /// <summary>
    /// The socket address. <paramref name="server"/> is what the server returned: a full address or a
    /// path. It gets the token only when it stays on the API's host or on d1v.ai, over TLS (or to a
    /// loopback fake); otherwise the default address is used.
    /// </summary>
    public static Uri Url(Uri baseUrl, string sessionId, string token, string? server = null)
    {
        var scheme = baseUrl.Scheme == Uri.UriSchemeHttp ? "ws" : "wss";
        var fallback = new UriBuilder(baseUrl) { Scheme = scheme, Path = "/api/projects/ws/session/" + Uri.EscapeDataString(sessionId), Query = "", Fragment = "" };
        var chosen = fallback;
        var raw = server?.Trim() ?? "";
        if (raw.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var full) && Trusted(baseUrl, full))
                chosen = new UriBuilder(full) { Scheme = full.Scheme is "http" or "ws" ? "ws" : "wss", Fragment = "" };
        }
        else if (raw.Length > 0)
        {
            var mark = raw.IndexOf('?');
            var path = mark < 0 ? raw : raw[..mark];
            chosen = new UriBuilder(fallback.Uri) { Path = "/" + path.TrimStart('/'), Query = mark < 0 ? "" : raw[(mark + 1)..] };
        }
        if (chosen.Port == 80 && chosen.Scheme == "ws" || chosen.Port == 443 && chosen.Scheme == "wss") chosen.Port = -1;
        var query = chosen.Query.TrimStart('?');
        if (!query.Split('&').Any(p => p.StartsWith("token=", StringComparison.Ordinal)))
            query = (query.Length == 0 ? "" : query + "&") + "token=" + Uri.EscapeDataString(token);
        chosen.Query = query;
        return chosen.Uri;
    }

    private static bool Trusted(Uri baseUrl, Uri url)
    {
        if (url.UserInfo.Length > 0) return false;
        var secure = url.Scheme is "https" or "wss";
        if (url.Host.Equals(baseUrl.Host, StringComparison.OrdinalIgnoreCase))
            return secure || (url.IsLoopback && url.Scheme is "http" or "ws");
        return secure && (url.Host.Equals("d1v.ai", StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith(".d1v.ai", StringComparison.OrdinalIgnoreCase));
    }

    public async IAsyncEnumerable<JsonElement> FramesAsync(string sessionId, string? websocketUrl, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (client.Token is not { } token) throw new ChatStreamException(ChatStreamFailure.Unavailable);
        var headers = client.Headers(token).Where(h => h.Key is "Origin" or "User-Agent").ToDictionary(h => h.Key, h => h.Value);
        IChatConnection connection;
        try
        {
            connection = await _connector.ConnectAsync(Url(client.BaseUrl, sessionId, token, websocketUrl), headers, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ChatStreamException(ChatStreamFailure.Disconnected);
        }
        await using (connection.ConfigureAwait(false))
        {
            while (true)
            {
                string? text;
                try
                {
                    text = await connection.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw Failure(connection.CloseCode);
                }
                if (text is null)
                {
                    if (connection.CloseCode is null or 1000) yield break;
                    throw Failure(connection.CloseCode);
                }
                if (ChatJson.Parse(text) is { } frame) yield return frame;
            }
        }
    }

    private static ChatStreamException Failure(int? code) =>
        new(code is 4401 or 4404 ? ChatStreamFailure.Rejected : ChatStreamFailure.Disconnected);
}

/// <summary><see cref="IChatConnector"/> over <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientWebSocketConnector : IChatConnector
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    public async Task<IChatConnection> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in headers) socket.Options.SetRequestHeader(name, value);
            await socket.ConnectAsync(url, cancellationToken).ConfigureAwait(false);
            return new Connection(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class Connection(ClientWebSocket socket) : IChatConnection
    {
        private readonly byte[] _buffer = new byte[16 * 1024];

        public int? CloseCode => (int?)socket.CloseStatus;

        public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(_buffer), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (message.Length + result.Count > MaxMessageBytes) throw new InvalidDataException("message too large");
                message.Write(_buffer, 0, result.Count);
                if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        public ValueTask DisposeAsync()
        {
            // The stream is receive only: dropping it needs no closing handshake.
            socket.Abort();
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
