using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using D1V.Core.Account;
using D1V.Core.Cloud.Chat;
using D1V.Core.Workbench;
using D1V.Workbench.Cloud;
using D1V.Workbench.Cloud.Areas.Chat;

namespace D1V.Workbench.Tests;

/// <summary>The chat's behavior against a fake backend and a fake socket (ChatStore.swift).</summary>
public sealed class CloudChatModelTests
{
    /// <summary>Answers by path; records what was sent.</summary>
    private sealed class Backend : IAccountHttp
    {
        public List<string> Sent { get; } = [];
        public List<string> Bodies { get; } = [];
        public Dictionary<string, Queue<string>> Data { get; } = [];
        private static readonly Dictionary<string, string> Defaults = new()
        {
            ["/history"] = "[]",
            ["/sessions/active"] = "null",
            ["/api/workspace/status"] = """{"workspace_ready":true}""",
            ["/api/workspace/discover"] = """{"workspace_ready":true}""",
            ["/api/model-config"] = """{"model":"a","available_models":[{"id":"a","name":"A"},{"id":"b","name":"B"}]}""",
            ["/sessions/execute"] = """{"session_id":"s1","turn_id":"t1"}""",
            ["/cancel"] = "null",
            ["/api/upload/pic"] = "\"https://img.example.com/1.jpg\"",
        };

