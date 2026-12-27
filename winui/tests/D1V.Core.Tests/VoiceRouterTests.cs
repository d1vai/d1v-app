using D1V.Core.Localization;
using D1V.Core.Protocol;
using D1V.Core.Voice;
using Xunit;

namespace D1V.Core.Tests;

/// <summary>Ported from apple/D1VTests/VoiceCommandRouterTests.swift, with Windows' chords.</summary>
public sealed class VoiceRouterTests
{
    private static VoiceApp App(string name, string id) => new(name, id, id + ".lnk");

    internal static readonly VoiceAppIndex Index = new(new (VoiceApp, IReadOnlyList<string>)[]
    {
        (App("WeChat", "wechat"), ["WeChat", "微信"]), (App("Google Chrome", "chrome"), ["Google Chrome"]), (App("Microsoft Edge", "edge"), ["Microsoft Edge"]),
        (App("Calculator", "calc"), ["Calculator", "计算器"]), (App("Settings", "settings"), ["Settings", "设置"]),
        (App("Visual Studio Code", "code"), ["Visual Studio Code"]), (App("Notepad", "notepad"), ["Notepad", "记事本"]),
        (App("Terminal", "wt"), ["Terminal", "终端"]), (App("File Explorer", "explorer"), ["File Explorer", "文件资源管理器"]),
        (App("网易云音乐", "cloudmusic"), ["cloudmusic", "网易云音乐"]), (App("微信读书", "weread"), ["微信读书"]),
    });

    private static VoiceContext Context(bool agentRunning = false) => new() { AgentRunning = agentRunning, App = Index.Find };

    private static IReadOnlyList<VoiceStep>? Steps(string text, bool agentRunning = false) =>
        VoiceCommandRouter.Route(text, Context(agentRunning)) is VoiceIntent.Local local ? local.Steps : null;

    private static void AssertSteps(string text, params VoiceStep[] steps) => Assert.True(Steps(text)?.SequenceEqual(steps) == true,
        $"{text}: {string.Join(", ", Steps(text)?.Select(s => s.ToString()) ?? ["agent"])}");

    private static string? Key(string text) => Steps(text) is [VoiceStep.Key key] ? key.Chord : null;
    private static string? AppId(string text) => Steps(text) is [VoiceStep.OpenApp open] ? open.App.Id : null;
    private static string? Url(string text) => Steps(text) is [VoiceStep.OpenUrl open] ? open.Url : null;

    [Theory]
    [InlineData("关闭窗口", "ctrl+w")] [InlineData("请关闭当前标签页", "ctrl+w")] [InlineData("Close tab", "ctrl+w")] [InlineData("close the window", "ctrl+w")]
    [InlineData("新建标签页", "ctrl+t")] [InlineData("New tab.", "ctrl+t")] [InlineData("重新打开标签页", "ctrl+shift+t")] [InlineData("下一个标签页", "ctrl+tab")]
    [InlineData("previous tab", "ctrl+shift+tab")] [InlineData("全屏", "f11")] [InlineData("切换应用", "alt+tab")] [InlineData("刷新一下", "ctrl+r")]
    [InlineData("返回上一页", "alt+left")] [InlineData("go forward", "alt+right")] [InlineData("放大一点", "ctrl+=")] [InlineData("zoom out", "ctrl+-")]
    [InlineData("全选", "ctrl+a")] [InlineData("copy", "ctrl+c")] [InlineData("粘贴", "ctrl+v")] [InlineData("撤回", "ctrl+z")] [InlineData("redo", "ctrl+y")]
    [InlineData("保存一下", "ctrl+s")] [InlineData("发送", "return")] [InlineData("delete", "backspace")] [InlineData("取消", "escape")]
    [InlineData("截图", "win+printscreen")] [InlineData("区域截图", "win+shift+s")] [InlineData("show desktop", "win+d")] [InlineData("下一页", "pagedown")]
    [InlineData("滚到顶部", "ctrl+home")] [InlineData("scroll to the bottom", "ctrl+end")]
    [InlineData("按 command s", "ctrl+s")] [InlineData("press control shift p", "ctrl+shift+p")] [InlineData("按回车", "return")] [InlineData("按 f5", "f5")]
    [InlineData("按control回车", "ctrl+return")]
    public void Shortcuts(string said, string chord) => Assert.Equal(chord, Key(said));

