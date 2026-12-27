using System.Text;
using System.Threading.Channels;
using D1V.Core.Account;
using D1V.Core.Cloud.Shells;
using D1V.Core.Store;

namespace D1V.Core.Tests;

/// <summary>The terminal protocol and one shell's life, over a fake HTTP handler and a fake socket.</summary>
public sealed class CloudTerminalShellTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<string> Requests { get; } = [];
        public string Address { get; set; } = "wss://shell.example.com/ws";

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            lock (Requests) Requests.Add($"{request.Method} {request.Url.AbsolutePath}");
            var data = $$"""{"session_id":"s1","websocket_url":"{{Address}}","connection_ticket":"tick","cwd":"/w"}""";
            return Task.FromResult(new AccountHttpResponse(200, Encoding.UTF8.GetBytes($$"""{"code":0,"msg":"ok","data":{{data}}}""")));
        }
    }

    private sealed class FakeSocket : ITerminalSocket
    {
        private readonly Channel<SocketMessage?> _incoming = Channel.CreateUnbounded<SocketMessage?>();
        public List<string> Sent { get; } = [];
        public Uri? Url { get; private set; }

        public Task<string?> ConnectAsync(Uri url, string subprotocol, CancellationToken ct)
        {
            Url = url;
            return Task.FromResult<string?>(subprotocol);
        }

        public Task SendAsync(SocketMessage message, CancellationToken ct)
        {
            lock (Sent) Sent.Add(message.IsBinary ? "bytes:" + Encoding.UTF8.GetString(message.Data, 1, message.Data.Length - 1) : Encoding.UTF8.GetString(message.Data));
            return Task.CompletedTask;
        }

        public async Task<SocketMessage?> ReceiveAsync(CancellationToken ct) => await _incoming.Reader.ReadAsync(ct);
        public void Control(string json) => _incoming.Writer.TryWrite(new SocketMessage(false, Encoding.UTF8.GetBytes(json)));
        public void Output(string text) => _incoming.Writer.TryWrite(new SocketMessage(true, [1, .. Encoding.UTF8.GetBytes(text)]));
        public void Drop() => _incoming.Writer.TryWrite(null);
        public bool Has(string part) { lock (Sent) return Sent.Any(s => s.Contains(part)); }
        public void Dispose() { }
    }

    private sealed class ImmediateUi : IUiDispatcher
    {
        public bool HasThreadAccess => true;
        public void Post(Action action) => action();
    }

    private static (RemoteShell Shell, FakeHttp Http, List<FakeSocket> Sockets) Make()
    {
        var http = new FakeHttp();
        var client = new AccountApiClient(http, new Uri("http://127.0.0.1:9/")) { Token = "test-token" };
        var sockets = new List<FakeSocket>();
        var shell = new RemoteShell(new ShellSessionsApi(client), () =>
        {
            var socket = new FakeSocket();
            lock (sockets) sockets.Add(socket);
            return socket;
        }, new ImmediateUi(), "p1", "Shop", new ShellTiming { BaseDelay = TimeSpan.FromMilliseconds(1) });
        return (shell, http, sockets);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    private static async Task<FakeSocket> Ready(RemoteShell shell, List<FakeSocket> sockets, int index)
    {
        await Until(() => sockets.Count > index && sockets[index].Has("\"open\""));
        sockets[index].Control("""{"type":"ready","session_id":"s1","cwd":"/home"}""");
        await Until(() => shell.Phase == ShellPhase.Ready);
        return sockets[index];
    }

    [Fact]
    public async Task OpensTypesAndPrints()
    {
        var (shell, http, sockets) = Make();
        var printed = new StringBuilder();
        shell.Output += data => { lock (printed) printed.Append(Encoding.UTF8.GetString(data.Span)); };
        await shell.StartAsync();
        var socket = await Ready(shell, sockets, 0);
        Assert.Equal("Post /api/projects/p1/shell-sessions", http.Requests[0]);
        Assert.Equal("wss://shell.example.com/ws?ticket=tick", socket.Url!.AbsoluteUri);
        shell.Write("ls"u8);
        socket.Output("hello");
        await Until(() => socket.Has("bytes:ls") && printed.ToString() == "hello");
        Assert.Equal("/home", shell.Cwd);
    }

    [Fact]
    public async Task ADroppedSocketReconnectsWithAFreshTicket()
    {
        var (shell, http, sockets) = Make();
        await shell.StartAsync();
        (await Ready(shell, sockets, 0)).Drop();
        await Ready(shell, sockets, 1);
        Assert.Contains("Post /api/shell-sessions/s1/ticket", http.Requests);
    }

    [Fact]
    public async Task DetachKeepsTheShellAndEndClosesIt()
    {
        var (shell, http, sockets) = Make();
        await shell.StartAsync();
        var socket = await Ready(shell, sockets, 0);
        shell.Detach();
        await Until(() => socket.Has("\"detach\""));
        Assert.Equal(ShellPhase.Detached, shell.Phase);
        Assert.DoesNotContain("Delete /api/shell-sessions/s1", http.Requests);
        await shell.EndAsync();
        Assert.Equal(ShellPhase.Ended, shell.Phase);
        Assert.Contains("Delete /api/shell-sessions/s1", http.Requests);
    }

    [Fact]
    public async Task AbandonSendsNothing()
    {
        var (shell, http, sockets) = Make();
        await shell.StartAsync();
        await Ready(shell, sockets, 0);
        shell.Abandon();
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task AnInsecureAddressIsRefused()
    {
        var (shell, http, sockets) = Make();
        http.Address = "ws://shell.example.com/ws";
        await shell.StartAsync();
        Assert.Equal((ShellPhase.Failed, ShellFailure.Insecure), (shell.Phase, shell.Failure));
        Assert.Empty(sockets);
    }

    [Fact]
    public void TheTicketStaysOutOfToString() =>
        Assert.DoesNotContain("tick", new ShellConnection("s1", "wss://a/ws", "tick").ToString());

    [Theory]
    [InlineData("""{"type":"ready","session_id":"s","cwd":"/"}""", true)]
    [InlineData("""{"type":"exit","code":1}""", true)]
    [InlineData("""{"type":"nope"}""", false)]
    [InlineData("[]", false)]
    [InlineData("x", false)]
    public void OnlyKnownControlMessagesAreRead(string frame, bool known) => Assert.Equal(known, TerminalWire.Control(frame) is not null);

    [Fact]
    public void LargeInputIsSplit()
    {
        var frames = TerminalWire.InputFrames(new byte[TerminalWire.MaxPayload + 1]);
        Assert.Equal([TerminalWire.MaxPayload + 1, 2], frames.Select(f => f.Length));
    }

    [Theory]
    [InlineData("ws://127.0.0.1:1/ws", true, true)]
    [InlineData("ws://127.0.0.1:1/ws", false, false)]
    [InlineData("https://a.example.com/ws", true, false)]
    [InlineData("wss://u:p@a.example.com/ws", false, false)]
    public void SocketAddressesAreChecked(string address, bool localhost, bool accepted) =>
        Assert.Equal(accepted, TerminalWire.SocketUrl(address, "t", localhost) is not null);
}
