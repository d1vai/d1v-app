using System.Net.WebSockets;

namespace D1V.Core.Cloud.Shells;

/// <summary>One WebSocket message.</summary>
public sealed record SocketMessage(bool IsBinary, byte[] Data);

/// <summary>One WebSocket, used once. Tests use an in-memory fake.</summary>
public interface ITerminalSocket : IDisposable
{
    /// <summary>Connects and returns the sub-protocol the server picked.</summary>
    Task<string?> ConnectAsync(Uri url, string subprotocol, CancellationToken ct);
    Task SendAsync(SocketMessage message, CancellationToken ct);
    /// <summary>The next message, or null when the server closed.</summary>
    Task<SocketMessage?> ReceiveAsync(CancellationToken ct);
}

/// <summary><see cref="ITerminalSocket"/> over <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientTerminalSocket(string userAgent) : ITerminalSocket
{
    private const int MaxMessage = 1 << 20;
    private readonly ClientWebSocket _socket = new();
    private readonly byte[] _buffer = new byte[16 * 1024];

    public async Task<string?> ConnectAsync(Uri url, string subprotocol, CancellationToken ct)
    {
        _socket.Options.AddSubProtocol(subprotocol);
        _socket.Options.SetRequestHeader("User-Agent", userAgent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await _socket.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
        return _socket.SubProtocol;
    }

    public Task SendAsync(SocketMessage message, CancellationToken ct) =>
        _socket.SendAsync(message.Data, message.IsBinary ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, ct);

    public async Task<SocketMessage?> ReceiveAsync(CancellationToken ct)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(_buffer, 0, result.Count);
            if (message.Length > MaxMessage) throw new WebSocketException(WebSocketError.HeaderError, "Message too large");
            if (result.EndOfMessage) return new SocketMessage(result.MessageType == WebSocketMessageType.Binary, message.ToArray());
        }
    }

    public void Dispose() => _socket.Dispose();
}