    [Fact]
    public void WindowStepsThatAreNotKeys()
    {
        AssertSteps("帮我最小化窗口", new VoiceStep.Minimize());
        AssertSteps("lock screen", new VoiceStep.LockScreen());
        Assert.True(VoiceCommandRouter.Phrases.Count > 300);
    }

    [Fact]
    public void ScrollingVolumeBrightnessAndMedia()
    {
        AssertSteps("向下滚动", new VoiceStep.Scroll(VoiceDirection.Down, 3));
        AssertSteps("Scroll up.", new VoiceStep.Scroll(VoiceDirection.Up, 3));
        AssertSteps("向下滚动三次", new VoiceStep.Scroll(VoiceDirection.Down, 9));
        AssertSteps("scroll down 4 times", new VoiceStep.Scroll(VoiceDirection.Down, 12));
        AssertSteps("向下滚一屏", new VoiceStep.Scroll(VoiceDirection.Down, 8));
        Assert.Null(Steps("向下滚动直到看到评论区"));
        AssertSteps("把音量调大一点", new VoiceStep.Volume(VoiceVolumeKind.Up));
        AssertSteps("turn the volume down", new VoiceStep.Volume(VoiceVolumeKind.Down));
        AssertSteps("mute", new VoiceStep.Volume(VoiceVolumeKind.Mute));
        AssertSteps("把音量调到五十", new VoiceStep.Volume(VoiceVolumeKind.Set, 50));
        AssertSteps("音量设为百分之二十五", new VoiceStep.Volume(VoiceVolumeKind.Set, 25));
        AssertSteps("set volume to 30", new VoiceStep.Volume(VoiceVolumeKind.Set, 30));
        AssertSteps("音量调到一百二十", new VoiceStep.Volume(VoiceVolumeKind.Set, 100));
        AssertSteps("亮度调高", new VoiceStep.Brightness(true));
        AssertSteps("把亮度调暗一点", new VoiceStep.Brightness(false));
        AssertSteps("暂停", new VoiceStep.Media(VoiceMediaKind.PlayPause));
        AssertSteps("next song", new VoiceStep.Media(VoiceMediaKind.Next));
        Assert.Equal(25, VoiceCommandRouter.Number("二十五"));
        Assert.Equal(100, VoiceCommandRouter.Number("一百"));
        Assert.Equal(50, VoiceCommandRouter.Number("fifty percent"));
        Assert.Null(VoiceCommandRouter.Number("调大"));
    }

    [Theory]
    [InlineData("打开微信。", "wechat")] [InlineData("帮我打开一下微信", "wechat")] [InlineData("启动计算器", "calc")] [InlineData("Open Chrome", "chrome")]
    [InlineData("打开谷歌浏览器", "chrome")] [InlineData("打开设置", "settings")] [InlineData("launch vs code", "code")] [InlineData("打开 visual studio", "code")]
    [InlineData("打开终端", "wt")] [InlineData("打开文件管理器", "explorer")] [InlineData("打开网易云", "cloudmusic")] [InlineData("打开微信读书", "weread")]
    [InlineData("打开记事本", "notepad")]
    public void OpensApps(string said, string id) => Assert.Equal(id, AppId(said));

    [Fact]
    public void QuittingApps()
    {
        Assert.IsType<VoiceStep.QuitApp>(Assert.Single(Steps("退出微信")!));
        Assert.IsType<VoiceStep.QuitApp>(Assert.Single(Steps("quit chrome")!));
        Assert.Equal("alt+f4", Key("退出"));
        Assert.Null(Steps("打开 Photoshop"));
    }

