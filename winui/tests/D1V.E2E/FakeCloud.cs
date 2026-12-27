using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace D1V.E2E;

/// <summary>
/// The cloud workspace half of <see cref="FakeAccountServer"/>: cloud shells (the <c>d1v-terminal.v1</c>
/// socket) and one project chat (history, execute, the session stream). Nothing runs: the shell echoes
/// lines, and <c>drop</c> cuts its socket so reconnecting can be checked; <c>exit</c> ends it. A chat
/// prompt that contains <c>drop</c> has its first stream cut in the middle.
/// </summary>
internal sealed class FakeCloud(Func<string> baseUrl, CancellationToken stop)
{
    private readonly object _gate = new();
    private readonly List<string> _log = [];
    private string _prompt = "";
    private int _shells, _runs, _streams;

    /// <summary>What happened, in order: "shell open", "shell input: …", "shell closed", "chat execute: …".</summary>
    public IReadOnlyList<string> Log { get { lock (_gate) return _log.ToList(); } }

    private void Note(string line)
    {
        lock (_gate) _log.Add(line);
        Console.WriteLine("cloud: " + line);
    }

    /// <summary>The <c>data</c> of the answer, or null when the request is not one of these.</summary>
    public JsonNode? Rest(string method, string path, byte[] body)
    {
        var parts = path.Trim('/').Split('/');
        var ws = baseUrl().Replace("http://", "ws://", StringComparison.Ordinal);
        JsonNode Shell(string id) => new JsonObject
        {
            ["session_id"] = id, ["websocket_url"] = $"{ws}/__shell/{id}", ["connection_ticket"] = "fake-ticket", ["cwd"] = "/workspace",
        };
        if (method == "POST" && (path == "/api/workspace/shell-sessions" || parts is ["api", "projects", _, "shell-sessions"]))
            return Shell($"sh{Interlocked.Increment(ref _shells)}");
        if (parts is ["api", "shell-sessions", var shell, ..])
        {
            if (method == "POST") { Note("shell ticket " + shell); return Shell(shell); }
            Note("shell closed " + shell);
            return new JsonObject();
        }
        if (path.StartsWith("/api/workspace/", StringComparison.Ordinal)) return new JsonObject { ["status"] = "ready", ["workspace_ready"] = true };
        if (path == "/api/model-config")
            return new JsonObject { ["model"] = "fake-cloud", ["available_models"] = new JsonArray(new JsonObject { ["id"] = "fake-cloud", ["name"] = "Fake Cloud" }) };
        if (parts is ["api", "projects", _, "history"]) return new JsonArray();
        if (parts is ["api", "projects", _, "sessions", "active"]) return new JsonObject { ["session_id"] = "", ["status"] = "" };
        if (parts is ["api", "projects", _, "sessions", "execute"])
        {
            var prompt = JsonNode.Parse(body)?["prompt"]?.ToString() ?? "";
            lock (_gate) { _prompt = prompt; _streams = 0; }
            Note("chat execute: " + prompt);
            return new JsonObject { ["session_id"] = $"run{Interlocked.Increment(ref _runs)}" };
        }
        if (parts is ["api", "projects", "sessions", _, "cancel"]) return new JsonObject();
        return null;
    }

    public static bool IsSocket(string path) =>
        path.StartsWith("/__shell/", StringComparison.Ordinal) || path.StartsWith("/api/projects/ws/session/", StringComparison.Ordinal);

    public async Task SocketAsync(NetworkStream stream, string path, string key, string? protocol)
    {
        var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var picked = protocol is null ? "" : $"Sec-WebSocket-Protocol: {protocol}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n{picked}\r\n"));
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, SubProtocol = protocol });
        try
        {
            if (path.StartsWith("/__shell/", StringComparison.Ordinal)) await ShellAsync(socket, path["/__shell/".Length..]);
            else await ChatAsync(socket);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private Task Text(WebSocket socket, JsonObject message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, stop);

    private Task Output(WebSocket socket, string text) =>
        socket.SendAsync((byte[])[1, .. Encoding.UTF8.GetBytes(text)], WebSocketMessageType.Binary, true, stop);

    private async Task ShellAsync(WebSocket socket, string id)
    {
        var buffer = new byte[70 * 1024];
        var line = new StringBuilder();
        while (true)
        {
            var got = await socket.ReceiveAsync(buffer.AsMemory(), stop);
            if (got.MessageType == WebSocketMessageType.Close) return;
            if (got.MessageType == WebSocketMessageType.Text)
            {
                var control = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, got.Count));
                switch (control?["type"]?.ToString())
                {
                    case "open":
                        Note("shell open " + id);
                        await Text(socket, new JsonObject { ["type"] = "ready", ["session_id"] = id, ["cwd"] = "/workspace" });
                        await Output(socket, $"fake shell {id}\r\n$ ");
                        break;
                    case "ping":
                        await Text(socket, new JsonObject { ["type"] = "pong", ["timestamp"] = control["timestamp"]!.DeepClone() });
                        break;
                    case "detach": Note("shell detach " + id); break;
                    case "signal": Note("shell signal " + control["signal"]); break;
                }
                continue;
            }
            foreach (var c in Encoding.UTF8.GetString(buffer, 1, Math.Max(0, got.Count - 1)))
            {
                if (c != '\r') { line.Append(c); await Output(socket, c.ToString()); continue; }
                var command = line.ToString().Trim('\u0003');
                line.Clear();
                Note("shell input: " + command);
                if (command == "exit") { await Text(socket, new JsonObject { ["type"] = "exit", ["code"] = 0 }); return; }
                // Cut without a close frame, as a lost network would.
                if (command == "drop") { socket.Abort(); return; }
                await Output(socket, $"\r\nyou said: {command}\r\n$ ");
            }
        }
    }

    private async Task ChatAsync(WebSocket socket)
    {
        string prompt;
        int attempt;
        lock (_gate) { prompt = _prompt; attempt = ++_streams; }
        Note($"chat stream {attempt}");
        async Task Delta(string text)
        {
            await Text(socket, new JsonObject { ["type"] = "content_block_delta", ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text } });
            await Task.Delay(200, stop);
        }
        await Delta("Cloud answer to ");
        if (prompt.Contains("drop", StringComparison.Ordinal) && attempt == 1) { await Task.Delay(1000, stop); socket.Abort(); return; }
        await Delta(prompt + " ");
        await Delta("cloud-done");
        await Text(socket, new JsonObject { ["type"] = "complete" });
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop);
    }
}