        public void Next(string suffix, string envelope) => (Data.TryGetValue(suffix, out var q) ? q : Data[suffix] = new()).Enqueue(envelope);
        public void NextData(string suffix, string data) => Next(suffix, Ok(data));
        private static string Ok(string data) => $$"""{"code":0,"msg":"ok","data":{{data}}}""";
        public int Count(string suffix) => Sent.Count(s => s.EndsWith(suffix, StringComparison.Ordinal));

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            var path = request.Url.AbsolutePath;
            Sent.Add(request.Method + " " + path);
            if (request.Body is { } body) Bodies.Add(Encoding.UTF8.GetString(body));
            var key = Defaults.Keys.First(k => path.EndsWith(k, StringComparison.Ordinal));
            var answer = Data.TryGetValue(key, out var queue) && queue.Count > 0 ? queue.Dequeue() : Ok(Defaults[key]);
            return Task.FromResult(new AccountHttpResponse(200, Encoding.UTF8.GetBytes(answer)));
        }
    }

    /// <summary>One channel per connection: the test writes frames and closes or breaks it.</summary>
    private sealed class Stream : IChatStream
    {
        public List<Channel<string>> Connections { get; } = [];
        public Channel<string> Last => Connections[^1];

        public async IAsyncEnumerable<JsonElement> FramesAsync(string sessionId, string? websocketUrl, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Continues the reader on the writing thread, so it reaches the Pump at once, not by way of the thread pool.
            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
            Connections.Add(channel);
            await foreach (var text in channel.Reader.ReadAllAsync(cancellationToken))
                yield return ChatJson.Parse(text)!.Value;
        }

        public void Send(string json) => Last.Writer.TryWrite(json);
        public void Break(ChatStreamFailure failure = ChatStreamFailure.Disconnected) => Last.Writer.Complete(new ChatStreamException(failure));
    }

    /// <summary>A single thread, as the UI's: continuations run when <see cref="Run"/> pumps them.</summary>
    private sealed class Pump : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void Run()
        {
            var quiet = 0;
            while (quiet < 5)
            {
                if (_queue.TryDequeue(out var work)) { work.Item1(work.Item2); quiet = 0; }
                else { Thread.Sleep(2); quiet++; }
            }
        }
    }

    private sealed class Clock
    {
        private readonly List<(TimeSpan Span, TaskCompletionSource Done)> _waits = [];

        public Task Delay(TimeSpan span, CancellationToken token)
        {
            var done = new TaskCompletionSource();
            token.Register(() => done.TrySetCanceled());
            _waits.Add((span, done));
            return done.Task;
        }

        /// <summary>Ends every wait of up to <paramref name="seconds"/>.</summary>
        public void Elapse(double seconds)
        {
            foreach (var wait in _waits.Where(w => w.Span.TotalSeconds <= seconds).ToList())
            {
                _waits.Remove(wait);
                wait.Done.TrySetResult();
            }
        }
    }

    private sealed class Chat : IDisposable
    {
        private readonly SynchronizationContext? _before = SynchronizationContext.Current;
        public Pump Pump { get; } = new();
        public Backend Backend { get; } = new();
        public Stream Stream { get; } = new();
        public Clock Clock { get; } = new();
        public InMemorySettingsStore Settings { get; } = new();
        public bool CanUse { get; set; } = true;
        public int PlanRefreshes;
        public ChatSessionModel Model { get; }

        public Chat(Action<Backend>? prepare = null)
        {
            SynchronizationContext.SetSynchronizationContext(Pump);
            prepare?.Invoke(Backend);
            var client = new AccountApiClient(Backend, new Uri("http://127.0.0.1:9/")) { Token = "test-token" };
            Model = new ChatSessionModel("p1", new ChatApi(client, Backend), Stream, Settings, new ChatHost
            {
                CanUseWorkspace = () => CanUse,
                RefreshPlan = () => PlanRefreshes++,
                Delay = Clock.Delay,
            });
        }

        public Chat Start()
        {
            Model.Attach();
            Pump.Run();
            return this;
        }

        public void Send(string text)
        {
            Model.Draft = text;
            Model.Send();
            Pump.Run();
        }

        public void Frame(string json)
        {
            Stream.Send(json);
            Pump.Run();
        }

        public void Elapse(double seconds)
        {
            Clock.Elapse(seconds);
            Pump.Run();
        }

        public void Dispose() => SynchronizationContext.SetSynchronizationContext(_before);
    }

    private const string Delta = """{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hi"}}""";

    [Fact]
    public void SendStreamsAndFinishes()
    {
        using var chat = new Chat().Start();
        Assert.Equal(ChatHistoryPhase.Loaded, chat.Model.HistoryPhase);
        Assert.Equal(["A", "B"], chat.Model.Models.Select(m => m.Name));
        chat.Send("hello");
        Assert.True(chat.Model.IsRunning);
        Assert.True(chat.Model.CanStop);
        Assert.Equal("", chat.Model.Draft);
        Assert.Equal(ChatDelivery.Sent, chat.Model.Messages[0].Delivery);
        chat.Frame(Delta);
        chat.Elapse(0.05);
        Assert.Equal(ChatConnection.Connected, chat.Model.Connection);
        Assert.Equal("Hi", chat.Model.Messages[^1].Texts.Single());
        chat.Frame("""{"type":"complete"}""");
        Assert.False(chat.Model.IsRunning);
    }

    [Fact]
    public void PromptsQueueWhileTheAgentWorksAndGoOutAfterIt()
    {
        using var chat = new Chat().Start();
        chat.Send("one");
        chat.Send("two");
        Assert.Equal("two", Assert.Single(chat.Model.Outbox).Text);
        Assert.Equal(1, chat.Backend.Count("/sessions/execute"));
        chat.Frame("""{"type":"complete"}""");
        Assert.Empty(chat.Model.Outbox);
        Assert.Equal(2, chat.Backend.Count("/sessions/execute"));
        Assert.Contains("\"session_type\":\"continue\"", chat.Backend.Bodies.Last());
    }

    [Fact]
    public void ADroppedStreamReconnectsThenIsLostAndCanBeRetried()
    {
        using var chat = new Chat().Start();
        chat.Send("hello");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            chat.Stream.Break();
            chat.Pump.Run();
            chat.Elapse(4);
            Assert.Equal(ChatConnection.Reconnecting, chat.Model.Connection);
            Assert.Equal(attempt + 1, chat.Stream.Connections.Count);
        }
        chat.Stream.Break();
        chat.Pump.Run();
        Assert.Equal(ChatConnection.Lost, chat.Model.Connection);
        Assert.False(chat.Model.IsRunning);

        chat.Backend.NextData("/history", """[{"id":1,"direction":"user","message_type":"prompt","message_text":"hello","created_at":"2099-01-01T00:00:00","payload":{"session_id":"s1"}}]""");
        chat.Backend.NextData("/sessions/active", """{"session_id":"s1","status":"running"}""");
        chat.Model.Reconnect();
        chat.Pump.Run();
        Assert.True(chat.Model.IsRunning);
        Assert.Equal(5, chat.Stream.Connections.Count);
    }

    [Fact]
    public void ARefusedStreamIsNotRetried()
    {
        using var chat = new Chat().Start();
        chat.Send("hello");
        chat.Stream.Break(ChatStreamFailure.Rejected);
        chat.Pump.Run();
        Assert.Equal(ChatConnection.Lost, chat.Model.Connection);
        Assert.Single(chat.Stream.Connections);
    }

    [Fact]
    public void StopCancelsAndDoesNotWaitForeverForTheServer()
    {
        using var chat = new Chat().Start();
        chat.Send("hello");
        chat.Model.Stop();
        chat.Pump.Run();
        Assert.True(chat.Model.IsStopping);
        Assert.Equal(1, chat.Backend.Count("/cancel"));
        chat.Elapse(4);
        Assert.False(chat.Model.IsRunning);
        Assert.IsType<CancelledContent>(chat.Model.Messages[^1].Contents[0]);
    }

    [Fact]
    public void AFailedPromptKeepsItsImagesAndCanBeSentAgain()
    {
        using var chat = new Chat().Start();
        chat.Backend.Next("/sessions/execute", """{"code":500,"msg":"Server busy","data":null}""");
        Assert.True(chat.Model.AddAttachment([1], "a.jpg", "image/jpeg"));
        chat.Send("look");
        var failed = chat.Model.Messages[0];
        Assert.Equal(ChatDelivery.Failed, failed.Delivery);
        Assert.Equal("Server busy", chat.Model.Notice);
        Assert.Single(chat.Model.SentImages(failed.Id));
        chat.Model.Retry(failed.Id);
        chat.Pump.Run();
        Assert.Equal(ChatDelivery.Sent, Assert.Single(chat.Model.Messages).Delivery);
        Assert.Equal(2, chat.Backend.Count("/api/upload/pic"));
        Assert.Contains("![image](https://img.example.com/1.jpg)", chat.Backend.Bodies.Last());
    }

    [Fact]
    public void AStartingWorkspaceQueuesTheDraftAndSendsItWhenReady()
    {
        using var chat = new Chat(b =>
        {
            b.NextData("/api/workspace/status", """{"status":"PENDING"}""");
            b.NextData("/api/workspace/discover", """{"status":"PENDING"}""");
        }).Start();
        Assert.Equal(WorkspacePhase.Starting, chat.Model.WorkspacePhase);
        chat.Send("build");
        Assert.Single(chat.Model.Outbox);
        chat.Elapse(3);
        Assert.Equal(WorkspacePhase.Ready, chat.Model.WorkspacePhase);
        Assert.Empty(chat.Model.Outbox);
        Assert.Equal(1, chat.Backend.Count("/api/workspace/discover"));
        Assert.Equal(1, chat.Backend.Count("/sessions/execute"));
    }

    [Fact]
    public void UsedUpHoursStopSendingButKeepTheDraft()
    {
        using var chat = new Chat(b => b.Next("/api/workspace/status", """{"code":40302,"msg":"no hours","data":null}""")).Start();
        Assert.True(chat.Model.HoursExhausted);
        Assert.Equal(1, chat.PlanRefreshes);
        chat.Model.Draft = "later";
        Assert.False(chat.Model.CanSend);
        Assert.Equal("later", chat.Settings.Get(ChatSessionModel.DraftKey("p1")));
        chat.Model.EntitlementChanged();
        chat.Pump.Run();
        Assert.False(chat.Model.HoursExhausted);
        Assert.True(chat.Model.CanSend);
    }

    [Fact]
    public void LeavingThePageClosesTheSocketAndReturningReattaches()
    {
        using var chat = new Chat().Start();
        chat.Send("hello");
        chat.Model.Detach();
        chat.Pump.Run();
        chat.Backend.NextData("/sessions/active", """{"session_id":"s1","status":"running"}""");
        chat.Model.Attach();
        chat.Pump.Run();
        Assert.Equal(2, chat.Stream.Connections.Count);
        Assert.True(chat.Model.IsRunning);
    }

    [Fact]
    public void APromptSentWhileThePageIsAwayOpensNoSocketUntilItReturns()
    {
        using var chat = new Chat().Start();
        chat.Model.Draft = "hello";
        chat.Model.Detach();
        chat.Model.Send();
        chat.Pump.Run();
        Assert.Equal(1, chat.Backend.Count("/sessions/execute"));
        Assert.Empty(chat.Stream.Connections);
        chat.Backend.NextData("/sessions/active", """{"session_id":"s1","status":"running"}""");
        chat.Model.Attach();
        chat.Pump.Run();
        Assert.Single(chat.Stream.Connections);
    }

    [Fact]
    public void AModelTheServerRefusesIsPutBack()
    {
        using var chat = new Chat().Start();
        chat.Backend.Next("/api/model-config", """{"code":500,"msg":"no","data":null}""");
        chat.Model.SelectModel("b");
        chat.Pump.Run();
        Assert.Equal("a", chat.Model.SelectedModelId);
        Assert.Equal("no", chat.Model.Notice);
    }

    [Fact]
    public void ToolCallsFoldIntoOneRow()
    {
        ToolContent Call(string id) => new(new ToolCall(id, "Bash", """{"command":"ls\nrm"}""", ToolStatus.Done));
        var at = DateTimeOffset.UnixEpoch;
        var rows = ChatRows.From(
        [
            new ChatMessage("1", ChatRole.Assistant, at, [Call("a")]),
            new ChatMessage("2", ChatRole.Assistant, at, [Call("b"), new TextContent("done")]),
        ]);
        Assert.Equal(2, Assert.IsType<ToolsRow>(rows[0]).Calls.Count);
        Assert.Equal("ls", ToolSummary.Subtitle(((ToolsRow)rows[0]).Calls[0]));
    }

    [Fact]
    public void BothLanguagesHaveTheSameChatStrings()
    {
        var english = CloudStrings.Table("en-US").Keys.Where(k => k.StartsWith("Chat_", StringComparison.Ordinal)).Order().ToList();
        Assert.NotEmpty(english);
        Assert.Equal(english, CloudStrings.Table("zh-Hans").Keys.Where(k => k.StartsWith("Chat_", StringComparison.Ordinal)).Order().ToList());
    }
}