    [Theory]
    [InlineData("打开百度", "https://www.baidu.com")] [InlineData("打开B站", "https://www.bilibili.com")] [InlineData("打开 github.com", "https://github.com")]
    [InlineData("打开 d1v 点 ai", "https://d1v.ai")] [InlineData("打开 https://example.com/path?q=1", "https://example.com/path?q=1")]
    [InlineData("搜索天气预报", "https://www.google.com/search?q=%E5%A4%A9%E6%B0%94%E9%A2%84%E6%8A%A5")]
    [InlineData("百度一下北京天气", "https://www.baidu.com/s?wd=%E5%8C%97%E4%BA%AC%E5%A4%A9%E6%B0%94")]
    [InlineData("在 youtube 上搜索 lofi", "https://www.youtube.com/results?search_query=lofi")]
    [InlineData("在B站搜索猫", "https://search.bilibili.com/all?keyword=%E7%8C%AB")]
    [InlineData("search github for swift argument parser", "https://github.com/search?q=swift%20argument%20parser")]
    [InlineData("search cats on youtube", "https://www.youtube.com/results?search_query=cats")]
    [InlineData("search a&b=c", "https://www.google.com/search?q=a%26b%3Dc")]
    public void SitesAndSearches(string said, string url) => Assert.Equal(url, Url(said));

    [Fact]
    public void AddressesAreOnlyAddresses()
    {
        Assert.Null(VoiceSites.Address("readme.md"));
        Assert.Null(VoiceSites.Address("-rf.com"));
        Assert.Null(VoiceSites.Address("微信"));
    }

    [Fact]
    public void TypingAndClicking()
    {
        AssertSteps("输入你好，世界", new VoiceStep.Type("你好，世界"));
        AssertSteps("type Hello, then goodbye", new VoiceStep.Type("Hello, then goodbye"));
        AssertSteps("请输入 abc@example.com", new VoiceStep.Type("abc@example.com"));
        Assert.Null(Steps("输入"));
        AssertSteps("点击登录按钮", new VoiceStep.Click("登录"));
        AssertSteps("click the Submit button", new VoiceStep.Click("Submit"));
        AssertSteps("press Cancel", new VoiceStep.Click("Cancel"));
        Assert.Equal(["seven", "7"], VoiceCommandRouter.ClickNames("seven"));
        Assert.Equal(["七", "7"], VoiceCommandRouter.ClickNames("七"));
        Assert.Equal(["Sign In"], VoiceCommandRouter.ClickNames("Sign In"));
    }

    [Fact]
    public void ChainsAgentAndStop()
    {
        AssertSteps("全选然后复制", new VoiceStep.Key("ctrl+a", "Select All"), new VoiceStep.Key("ctrl+c", "Copy"));
        AssertSteps("select all and then copy", new VoiceStep.Key("ctrl+a", "Select All"), new VoiceStep.Key("ctrl+c", "Copy"));
        Assert.Equal(4, Steps("复制，新建标签页，粘贴，回车")!.Count);
        Assert.Equal(2, Steps("打开微信然后全屏")!.Count);
        foreach (var request in new[] { "把这个表格里的数据整理成图表", "打开微信然后给张三发消息说我晚点到", "summarize this page for me",
                     "find the cheapest flight to Tokyo next week and book it", "关闭所有没用的标签页", "write an email to my boss about the delay" })
            Assert.IsType<VoiceIntent.Agent>(VoiceCommandRouter.Route(request, Context()));
        Assert.IsType<VoiceIntent.Empty>(VoiceCommandRouter.Route("  。 ", Context()));
        Assert.IsType<VoiceStep.StopAgent>(Assert.Single(Steps("停止", agentRunning: true)!));
        Assert.Null(Steps("停止"));
    }

    [Fact]
    public void NearAndMisheardCommands()
    {
        Assert.Equal(Key("page down"), Key("play down"));
        Assert.Equal(Key("next tab"), Key("next time"));
        Assert.Equal(Key("new tab"), Key("new tap"));
        Assert.Equal("ctrl+c", Key("Coffee"));
        Assert.Equal("pagedown", Key("向爷爷"));
        foreach (var no in new[] { "coffee", "please", "new app", "summarize this page", "帮我整理表格", "next time remind me", "clothes tab" })
            Assert.Null(VoiceCommandRouter.Near(no));
    }

