using D1V.Core.Protocol;
using D1V.Core.Voice;
using D1V.Core.Workbench;
using Xunit;

namespace D1V.Core.Tests;

/// <summary>The controller's flows with a fake recognizer, executor, pill and agent.</summary>
public sealed class VoiceControllerTests
{
    private sealed class FakeListening(IReadOnlyList<VoiceHeard> said) : IVoiceListening
    {
        public bool Finished, Disposed;
        public event Action<IReadOnlyList<VoiceHeard>>? Heard;
        public event Action<double>? Level;
        public IReadOnlyList<VoiceHeard> Current => said;
        public bool HasEnded => said.Count == 0;
        public Task<IReadOnlyList<VoiceHeard>> FinishAsync()
        {
            Finished = true;
            Heard?.Invoke(said);
            Level?.Invoke(0.5);
            return Task.FromResult(said);
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeSpeech : IVoiceSpeech
    {
        public Queue<IReadOnlyList<VoiceHeard>> Say = new();
        public List<FakeListening> Sessions = [];
        public VoiceAvailability Availability = new(["en-US", "zh-CN"], []);
        public VoiceAvailability Check(IReadOnlyList<string> languages) => Availability;
        public IVoiceListening Listen(VoiceListenRequest request)
        {
            var listening = new FakeListening(Say.TryDequeue(out var next) ? next : []);
            Sessions.Add(listening);
            return listening;
        }
    }

    private sealed class FakeExecutor : IVoiceExecutor
    {
        public List<VoiceStep> Ran = [];
        public List<string> Typed = [], Copied = [], Pressed = [];
        public Dictionary<string, string> Controls = [];
        public VoiceFront Current = new() { App = "Edge" };
        public Task<VoiceFront> FrontAsync() => Task.FromResult(Current);
        public Task<string> RunAsync(VoiceStep step) { Ran.Add(step); return Task.FromResult("ran"); }
        public Task<VoiceControlMatch?> FindControlAsync(IReadOnlyList<string> names) =>
            Task.FromResult(Controls.TryGetValue(names[0], out var found) ? new VoiceControlMatch(found, found) : null);
        public Task<string> PressAsync(VoiceControlMatch control) { Pressed.Add(control.Name); return Task.FromResult("pressed"); }
        public Task<bool> InsertAsync(string text) { Typed.Add(text); return Task.FromResult(true); }
        public void CopyText(string text) => Copied.Add(text);
    }

    private sealed class FakeHud : IVoiceHud
    {
        public List<VoiceHudState> Shown = [];
        public VoiceHudState? Now;
        public void Show(VoiceHudState state) { Shown.Add(state); Now = state; }
        public void Update(string settled, string draft) { }
        public void Level(double level) { }
        public void Hide() => Now = null;
    }

    private sealed class FakeAgent : IVoiceAgent
    {
        public List<string> Asked = [], RanSchedules = [];
        public List<(LocalScheduleRule, string)> Drafts = [];
        public bool Stopped;
        public bool IsRunning { get; set; }
        public Task<bool> AskAsync(string request, VoiceFront front, Action<VoiceAgentUpdate> update) { Asked.Add(request); return Task.FromResult(true); }
        public void Stop() => Stopped = true;
        public IReadOnlyList<(string Id, string Name)> Schedules { get; set; } = [];
        public Task<bool> RunScheduleAsync(string id) { RanSchedules.Add(id); return Task.FromResult(true); }
        public void DraftSchedule(LocalScheduleRule rule, string prompt) => Drafts.Add((rule, prompt));
    }

    private sealed class Rig
    {
        public readonly FakeSpeech Speech = new();
        public readonly FakeExecutor Executor = new();
        public readonly FakeHud Hud = new();
        public readonly FakeAgent Agent = new();
        public readonly VoiceSettings Settings = new(new InMemorySettingsStore()) { Enabled = true };
        public readonly VoiceController Voice;

        public Rig()
        {
            Voice = new VoiceController(Settings, Speech, Executor, Hud, Agent)
            {
                Apps = VoiceRouterTests.Index, ShowDelay = TimeSpan.Zero, StepPause = TimeSpan.Zero, PollEvery = TimeSpan.FromMilliseconds(2),
                SettleCommand = TimeSpan.FromMilliseconds(5), SettleSentence = TimeSpan.FromMilliseconds(5), BetweenSentences = TimeSpan.FromMilliseconds(5),
                ConfirmFor = TimeSpan.FromSeconds(30),
            };
        }

        public async Task Say(string text, double confidence = 0.9, VoiceMode mode = VoiceMode.Control)
        {
            Speech.Say.Enqueue([new VoiceHeard(text.All(char.IsAscii) ? "en-US" : "zh-CN", text, confidence)]);
            await Voice.HandleAsync(new(VoiceKeyKind.Begin, mode));
            await Voice.HandleAsync(VoiceKeyKind.End);
        }
    }

    [Fact]
    public void OffByDefault()
    {
        var settings = new VoiceSettings(new InMemorySettingsStore());
        Assert.False(settings.Enabled);
        Assert.Equal(["zh-CN", "en-US"], settings.Languages("zh-CN"));
        Assert.Equal(["en-US", "zh-CN"], settings.Languages("de-DE"));
    }

    [Fact]
    public async Task DisabledNeverOpensTheMicrophone()
    {
        var rig = new Rig();
        rig.Settings.Enabled = false;
        await rig.Say("new tab");
        await rig.Voice.HandleAsync(VoiceKeyKind.TripleTap);
        Assert.Empty(rig.Speech.Sessions);
    }

    [Fact]
    public async Task TheMicrophoneIsOpenOnlyWhileTheKeyIsHeld()
    {
        var rig = new Rig();
        rig.Speech.Say.Enqueue([new VoiceHeard("en-US", "new tab", 0.9)]);
        await rig.Voice.HandleAsync(new(VoiceKeyKind.Begin, VoiceMode.Control));
        Assert.True(rig.Voice.IsListening);
        Assert.Equal(VoiceHudPhase.Listening, rig.Hud.Now!.Phase);
        await rig.Voice.HandleAsync(VoiceKeyKind.End);
        Assert.False(rig.Voice.IsListening);
        Assert.True(rig.Speech.Sessions[0].Disposed);
        Assert.Equal(new VoiceStep.Key("ctrl+t", "New Tab"), Assert.Single(rig.Executor.Ran));
        Assert.Null(rig.Hud.Now);
    }

    [Fact]
    public async Task AnotherKeyCancelsWithoutRunning()
    {
        var rig = new Rig();
        rig.Speech.Say.Enqueue([new VoiceHeard("en-US", "new tab", 0.9)]);
        await rig.Voice.HandleAsync(new(VoiceKeyKind.Begin, VoiceMode.Control));
        await rig.Voice.HandleAsync(VoiceKeyKind.Cancel);
        await rig.Voice.HandleAsync(VoiceKeyKind.End);
        Assert.True(rig.Speech.Sessions[0].Disposed);
        Assert.Empty(rig.Executor.Ran);
    }

    [Fact]
    public async Task DictationTypesWithoutPressingEnter()
    {
        var rig = new Rig();
        await rig.Say("delete everything\nnow", mode: VoiceMode.Dictation);
        Assert.Equal("delete everything now", Assert.Single(rig.Executor.Typed));
        Assert.Empty(rig.Executor.Ran);
        rig.Executor.Current = new() { FocusIsPassword = true };
        await rig.Say("secret words", mode: VoiceMode.Dictation);
        Assert.Single(rig.Executor.Typed);
        rig.Executor.Current = new() { IsSelf = true };
        await rig.Say("hello there", mode: VoiceMode.Dictation);
        Assert.Equal("hello there", Assert.Single(rig.Executor.Copied));
    }

    [Theory]
    [InlineData("quit chrome")] [InlineData("退出")] [InlineData("click Delete")]
    public async Task DestructiveCommandsWaitForATap(string said)
    {
        var rig = new Rig();
        rig.Executor.Controls["Delete"] = "Delete";
        await rig.Say(said);
        Assert.Equal(VoiceHudPhase.Confirm, rig.Hud.Now!.Phase);
        Assert.Empty(rig.Executor.Ran);
        Assert.Empty(rig.Executor.Pressed);
        await rig.Voice.HandleAsync(VoiceKeyKind.Tap);
        Assert.Equal(1, rig.Executor.Ran.Count + rig.Executor.Pressed.Count);
    }

    [Fact]
    public async Task HandsFreeASpokenNoDropsTheQuestion()
    {
        var rig = new Rig();
        foreach (var said in new[] { "quit chrome", "cancel", "stop listening" }) rig.Speech.Say.Enqueue([new VoiceHeard("en-US", said, 0.9)]);
        await rig.Voice.HandleAsync(VoiceKeyKind.TripleTap).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(rig.Voice.IsConfirming);
        Assert.Empty(rig.Executor.Ran);
    }

    [Theory]
    [InlineData("click Allow", "Allow")] [InlineData("点击允许", "允许")] [InlineData("click all", "Always Allow")] [InlineData("click Yes", "Yes")]
    public async Task VoiceNeverApprovesByClicking(string said, string control)
    {
        var rig = new Rig();
        rig.Executor.Controls[said[(said.IndexOf(' ') + 1)..].Replace("点击", "")] = control;
        await rig.Say(said);
        await rig.Voice.HandleAsync(VoiceKeyKind.Tap);
        await rig.Say("confirm");
        Assert.Empty(rig.Executor.Pressed);
        Assert.False(rig.Voice.IsConfirming);
    }

    [Theory]
    [InlineData("press enter", true, "")] [InlineData("确认", false, "Allow")] [InlineData("press space", false, "Yes, allow")]
    public async Task VoiceNeverApprovesByKeys(string said, bool self, string focused)
    {
        var rig = new Rig();
        rig.Executor.Current = new() { IsSelf = self, Focused = focused };
        await rig.Say(said);
        Assert.Empty(rig.Executor.Ran);
        Assert.Equal(VoiceHudPhase.Failed, rig.Hud.Now!.Phase);
    }

    [Theory]
    [InlineData("press enter")] [InlineData("输入 y")] [InlineData("发送")]
    public async Task VoiceNeverAnswersATerminalPrompt(string said)
    {
        var rig = new Rig();
        rig.Executor.Current = new() { IsTerminal = true };
        await rig.Say(said);
        Assert.Empty(rig.Executor.Ran);
    }

    [Fact]
    public async Task AnUnreadableFocusStopsEnter()
    {
        var rig = new Rig();
        rig.Executor.Current = new() { FocusUnknown = true };
        await rig.Say("press enter");
        Assert.Empty(rig.Executor.Ran);
    }

    [Fact]
    public async Task DoubtfulWordsAreNotRun()
    {
        var rig = new Rig();
        await rig.Say("mute", confidence: 0.05);
        await rig.Say("静音", confidence: 0.1);
        await rig.Say("summarize this page for me", confidence: 0.25);
        Assert.Empty(rig.Executor.Ran);
        Assert.Empty(rig.Agent.Asked);
    }

    [Fact]
    public async Task EverythingElseGoesToTheAgentUnlessTurnedOff()
    {
        var rig = new Rig();
        await rig.Say("summarize this page for me");
        await rig.Say("Coffeehouse");
        Assert.Equal("summarize this page for me", Assert.Single(rig.Agent.Asked));
        rig.Settings.HandsToAgent = false;
        await rig.Say("summarize this page for me");
        Assert.Single(rig.Agent.Asked);
        rig.Agent.IsRunning = true;
        rig.Voice.DoubleEscape();
        Assert.True(rig.Agent.Stopped);
    }

    [Fact]
    public async Task SchedulesRunAndDraft()
    {
        var rig = new Rig();
        rig.Agent.Schedules = [("7", "测试")];
        await rig.Say("运行测试");
        await rig.Say("每天早上九点总结代码改动");
        Assert.Equal("7", Assert.Single(rig.Agent.RanSchedules));
        Assert.Single(rig.Agent.Drafts);
    }

    [Theory]
    [InlineData(VoiceProblem.NoRecognizer, "ms-settings:speech")]
    [InlineData(VoiceProblem.MicrophoneDenied, "ms-settings:privacy-microphone")]
    [InlineData(VoiceProblem.NoMicrophone, "ms-settings:sound")]
    public async Task ProblemsSayWhereToFixThem(VoiceProblem problem, string uri)
    {
        var rig = new Rig();
        rig.Speech.Availability = new([], ["zh-CN"], problem);
        await rig.Voice.HandleAsync(new(VoiceKeyKind.Begin, VoiceMode.Dictation));
        Assert.Equal(uri, rig.Hud.Now!.SettingsUri);
        Assert.False(rig.Voice.IsListening);
    }

    [Fact]
    public async Task HandsFreeListensUntilTurnedOff()
    {
        var rig = new Rig();
        rig.Speech.Say.Enqueue([new VoiceHeard("en-US", "new tab", 0.9)]);
        rig.Speech.Say.Enqueue([new VoiceHeard("en-US", "quit chrome", 0.9)]);
        rig.Speech.Say.Enqueue([new VoiceHeard("en-US", "yes", 0.9)]);
        rig.Speech.Say.Enqueue([new VoiceHeard("en-US", "stop listening", 0.9)]);
        var loop = rig.Voice.HandleAsync(VoiceKeyKind.TripleTap);
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(rig.Voice.IsContinuous);
        Assert.False(rig.Voice.IsListening);
        Assert.Equal(2, rig.Executor.Ran.Count);
        Assert.All(rig.Speech.Sessions, s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task TurningOffClosesTheMicrophone()
    {
        var rig = new Rig();
        await rig.Voice.HandleAsync(new(VoiceKeyKind.Begin, VoiceMode.Dictation));
        rig.Voice.TurnOff();
        Assert.False(rig.Voice.IsListening);
        Assert.True(rig.Speech.Sessions[0].Disposed);
    }
}
