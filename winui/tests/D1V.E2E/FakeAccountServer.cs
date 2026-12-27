using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using D1V.Core.Account;

namespace D1V.E2E;

/// <summary>
/// D1V.Core's <see cref="DemoAccountBackend"/> (the account routes in the real shapes, fake tokens)
/// served over HTTP on 127.0.0.1, so the real app can sign in against it with
/// <c>D1V_API_BASE_URL=http://127.0.0.1:&lt;port&gt;</c>. Nothing here is a real credential.
/// Test-only control routes: <c>GET /__test/revoke</c> revokes the demo account's sessions (the app
/// then sees an expired session), <c>GET /__test/calls</c> lists the requests seen so far.
/// It also stands in for the Cloud Computer relay (<c>D1V_RELAY_URL</c>): it registers the computer and
/// holds its WebSocket open, answering pings. No device ever connects.
/// </summary>
public sealed class FakeAccountServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();

    public DemoAccountBackend Backend { get; } = new();
    /// <summary>Cloud shells and the project chat.</summary>
    internal FakeCloud Cloud { get; }

    /// <summary>Stands in for the hosted (PAI) models in every project's environment; a closed port unless given.</summary>
    private readonly string _modelBaseUrl;

    public FakeAccountServer(int port = 0, string? modelBaseUrl = null)
    {
        _modelBaseUrl = modelBaseUrl ?? "http://127.0.0.1:9/v1";
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Cloud = new FakeCloud(() => BaseUrl, _stop.Token);
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>The computers holding a relay connection now.</summary>
    public int RelayConnections => _relayConnections;
    private int _relayConnections;

    /// <summary>The relay out of reach: it drops the connections it holds and answers 503 to new ones.</summary>
    public bool RelayDown
    {
        get => _relayDown.IsCancellationRequested;
        set
        {
            if (value) _relayDown.Cancel();
            else if (_relayDown.IsCancellationRequested) _relayDown = new CancellationTokenSource();
        }
    }
    private CancellationTokenSource _relayDown = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var (head, body) = await ReadAsync(stream);
            if (head.Length == 0) return;
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            var target = parts.Length > 1 ? parts[1] : "/";
            if (target.StartsWith("/__test/", StringComparison.Ordinal))
            {
                var text = target switch
                {
                    "/__test/revoke" => Revoke(),
                    "/__test/calls" => string.Join("\n", Backend.Calls),
                    "/__test/cloud" => string.Join("\n", Cloud.Log),
                    _ => "unknown",
                };
                await WriteAsync(stream, 200, "text/plain", Encoding.UTF8.GetBytes(text));
                return;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            var method = parts[0].ToUpperInvariant() switch
            {
                "POST" => AccountHttpMethod.Post,
                "PUT" => AccountHttpMethod.Put,
                "PATCH" => AccountHttpMethod.Patch,
                "DELETE" => AccountHttpMethod.Delete,
                _ => AccountHttpMethod.Get,
            };
            if (RelayDown && target is "/v1/hosts" or "/v1/host")
            {
                await WriteAsync(stream, 503, "application/json", "{\"error\":\"down\"}"u8.ToArray());
                return;
            }
            if (target == "/v1/hosts" && method == AccountHttpMethod.Post)
            {
                // The relay takes the account from the user token, as the backend names it.
                var who = await Backend.SendAsync(new(AccountHttpMethod.Get, new Uri(BaseUrl + "/api/user/info"), headers, null, TimeSpan.FromSeconds(30)));
                var account = who.Status == 200 ? JsonNode.Parse(who.Body)?["data"]?["id"]?.ToString() : null;
                Console.WriteLine($"relay: register -> {(account is null ? 401 : 200)}");
                await WriteAsync(stream, account is null ? 401 : 200, "application/json", Encoding.UTF8.GetBytes(account is null
                    ? "{\"error\":\"unauthorized\"}"
                    : $"{{\"host_token\":\"hst_{account}_fake\",\"account_id\":\"{account}\"}}"));
                return;
            }
            if (target == "/v1/host" && headers.TryGetValue("Sec-WebSocket-Key", out var key))
            {
                await HoldRelayAsync(stream, key);
                return;
            }
            var path = target.Split('?')[0];
            if (FakeCloud.IsSocket(path) && headers.TryGetValue("Sec-WebSocket-Key", out var socketKey))
            {
                headers.TryGetValue("Sec-WebSocket-Protocol", out var protocol);
                await Cloud.SocketAsync(stream, path, socketKey, protocol);
                return;
            }
            if (Cloud.Rest(parts[0].ToUpperInvariant(), path, body) is { } data)
            {
                Console.WriteLine($"{parts[0]} {path} -> 200");
                await WriteAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(new JsonObject { ["code"] = 0, ["msg"] = "ok", ["data"] = data }.ToJsonString()));
                return;
            }
            if (path == "/api/user/login") Console.WriteLine($"   login body: {Encoding.UTF8.GetString(body)}"); // demo account and code only
            var request = new AccountHttpRequest(method, new Uri(BaseUrl + target), headers, body.Length == 0 ? null : body, TimeSpan.FromSeconds(30));
            AccountHttpResponse response;
            try { response = await Backend.SendAsync(request); }
            catch (AccountTransportException) { return; }
            Console.WriteLine($"{parts[0]} {target.Split('?')[0]} -> {response.Status}");
            await WriteAsync(stream, response.Status, "application/json", Localize(target.Split('?')[0], response.Body));
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
    }

    /// <summary>
    /// The demo backend's create answer names an unreachable PAI host and its .env export names none, which
    /// d1vd reads as the real one. Both must name the local stand-in.
    /// </summary>
    private byte[] Localize(string path, byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        // The export sits in the API's {code, msg, data} envelope.
        if (path.EndsWith("/env-vars/export", StringComparison.Ordinal) && JsonNode.Parse(text) is JsonObject answer
            && answer["data"] is JsonObject export && export["content"] is { } content)
        {
            export["content"] = $"{content.GetValue<string>()}\nD1V_PAI_BASE_URL={_modelBaseUrl}\n";
            return Encoding.UTF8.GetBytes(answer.ToJsonString());
        }
        return Encoding.UTF8.GetBytes(text.Replace("https://pai.example.invalid/v1", _modelBaseUrl, StringComparison.Ordinal));
    }

    /// <summary>The computer's relay connection: each "ping" gets its "pong", until it closes.</summary>
    private async Task HoldRelayAsync(NetworkStream stream, string key)
    {
        var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
        Interlocked.Increment(ref _relayConnections);
        Console.WriteLine("relay: computer connected");
        using var socket = System.Net.WebSockets.WebSocket.CreateFromStream(stream, new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true });
        using var held = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _relayDown.Token);
        try
        {
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var got = await socket.ReceiveAsync(buffer.AsMemory(), held.Token);
                if (got.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                if (Encoding.UTF8.GetString(buffer, 0, got.Count) == "ping")
                    await socket.SendAsync("pong"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Text, true, _stop.Token);
            }
        }
        catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or OperationCanceledException or IOException) { }
        finally
        {
            Interlocked.Decrement(ref _relayConnections);
            Console.WriteLine("relay: computer disconnected");
        }
    }

    private string Revoke()
    {
        Backend.RevokeSessions(DemoAccountBackend.DemoEmail);
        return "revoked";
    }

    private static async Task<(string Head, byte[] Body)> ReadAsync(NetworkStream stream)
    {
        var buffer = new List<byte>();
        var chunk = new byte[8192];
        while (true)
        {
            var n = await stream.ReadAsync(chunk);
            if (n == 0) return ("", []);
            buffer.AddRange(chunk.AsSpan(0, n).ToArray());
            var all = buffer.ToArray();
            var end = -1;
            for (var i = 0; i + 4 <= all.Length; i++)
                if (all[i] == '\r' && all[i + 1] == '\n' && all[i + 2] == '\r' && all[i + 3] == '\n') { end = i; break; }
            if (end < 0) continue;
            var head = Encoding.UTF8.GetString(all, 0, end);
            var length = 0;
            foreach (var line in head.Split("\r\n"))
                if (line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
            if (all.Length >= end + 4 + length) return (head, all.AsSpan(end + 4, length).ToArray());
        }
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string type, byte[] body)
    {
        var head = $"HTTP/1.1 {status} {(status < 400 ? "OK" : "Error")}\r\ncontent-type: {type}\r\ncontent-length: {body.Length}\r\nconnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
