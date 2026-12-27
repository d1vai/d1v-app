using System.Text;
using System.Text.Json;
using D1V.Core.Account;
using D1V.Core.Cloud.Chat;

namespace D1V.Core.Tests;

/// <summary>Chat parsing and stream folding (the Mac's behavior), the chat calls and the socket, all against fakes.</summary>
public sealed class CloudChatTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<AccountHttpRequest> Requests { get; } = [];
        public Queue<(int Status, string Body)> Answers { get; } = new();

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var (status, body) = Answers.Dequeue();
            return Task.FromResult(new AccountHttpResponse(status, Encoding.UTF8.GetBytes(body)));
        }

        public void Ok(string data) => Answers.Enqueue((200, $$"""{"code":0,"msg":"ok","data":{{data}}}"""));
    }

    private static readonly Uri Base = new("http://127.0.0.1:9/");

    private static (ChatApi Api, FakeHttp Http) Make()
    {
        var http = new FakeHttp();
        return (new ChatApi(new AccountApiClient(http, Base) { Token = "test-token" }, http), http);
    }

    private static JsonElement Json(string text) => ChatJson.Parse(text)!.Value;
    private static string Sent(AccountHttpRequest r) => $"{r.Method} {r.Url.PathAndQuery}";

    [Fact]
    public async Task HistoryOrdersRowsOfOneSecondByIdAndPagesBackWithTheServersTimestamp()
    {
        var (api, http) = Make();
        http.Ok("""
            {"items":[{"id":12,"direction":"agent","created_at":"2026-12-01T08:00:00","message_text":"b"},
                      {"id":9,"direction":"user","created_at":"2026-12-01T08:00:00","message_text":"a"}, 5]}
            """);
        var entries = await api.HistoryAsync("p 1");
        Assert.Equal(["9", "12"], entries.Select(e => e.Id));
        Assert.Equal("Get /api/projects/p%201/history?include_payload=true&limit=60&message_type=all", Sent(http.Requests[0]));
        http.Ok("[]");
        await api.HistoryAsync("p1", entries[0]);
        Assert.Contains("before_id=9&before_ts=2026-12-01T08%3A00%3A00&", http.Requests[1].Url.Query);
    }

    [Fact]
    public async Task ExecuteSendsTheMacsBodyAndReadsTheHandoff()
    {
        var (api, http) = Make();
        http.Ok("""{"session":{"session_id":"s1","websocket_url":"/ws/x"},"turn_id":"t1","context_handoff":{"mode":"trimmed"}}""");
        var response = await api.ExecuteAsync("p1", new ExecuteSessionRequest("hi", null, " ", ChatEngine.Claude));
        Assert.Equal(("s1", "/ws/x", "t1", ContextNotice.Condensed), (response.SessionId, response.WebSocketUrl, response.TurnId, response.Notice));
        var body = Json(Encoding.UTF8.GetString(http.Requests[0].Body!));
        Assert.Equal("claude", body.At("engine").Text());
        Assert.True(body.At("session_type").IsNull());
        Assert.True(body.At("model").IsNull());
        http.Ok("""{"session_id":"s1"}""");
        await api.ExecuteAsync("p1", new ExecuteSessionRequest("more", "s1", "m", ChatEngine.Codex));
        var again = Json(Encoding.UTF8.GetString(http.Requests[1].Body!));
        Assert.Equal(("continue", "s1", "m", "codex"), (again.At("session_type").Text(), again.At("session_id").Text(), again.At("model").Text(), again.At("engine").Text()));
    }

    [Fact]
    public async Task UsedUpHoursAreTheirOwnKind()
    {
        var (api, http) = Make();
        http.Answers.Enqueue((200, """{"code":40302,"msg":"no hours","data":null}"""));
        var error = await Assert.ThrowsAsync<AccountApiException>(() => api.DiscoverWorkspaceAsync("p1"));
        Assert.Equal(AccountErrorKind.WorkspaceHoursExhausted, error.Kind);
    }

    [Fact]
    public async Task UploadIsMultipartWithTheToken()
    {
        var (api, http) = Make();
        http.Ok("\"https://img.example.com/a.jpg\"");
        Assert.Equal("https://img.example.com/a.jpg", await api.UploadImageAsync([1, 2, 3], "a\"b.jpg", "image/jpeg"));
        var request = http.Requests[0];
        Assert.Equal("Post /api/upload/pic", Sent(request));
        Assert.True(request.HasAuthorization);
        Assert.StartsWith("multipart/form-data; boundary=d1v-", request.Headers["Content-Type"]);
        Assert.Contains("name=\"file\"; filename=\"a%22b.jpg\"", Encoding.Latin1.GetString(request.Body!));
        Assert.DoesNotContain("test-token", request.ToString());
    }

    [Theory]
    [InlineData(null, "wss://api.d1v.ai/api/projects/ws/session/s1?token=t")]
    [InlineData("/ws/other?a=1", "wss://api.d1v.ai/ws/other?a=1&token=t")]
    [InlineData("https://ws.d1v.ai/live", "wss://ws.d1v.ai/live?token=t")]
    [InlineData("wss://api.d1v.ai/live?token=server", "wss://api.d1v.ai/live?token=server")]
    // Never hands the token to another host, or over plain text.
    [InlineData("wss://evil.example.com/x", "wss://api.d1v.ai/api/projects/ws/session/s1?token=t")]
    [InlineData("ws://api.d1v.ai/x", "wss://api.d1v.ai/api/projects/ws/session/s1?token=t")]
    [InlineData("wss://evild1v.ai/x", "wss://api.d1v.ai/api/projects/ws/session/s1?token=t")]
    public void SocketAddress(string? server, string expected) =>
        Assert.Equal(expected, ChatSocket.Url(new Uri("https://api.d1v.ai"), "s1", "t", server).AbsoluteUri);

    private sealed class FakeConnector(int? close, params string?[] messages) : IChatConnector, IChatConnection
    {
        private int _next;
        public Uri? Url { get; private set; }
        public int? CloseCode => close;

        public Task<IChatConnection> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            Url = url;
            return Task.FromResult<IChatConnection>(this);
        }

        public Task<string?> ReceiveAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_next < messages.Length ? messages[_next++] : null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(1000, null)]
    [InlineData(4401, ChatStreamFailure.Rejected)]
    [InlineData(4404, ChatStreamFailure.Rejected)]
    [InlineData(1011, ChatStreamFailure.Disconnected)]
    public async Task SocketCloseCodes(int code, ChatStreamFailure? expected)
    {
        var connector = new FakeConnector(code, """{"type":"complete"}""", "not json");
        var socket = new ChatSocket(new AccountApiClient(new FakeHttp(), Base) { Token = "test-token" }, connector);
        var frames = 0;
        ChatStreamFailure? failure = null;
        try
        {
            await foreach (var _ in socket.FramesAsync("s1", null, default)) frames++;
        }
        catch (ChatStreamException e)
        {
            failure = e.Failure;
            Assert.DoesNotContain("test-token", e.ToString());
        }
        Assert.Equal((1, expected), (frames, failure));
        Assert.Equal("ws://127.0.0.1:9/api/projects/ws/session/s1?token=test-token", connector.Url!.AbsoluteUri);
    }

    [Fact]
    public void DeltasGrowOneMessageAndTheWholeMessageReplacesIt()
    {
        var t = new ChatTranscript();
        t.BeginRun("t1");
        t.Apply(Json("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hel"}}"""));
        t.Apply(Json("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"lo"}}"""));
        Assert.Equal("Hello", Assert.IsType<TextContent>(Assert.Single(t.Messages).Contents[0]).Text);
        t.Apply(Json("""{"type":"assistant","message":{"id":"m1","role":"assistant","content":[{"type":"text","text":"Hello!"}]}}"""));
        Assert.Equal("Hello!", Assert.IsType<TextContent>(Assert.Single(t.Messages).Contents[0]).Text);
        // Another turn's frame is ignored.
        t.Apply(Json("""{"type":"assistant","turn_id":"other","message":{"content":[{"type":"text","text":"stray"}]}}"""));
        Assert.Single(t.Messages);
    }

    [Fact]
    public void ToolResultsJoinTheirCallAndTheRunEnds()
    {
        var t = new ChatTranscript();
        t.Apply(Json("""{"type":"assistant","message":{"id":"m1","content":[{"type":"tool_use","id":"u1","name":"Bash","input":{"command":"ls"}}]}}"""));
        t.Apply(Json("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"u1","content":"a.txt","is_error":true}]}}"""));
        var call = Assert.IsType<ToolContent>(Assert.Single(t.Messages).Contents[0]).Call;
        Assert.Equal((ToolStatus.Error, "a.txt"), (call.Status, call.Output));
        var events = t.Apply(Json("""{"type":"result","result":"Done","duration_ms":1200}"""));
        Assert.Equal(ChatEventKind.Finished, Assert.Single(events).Kind);
        // After the end only git and deployment frames count.
        Assert.Empty(t.Apply(Json("""{"type":"assistant","message":{"content":[{"type":"text","text":"late"}]}}""")));
        t.Apply(Json("""{"type":"git_commit","message":"fix","files":["a"]}"""));
        Assert.IsType<GitCommitContent>(t.Messages[^1].Contents[0]);
    }

    [Fact]
    public void OneDeploymentCardAndRepeatedFramesAreDropped()
    {
        var t = new ChatTranscript();
        var start = Json("""{"type":"deployment_start","session_id":"s"}""");
        t.Apply(start);
        t.Apply(start);
        t.Apply(Json("""{"type":"deployment_complete","session_id":"s","payload":{"vercel_url":"a.vercel.app"}}"""));
        t.Apply(Json("""{"type":"deployment_start","session_id":"other"}"""));
        var status = Assert.IsType<DeploymentContent>(Assert.Single(t.Messages).Contents[0]).Status;
        Assert.Equal((DeploymentPhase.Succeeded, "a.vercel.app"), (status.Phase, status.Url));
    }

    [Fact]
    public void HistorySplitsAttachmentsHidesBookkeepingAndKeepsUnsentPrompts()
    {
        var at = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        ChatHistoryEntry Row(string id, string direction, string type, string text, string payload = "null") =>
            new(id, direction, at) { MessageType = type, MessageText = text, Payload = Json(payload) };
        var messages = ChatPayloadParser.PrepareHistory(
        [
            Row("1", "user", "prompt", "look\n\n![image](https://x.example.com/a.png)", """{"turn_id":"t1","session_id":"s1"}"""),
            Row("2", "system", "system", "boot"),
            Row("3", "agent", "assistant", "Sure", """{"type":"assistant","turn_id":"t1","message":{"content":[{"type":"text","text":"Sure"}]}}"""),
            Row("4", "agent", "result", "Sure", """{"type":"result","turn_id":"t1","result":"Sure"}"""),
        ]);
        Assert.Equal(2, messages.Count);
        Assert.Equal("look", messages[0].Texts.Single());
        Assert.Equal(["https://x.example.com/a.png"], messages[0].Attachments);
        var failed = new ChatMessage("user-local-1", ChatRole.User, at.AddMinutes(20), [new TextContent("again")], Delivery: ChatDelivery.Failed);
        Assert.Equal("user-local-1", ChatPayloadParser.MergeRefreshedHistory(messages, [failed])[^1].Id);
    }

    [Fact]
    public void WorkspacePhasesAndModelNames()
    {
        WorkspacePhase Phase(string json) => WorkspaceState.Read(Json(json)).Phase;
        Assert.Equal(WorkspacePhase.Ready, Phase("""{"ip":"10.0.0.1","port":80,"status":"PENDING"}"""));
        Assert.Equal(WorkspacePhase.Starting, Phase("""{"status":"PENDING"}"""));
        Assert.Equal(WorkspacePhase.HoursExhausted, Phase("""{"error_code":"workspace_hours_exhausted"}"""));
        var model = new ChatModel("vendor/fast-model-free", "Fast");
        Assert.Equal(("fast-model", true), (model.DisplayName, model.IsFreeTier));
        Assert.Equal(ChatEngine.Codex, ChatEngines.FromStored(null));
    }
}
