using System.Net;
using System.Net.Sockets;
using D1V.Core.Account;

namespace D1V.Core.Tests;

/// <summary>
/// The real HTTP stack (HttpClientAccountHttp) against the fake backend served on 127.0.0.1,
/// with the base URL taken from <c>D1V_API_BASE_URL</c>'s rule: headers, bodies, status codes
/// and the 401 → refresh path go over a socket. Nothing leaves this machine.
/// </summary>
public sealed class AccountHttpTests
{
    /// <summary>Serves a <see cref="DemoAccountBackend"/> over HTTP on a free loopback port.</summary>
    private sealed class LoopbackBackend : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public readonly List<(string Method, string Path, string? Authorization, string? UserAgent)> Seen = [];

        public LoopbackBackend(DemoAccountBackend backend)
        {
            Backend = backend;
            (_listener, var url) = Loopback.Listen("127.0.0.1");
            BaseUrl = new Uri(url);
            _loop = Task.Run(LoopAsync);
        }

        public DemoAccountBackend Backend { get; }
        public Uri BaseUrl { get; }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(() => HandleAsync(context));
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            var request = context.Request;
            lock (Seen) Seen.Add((request.HttpMethod, request.Url!.AbsolutePath, request.Headers["Authorization"], request.UserAgent));
            byte[]? body = null;
            if (request.HasEntityBody)
            {
                using var buffer = new MemoryStream();
                await request.InputStream.CopyToAsync(buffer);
                body = buffer.ToArray();
            }
            var headers = request.Headers.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => request.Headers[k]!, StringComparer.OrdinalIgnoreCase);
            var method = request.HttpMethod == "POST" ? AccountHttpMethod.Post : AccountHttpMethod.Get;
            var response = await Backend.SendAsync(new AccountHttpRequest(method, request.Url!, headers, body, TimeSpan.FromSeconds(5)));
            context.Response.StatusCode = response.Status;
            if (response.Status == 302)
            {
                context.Response.RedirectLocation = System.Text.Json.JsonDocument.Parse(response.Body).RootElement.GetString();
            }
            else
            {
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(response.Body);
            }
            context.Response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            _listener.Close();
            try { await _loop; } catch (Exception) { }
        }
    }

    [Fact]
    public async Task SignsInAndRefreshesOverRealHttp()
    {
        await using var server = new LoopbackBackend(new DemoAccountBackend());
        var baseUrl = AccountApiClient.ResolveBaseUrl(name => name == AccountApiClient.BaseUrlVariable ? server.BaseUrl.AbsoluteUri : null);
        Assert.Equal(server.BaseUrl, baseUrl);
        using var http = new HttpClientAccountHttp();
        var log = new CapturingAccountLog();
        var api = new AccountApiClient(http, baseUrl, () => "en", log);
        Assert.False(api.IsProduction);

        await api.SendVerificationCodeAsync(DemoAccountBackend.DemoEmail);
        var token = await api.LoginWithCodeAsync(DemoAccountBackend.DemoEmail, DemoAccountBackend.DemoCode);
        api.Token = token;
        Assert.Equal("Avery", (await api.UserInfoAsync()).DisplayName);
        Assert.Equal(AccountPlan.Build, (await api.MembershipAsync()).Plan);

        // A 401 over the wire: one quiet refresh, then the request succeeds with the new token.
        server.Backend.Failures["/api/user/info"] = new Queue<int>([401]);
        Assert.Equal(DemoAccountBackend.DemoEmail, (await api.UserInfoAsync()).Email);
        Assert.NotEqual(token, api.Token);
        Assert.Equal(1, server.Backend.CallCount("POST /api/user/token/refresh"));

        lock (server.Seen)
        {
            Assert.All(server.Seen, s => Assert.StartsWith("d1vai_app", s.UserAgent));
            // No credentials on the public sign-in endpoints.
            Assert.All(server.Seen.Where(s => s.Path.StartsWith("/api/user/login", StringComparison.Ordinal) || s.Path == "/api/user/verify-code"), s => Assert.Null(s.Authorization));
            Assert.Contains(server.Seen, s => s.Path == "/api/user/info" && s.Authorization == "Bearer " + api.Token);
        }
        log.AssertClean(token, api.Token);
    }

    [Fact]
    public async Task AnUnreachableServerIsATransportErrorNotASignOut()
    {
        // Bound and never listening: connections are refused, and no parallel test run can take the port meanwhile.
        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)closed.LocalEndPoint!).Port;
        using var http = new HttpClientAccountHttp();
        var api = new AccountApiClient(http, new Uri($"http://127.0.0.1:{port}/")) { Token = new DemoAccountBackend().MintToken() };
        var invalid = 0;
        api.SessionInvalid += () => invalid++;
        bool? reachable = null;
        api.Reachability += r => reachable = r;
        var error = await Assert.ThrowsAsync<AccountApiException>(() => api.UserInfoAsync());
        Assert.Equal(AccountErrorKind.Transport, error.Kind);
        Assert.False(reachable);
        Assert.Equal(0, invalid);
        Assert.NotNull(api.Token);
    }
}