    /// <summary>Homophones and Traditional characters come from ICU (Windows' icu.dll, the Mac's libicucore).</summary>
    [Fact]
    public void HomophonesAndTraditionalChinese()
    {
        if (!VoiceText.IsAvailable) return;
        Assert.Equal("wechat", AppId("打开威信"));
        Assert.Equal("calc", AppId("打开计算其"));
        Assert.Equal("wechat", AppId("打開微信"));
        Assert.Equal(Key("下一个标签页"), Key("向一个标签页"));
        Assert.Equal(Key("放大"), Key("胖大"));
        Assert.Equal(Key("上一个标签页"), Key("上一个标签也"));
        Assert.Equal("ctrl+w", Key("關閉視窗"));
        Assert.Equal("ctrl+t", Key("新建分頁"));
        AssertSteps("向下捲動", new VoiceStep.Scroll(VoiceDirection.Down, 3));
        AssertSteps("靜音", new VoiceStep.Volume(VoiceVolumeKind.Mute));
        AssertSteps("點擊登入", new VoiceStep.Click("登入"));
    }

    [Fact]
    public void AnswersStopWordsAndRequests()
    {
        Assert.True(VoiceCommandRouter.Answer("Yes."));
        Assert.False(VoiceCommandRouter.Answer("取消"));
        Assert.Null(VoiceCommandRouter.Answer("打开微信"));
        Assert.True(VoiceCommandRouter.IsStopListening("Stop listening"));
        Assert.False(VoiceCommandRouter.IsStopListening("stop"));
        Assert.False(VoiceCommandRouter.IsRequest("Coffee"));
        Assert.False(VoiceCommandRouter.IsRequest("咖啡"));
        Assert.True(VoiceCommandRouter.IsRequest("帮我整理表格"));
    }

    [Fact]
    public void Gestures()
    {
        var hold = new VoiceHoldRecognizer();
        VoiceKeyOutput Down(double t) => hold.Hotkey(true, t);
        VoiceKeyOutput Up(double t) => hold.Hotkey(false, t);
        VoiceKeyOutput Tap(double t) { Down(t); return Up(t + 0.08); }
        Assert.Equal(new VoiceKeyOutput(VoiceKeyKind.Begin, VoiceMode.Dictation), Down(10));
        Assert.Equal(VoiceKeyKind.End, Up(12).Kind);
        Assert.Equal(VoiceKeyKind.Tap, Tap(20).Kind);
        Assert.Equal(VoiceMode.Control, Down(20.8).Mode);
        Up(23);
        Assert.Equal(VoiceKeyKind.Tap, Tap(30).Kind);
        Assert.Equal(VoiceKeyKind.Tap, Tap(30.3).Kind);
        Assert.Equal(VoiceKeyKind.TripleTap, Tap(30.6).Kind);
        Down(40);
        Assert.Equal(VoiceKeyKind.Cancel, hold.OtherKey().Kind);
        Assert.Equal(VoiceKeyKind.None, Up(43).Kind);
        hold.MaximumHold = 10;
        Down(50);
        Assert.Equal(VoiceKeyKind.None, hold.Tick(55).Kind);
        Assert.Equal(VoiceKeyKind.End, hold.Tick(60.5).Kind);
        var escape = new VoiceDoubleEscape();
        Assert.False(escape.Escape(0));
        Assert.True(escape.Escape(0.3));
        Assert.False(escape.Escape(2));
    }

    [Fact]
    public void LanguageChoiceAndSafety()
    {
        VoiceHeard en = new("en-US", "new tab", 0.9), zh = new("zh-CN", "扭太", 0.3);
        Assert.Equal(en, VoiceLanguageChoice.Pick([zh, en], t => t == "new tab"));
        Assert.True(VoiceLanguageChoice.IsTooDoubtfulToRun(new("en-US", "mute", 0.05)));
        Assert.False(VoiceLanguageChoice.IsTooDoubtfulToRun(new("zh-CN", "静音", 0.05)));
        Assert.Equal("zh-CN", VoiceLanguageChoice.PickDictation([new("en-US", "when you say", 0.2), new("zh-CN", "我们开会", 0.7)])!.Language);
        Assert.Equal("开会，明天", VoiceTranscript.Join("开会", "明天"));
        Assert.Equal("hello. World", VoiceTranscript.Join("hello.", "World"));

        foreach (var label in new[] { "删除", "Send", "立即支付", "Empty Trash" }) Assert.NotNull(VoiceSafety.Confirmation(new VoiceStep.Click(label)));
        Assert.Null(VoiceSafety.Confirmation(new VoiceStep.Click("登录")));
        Assert.Null(VoiceSafety.Confirmation(new VoiceStep.Key("ctrl+w", "Close")));
        foreach (var label in new[] { "Allow", "Always Allow", "Approve plan", "允许", "始终允许", "Yes", "是" }) Assert.True(VoiceSafety.IsApproval(label), label);
        foreach (var label in new[] { "Cancel", "Deny", "Sign In", "Eyes", "是否" }) Assert.False(VoiceSafety.IsApproval(label), label);
    }

    [Fact]
    public void SpokenSchedules()
    {
        var names = new[] { ("1", "测试"), ("2", "Daily report") };
        Assert.Equal(new VoiceScheduleCommand.Run("1", "测试"), VoiceScheduleCommand.Match("运行一下测试任务。", names));
        Assert.Equal(new VoiceScheduleCommand.Run("2", "Daily report"), VoiceScheduleCommand.Match("run daily report", names));
        var every = Assert.IsType<VoiceScheduleCommand.Draft>(VoiceScheduleCommand.Match("每隔半小时检查一下构建", names));
        Assert.Equal(new LocalScheduleRule.Every(30), every.Rule);
        Assert.Equal("检查一下构建", every.Prompt);
        var daily = Assert.IsType<VoiceScheduleCommand.Draft>(VoiceScheduleCommand.Match("帮我每天下午三点半总结代码改动", names));
        var rule = Assert.IsType<LocalScheduleRule.Daily>(daily.Rule);
        Assert.Equal((15, 30, 0), (rule.Hour, rule.Minute, rule.Weekdays.Count));
        var english = Assert.IsType<VoiceScheduleCommand.Draft>(VoiceScheduleCommand.Match("every weekday at 9 pm, run the tests", names));
        Assert.Equal(5, Assert.IsType<LocalScheduleRule.Daily>(english.Rule).Weekdays.Count);
        Assert.Null(VoiceScheduleCommand.Match("运行一下", names));
        Assert.Null(VoiceScheduleCommand.Match("每1分钟提醒我喝水", names));
    }

    [Fact]
    public void VoiceSessionsAreKeptOutOfProjects()
    {
        static LocalSessionInfo Session(string id, string title, string? parent = null, long updated = 0, bool archived = false) => new()
        {
            Id = id, Title = title, Cwd = "/tmp", ParentId = parent, State = archived ? LocalSessionState.Archived : LocalSessionState.Idle, Model = "m", UpdatedAt = updated,
        };
        var sessions = new[] { Session("a", "Voice Control", updated: 10), Session("b", "语音控制", updated: 30), Session("c", "Fix", updated: 50),
            Session("d", "Voice Control", updated: 40, archived: true), Session("sub", "Weather", parent: "a") };
        Assert.Equal("a", VoiceSession.Current(sessions, "a")!.Id);
        Assert.Equal("b", VoiceSession.Current(sessions, "gone")!.Id);
        Assert.Null(VoiceSession.Current(sessions, ""));
        Assert.Equal(["c"], VoiceSession.Listed(sessions, null).Select(s => s.Id));
    }

    [Fact]
    public void EveryVoiceStringHasChinese()
    {
        foreach (var key in VoiceCommandRouter.Phrases.Values.SelectMany(s => s).OfType<VoiceStep.Key>().Select(k => k.Name).Where(n => !n.Contains('+')).Distinct())
            Assert.True(L.Has("zh-Hans", key), key);
        foreach (var key in new[] { VoiceSafety.ApprovalReason, VoiceSafety.SelfReason, VoiceSafety.PasswordReason, VoiceSafety.TerminalReason, VoiceSafety.UnknownReason }) Assert.True(L.Has("zh-Hans", key), key);
    }
}
