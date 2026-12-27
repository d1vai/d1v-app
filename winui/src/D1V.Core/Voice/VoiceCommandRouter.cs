using System.Text;
using System.Text.RegularExpressions;

namespace D1V.Core.Voice;

/// <summary>
/// Turns a transcript into steps when it is a command it knows exactly, in Chinese or English,
/// and leaves everything else to the agent. Pure and fast: no model, no I/O.
/// A port of VoiceCommandRouter.swift.
///
/// Order: the whole sentence as one command; else its parts ("打开微信然后全屏") when every
/// part is a command; else the agent. Commands with free text (type, search) take the rest of
/// the sentence, so their text is never split.
/// </summary>
public static class VoiceCommandRouter
{
    /// <summary>Longer sentences are requests, not commands (free-text commands excepted).</summary>
    private const int MaxCommandLength = 60;

    public static VoiceIntent Route(string transcript, VoiceContext? context = null)
    {
        context ??= new VoiceContext();
        var text = Clean(transcript);
        if (text.Length == 0) return new VoiceIntent.Empty();
        if (FreeText(text) is { } free) return new VoiceIntent.Local(free);
        var parts = Split(text);
        if (parts.Count > 1)
        {
            var all = new List<VoiceStep>();
            foreach (var part in parts)
            {
                if (Single(part, context) is not { } some) { all.Clear(); break; }
                all.AddRange(some);
            }
            if (all.Count > 0) return new VoiceIntent.Local(all);
        }
        if (Single(text, context) is { } steps) return new VoiceIntent.Local(steps);
        // Traditional characters and Taiwan's words for the same things, once more as Simplified.
        var simplified = Simplified(text);
        if (simplified != text && Route(simplified, context) is VoiceIntent.Local converted) return converted;
        // Nearly a command: one word or syllable off, as recognizers mishear short phrases.
        if (Near(simplified) is { } near) return new VoiceIntent.Local(near);
        return new VoiceIntent.Agent(text);
    }

    // MARK: Nearly a command

    private sealed record NearEntry(bool Chinese, string[] Units, IReadOnlyList<VoiceStep> Steps);

    private static bool IsChinese(string text) => text.Any(c => c >= '\u4e00' && c <= '\u9fff');

    /// <summary>Words for English, the sound of each character for Chinese.</summary>
    private static string[] Units(string text, bool chinese) => chinese
        ? text.Where(c => !char.IsWhiteSpace(c)).Select(c => VoiceText.Sound(c.ToString())).ToArray()
        : text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The commands a near match may land on: nothing that sends, deletes, closes or quits.</summary>
    private static IReadOnlyList<NearEntry>? _nearEntries;

    private static IReadOnlyList<NearEntry> NearEntries => _nearEntries ??= Built.Names.Select(entry =>
    {
        foreach (var step in entry.Steps)
        {
            if (VoiceSafety.Confirmation(step) is not null) return null;
            if (step is VoiceStep.Key k && (k.Chord.Contains("return") || k.Chord.Contains("backspace") || k.Chord is "alt+f4" or "ctrl+w")) return null;
        }
        var chinese = IsChinese(entry.Name);
        var parts = Units(Core(entry.Name), chinese);
        return parts.Length >= 2 ? new NearEntry(chinese, parts, entry.Steps) : null;
    }).OfType<NearEntry>().ToList();

    private static int Distance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var previous = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var current = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = current;
            }
        }
        return row[b.Length];
    }

    private static bool Same(IReadOnlyList<VoiceStep> a, IReadOnlyList<VoiceStep> b) => a.SequenceEqual(b);

    /// <summary>
    /// The command <paramref name="text"/> is one word (English) or one syllable (Chinese) away
    /// from, when exactly one command is that close: "play down" is "page down", "胖大" is "放大".
    /// Single words are left alone; too many words sound alike.
    /// </summary>
    public static IReadOnlyList<VoiceStep>? Near(string text)
    {
        var said = Core(text);
        if (said.Length > 24) return null;
        var chinese = IsChinese(said);
        var parts = Units(said, chinese);
        if (parts.Length < 2) return null;
        (int Score, IReadOnlyList<VoiceStep> Steps)? best = null;
        var tied = false;
        foreach (var entry in NearEntries)
        {
            if (entry.Chinese != chinese || entry.Units.Length != parts.Length) continue;
            var differing = parts.Zip(entry.Units).Where(p => p.First != p.Second).ToArray();
            // The same sounds written with other characters ("标签也" for "标签页"): nothing is nearer.
            if (chinese && differing.Length == 0)
            {
                if (best is null || best.Value.Score > -2) { best = (-2, entry.Steps); tied = false; }
                else if (!Same(entry.Steps, best.Value.Steps)) tied = true;
                continue;
            }
            if (differing.Length != 1) continue;
            var (heard, meant) = differing[0];
            var off = Distance(heard, meant);
            var sameStart = heard.Length > 0 && meant.Length > 0 && heard[0] == meant[0];
            var allowed = chinese
                ? (parts.Length >= 3 ? off <= 2 || sameStart : off <= 1)
                : Math.Min(heard.Length, meant.Length) >= 3 && (off <= 2 || (off <= 3 && sameStart));
            if (!allowed) continue;
            // The same first sound counts for half a letter: "向" is nearer "下" than "上".
            var score = off * 2 - (sameStart ? 1 : 0);
            if (best is null || score < best.Value.Score) { best = (score, entry.Steps); tied = false; }
            else if (score == best.Value.Score && !Same(entry.Steps, best.Value.Steps)) tied = true;
        }
        return tied ? null : best?.Steps;
    }

    // MARK: Answers

    /// <summary>A spoken yes or no to "… ? confirm", or null when it is neither.</summary>
    public static bool? Answer(string text)
    {
        var phrase = PhraseKey(text);
        if (phrase is "确认" or "确定" or "是" or "是的" or "好" or "好的" or "对" or "可以" or "执行" or "yes" or "confirm" or "ok" or "okay" or "doit" or "sure" or "goahead") return true;
        if (phrase is "取消" or "不" or "不要" or "不用" or "算了" or "别" or "no" or "cancel" or "nevermind" or "dont" or "don’t" or "stop") return false;
        return null;
    }

    /// <summary>Words that turn hands-free voice control off.</summary>
    public static bool IsStopListening(string text) => PhraseKey(text) is "停止语音控制" or "关闭语音控制" or "退出语音控制" or "结束语音控制" or "停止聆听" or "别听了"
        or "不用听了" or "stoplistening" or "stopvoicecontrol" or "turnoffvoicecontrol" or "voicecontroloff" or "exitvoicecontrol";

    /// <summary>
    /// Whether a sentence that is not a command says enough to hand to an agent. One stray
    /// word ("Coffee", "嗯") is a misheard command or a noise, not a task.
    /// </summary>
    public static bool IsRequest(string text)
    {
        var trimmed = text.Trim();
        var ideographs = trimmed.Count(c => c >= '\u3040' && c <= '\u9fff');
        if (ideographs > 0) return ideographs >= 4;
        return trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2;
    }

    private static readonly (string Regional, string Mainland)[] RegionalWords =
    [
        ("视窗", "窗口"), ("分页", "标签页"), ("萤幕", "屏幕"), ("卷动", "滚动"), ("捲动", "滚动"), ("储存", "保存"), ("搜寻", "搜索"), ("档案", "文件"),
        ("重新整理", "刷新"), ("复原", "撤销"), ("荧幕", "屏幕"), ("撷取画面", "截图"), ("截取画面", "截图"), ("应用程式", "应用"), ("程式", "程序"),
        ("网路", "网络"), ("列印", "打印"), ("剪下", "剪切"),
    ];

    /// <summary>Simplified Chinese with mainland words, for matching only.</summary>
    public static string Simplified(string text)
    {
        if (!IsChinese(text)) return text;
        var value = VoiceText.ToSimplified(text);
        foreach (var (regional, mainland) in RegionalWords) value = value.Replace(regional, mainland);
        return value;
    }

    // MARK: Cleaning

    private const string Trailing = "。．.！!？?，,、；; ~～…";

    private static string TrimTrailing(string text)
    {
        int start = 0, end = text.Length;
        while (start < end && (Trailing.Contains(text[start]) || char.IsWhiteSpace(text[start]))) start++;
        while (end > start && (Trailing.Contains(text[end - 1]) || char.IsWhiteSpace(text[end - 1]))) end--;
        return text[start..end];
    }

    /// <summary>Trims, and drops closing punctuation the recognizer adds.</summary>
    public static string Clean(string text) => TrimTrailing(text);

    private static readonly string[] PolitePrefixes = ["请你", "请帮我", "请", "麻烦你", "麻烦", "帮我把", "帮我", "帮忙", "给我", "我想要", "我想", "我要", "你",
        "please ", "can you ", "could you ", "would you ", "hey ", "ok ", "okay "];
    private static readonly string[] PoliteSuffixes = ["一下子", "一下", "好吗", "可以吗", "行吗", "谢谢", "吧", "啊", "呀", "呢", "哦",
        " please", " for me", " now", " thanks", " thank you"];

    /// <summary>Without polite words around the command; the user's casing is kept.</summary>
    private static string Strip(string text)
    {
        var value = TrimTrailing(text);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var prefix in PolitePrefixes)
            {
                if (value.Length <= prefix.Length || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                value = value[prefix.Length..].Trim();
                changed = true;
                break;
            }
            if (changed) continue;
            foreach (var suffix in PoliteSuffixes)
            {
                if (value.Length <= suffix.Length || !value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                value = TrimTrailing(value[..^suffix.Length]);
                changed = true;
                break;
            }
        }
        return value;
    }

    /// <summary>Lowercased, without polite words around the command.</summary>
    private static string Core(string text) => Strip(text).ToLowerInvariant();

    /// <summary>The key of the phrase table: no spaces, punctuation or filler ("把", "一点").</summary>
    private static string PhraseKey(string text)
    {
        var value = Core(text);
        foreach (var filler in new[] { "一点点", "一点儿", "一点", "一些", "点儿", "当前的", "当前", "这个", "这一个", "a little ", "a bit ", "the ", "this ", "current " })
            value = value.Replace(filler, "");
        if (value.StartsWith('把')) value = value[1..];
        if (value.EndsWith("页面", StringComparison.Ordinal) && value.Length > 2) value = value[..^2];
        return new string(value.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)).ToArray());
    }

    // MARK: Splitting

    private static readonly string[] Connectors = ["然后再", "然后", "接着再", "接着", "之后再", "之后", "并且", "再", " and then ", ", then ", " then ", " and ", "，", ",", "；", ";", "。"];

    /// <summary>The parts of a sentence that chains commands.</summary>
    private static List<string> Split(string text)
    {
        var parts = new List<string> { text };
        foreach (var connector in Connectors) parts = parts.SelectMany(part => Pieces(part, connector)).ToList();
        return parts.Select(Clean).Where(p => p.Length > 0).ToList();
    }

    private static IEnumerable<string> Pieces(string text, string connector)
    {
        var start = 0;
        for (int at; (at = text.IndexOf(connector, start, StringComparison.OrdinalIgnoreCase)) >= 0; start = at + connector.Length) yield return text[start..at];
        yield return text[start..];
    }

    // MARK: One command

    private static IReadOnlyList<VoiceStep>? Single(string text, VoiceContext context)
    {
        var phrase = PhraseKey(text);
        if (phrase.Length == 0) return null;
        if (FreeText(text) is { } free) return free;
        if (text.Length > MaxCommandLength) return null;
        if (context.AgentRunning && phrase is "停止" or "停下" or "停下来" or "停止执行" or "别动了" or "停" or "stop" or "stopit" or "cancel" or "取消任务")
            return [new VoiceStep.StopAgent()];
        if (Built.Table.TryGetValue(phrase, out var steps)) return steps;
        if ((ScrollStep(phrase) ?? VolumeStep(phrase) ?? BrightnessStep(phrase)) is { } one) return [one];
        if ((Open(text, context) ?? Quit(text, context)) is { } app) return app;
        if ((Press(text) ?? Click(text)) is { } press) return [press];
        return null;
    }

    // MARK: Phrase table

    private sealed record PhraseTable(Dictionary<string, IReadOnlyList<VoiceStep>> Table, List<(string Name, IReadOnlyList<VoiceStep> Steps)> Names);

    private static PhraseTable? _built;
    private static PhraseTable Built => _built ??= Build();

    /// <summary>Exact commands, by their phrase key.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<VoiceStep>> Phrases => Built.Table;

    /// <summary>The phrases as people say them (the recognizer is told to expect them).</summary>
    public static IEnumerable<string> PhraseNames => Built.Names.Select(n => n.Name);

    private static VoiceStep[] Chord(string keys, string name) => [new VoiceStep.Key(keys, name)];
    private static VoiceStep[] Step(VoiceStep step) => [step];
    private static VoiceStep[] Media(VoiceMediaKind kind) => [new VoiceStep.Media(kind)];
    private static VoiceStep[] Volume(VoiceVolumeKind kind) => [new VoiceStep.Volume(kind)];

    private static PhraseTable Build()
    {
        var table = new Dictionary<string, IReadOnlyList<VoiceStep>>(StringComparer.Ordinal);
        var all = new List<(string, IReadOnlyList<VoiceStep>)>();
        void Add(IReadOnlyList<VoiceStep> steps, params string[] names)
        {
            foreach (var name in names)
            {
                table[PhraseKey(name)] = steps;
                all.Add((name, steps));
            }
        }
        // Windows and tabs.
        Add(Chord("ctrl+w", "Close"), "关闭窗口", "关掉窗口", "关窗口", "关闭标签页", "关闭标签", "关掉标签页", "关掉标签", "关闭网页", "关掉这个",
            "close window", "close tab", "close it", "close");
        Add(Chord("ctrl+t", "New Tab"), "新建标签页", "新建标签", "新标签页", "打开新标签页", "打开新标签", "开个新标签页", "new tab", "open new tab", "open a new tab");
        Add(Chord("ctrl+n", "New Window"), "新建窗口", "新窗口", "打开新窗口", "新建", "new window", "open new window", "open a new window");
        Add(Chord("ctrl+shift+t", "Reopen Tab"), "重新打开标签页", "恢复标签页", "恢复关闭的标签页", "重新打开关闭的标签页", "恢复刚才关闭的标签页",
            "reopen tab", "reopen closed tab", "restore tab");
        Add(Chord("ctrl+tab", "Next Tab"), "下一个标签页", "下个标签页", "下一个标签", "下个标签", "切换到下一个标签页", "切到下一个标签页", "next tab");
        Add(Chord("ctrl+shift+tab", "Previous Tab"), "上一个标签页", "上个标签页", "上一个标签", "上个标签", "切换到上一个标签页", "切到上一个标签页",
            "previous tab", "prev tab", "last tab");
        Add(Step(new VoiceStep.Minimize()), "最小化", "最小化窗口", "窗口最小化", "收起窗口", "minimize", "minimize window", "minimise");
        Add(Chord("f11", "Full Screen"), "全屏", "进入全屏", "退出全屏", "切换全屏", "全屏显示", "窗口全屏", "取消全屏",
            "full screen", "fullscreen", "toggle full screen", "enter full screen", "exit full screen");
        Add(Step(new VoiceStep.Minimize()), "隐藏", "隐藏窗口", "隐藏应用", "隐藏app", "hide", "hide window", "hide app");
        Add(Chord("alt+f4", "Quit"), "退出", "退出应用", "退出程序", "退出app", "关闭应用", "关掉应用", "quit", "quit app", "quit application", "exit");
        Add(Chord("alt+tab", "Switch App"), "切换应用", "切换程序", "上一个应用", "切回去", "切换回去", "switch app", "switch application", "previous app", "last app");
        Add(Chord("alt+escape", "Next Window"), "切换窗口", "下一个窗口", "下个窗口", "next window", "switch window");
        // Browsing.
        Add(Chord("ctrl+r", "Reload"), "刷新", "刷新一下", "重新加载", "重新载入", "重载", "reload", "refresh", "reload page", "refresh page");
        Add(Chord("alt+left", "Back"), "后退", "返回", "返回上一页", "回到上一页", "回上一页", "退回去", "上一页面", "back", "go back");
        Add(Chord("alt+right", "Forward"), "前进", "前进一页", "下一页面", "forward", "go forward");
        Add(Chord("ctrl+l", "Address Bar"), "地址栏", "聚焦地址栏", "选中地址栏", "网址栏", "address bar", "focus address bar", "url bar", "location bar");
        Add(Chord("ctrl+f", "Find"), "查找", "页内查找", "搜索页面", "查找文字", "在页面中查找", "find", "find in page", "find on page");
        Add(Chord("ctrl+=", "Zoom In"), "放大", "放大字体", "放大显示", "字体放大", "zoom in", "bigger", "make it bigger");
        Add(Chord("ctrl+-", "Zoom Out"), "缩小", "缩小字体", "缩小显示", "字体缩小", "zoom out", "smaller", "make it smaller");
        Add(Chord("ctrl+0", "Actual Size"), "实际大小", "恢复缩放", "原始大小", "重置缩放", "恢复大小", "actual size", "reset zoom");
        Add(Chord("ctrl+d", "Bookmark"), "收藏", "加入书签", "添加书签", "收藏网页", "bookmark", "add bookmark", "bookmark this page");
        Add(Chord("ctrl+shift+n", "Private Window"), "无痕窗口", "打开无痕窗口", "无痕模式", "隐私窗口", "隐身窗口", "incognito", "private window", "new private window", "new incognito window");
        // Editing.
        Add(Chord("ctrl+a", "Select All"), "全选", "选中全部", "全部选中", "选择全部", "select all");
        Add(Chord("ctrl+c", "Copy"), "复制", "拷贝", "复制一下", "copy", "copy that", "copy it");
        // What recognizers write for a lone "copy" or "复制": a one-word command has no sentence
        // around it to lean on. Nobody holds the talk key to say "coffee" to a computer.
        Add(Chord("ctrl+c", "Copy"), "coffee", "cocky", "copie", "kopi", "附近", "服气");
        Add(Chord("ctrl+v", "Paste"), "粘贴", "贴上", "粘贴一下", "paste", "paste it");
        Add(Chord("ctrl+x", "Cut"), "剪切", "剪下", "cut", "cut it");
        Add(Chord("ctrl+z", "Undo"), "撤销", "撤回", "撤消", "取消上一步", "后悔", "undo", "undo that");
        Add(Chord("ctrl+y", "Redo"), "重做", "恢复撤销", "取消撤销", "redo");
        Add(Chord("ctrl+s", "Save"), "保存", "存一下", "保存文件", "保存文档", "存盘", "save", "save file", "save it");
        Add(Chord("ctrl+p", "Print"), "打印", "打印文档", "print");
        Add(Chord("ctrl+o", "Open"), "打开文件", "open file");
        Add(Chord("return", "Return"), "回车", "确认", "确定", "发送", "提交", "换行", "按回车", "回车键", "enter", "return", "press enter", "press return",
            "confirm", "send", "send it", "submit", "ok");
        Add(Chord("backspace", "Delete"), "退格", "删除", "删掉", "删一个字", "退格键", "删除键", "backspace", "delete");
        Add(Chord("escape", "Escape"), "取消", "退出键", "esc", "escape", "cancel", "按esc");
        Add(Chord("tab", "Tab"), "下一项", "下一个输入框", "tab", "tab键", "制表符", "next field");
        Add(Chord("shift+tab", "Previous Field"), "上一项", "上一个输入框", "previous field");
        Add(Chord("space", "Space"), "空格", "空格键", "按空格", "space", "spacebar", "press space");
        Add(Chord("up", "Up"), "上", "向上", "上移", "上键", "up", "arrow up");
        Add(Chord("down", "Down"), "下", "向下", "下移", "下键", "down", "arrow down");
        Add(Chord("left", "Left"), "左", "向左", "左移", "左键", "left", "arrow left");
        Add(Chord("right", "Right"), "右", "向右", "右移", "右键", "right", "arrow right");
        Add(Chord("ctrl+home", "Top"), "滚到顶部", "回到顶部", "到顶部", "滚动到顶部", "顶部", "最上面", "回到最上面", "翻到顶", "到最上面", "滚到最上面",
            "scroll to top", "go to top", "top", "top of page", "scroll to the top");
        Add(Chord("ctrl+end", "Bottom"), "滚到底部", "到底部", "滚动到底部", "底部", "最下面", "到最下面", "翻到底", "滚到最下面", "拉到底", "到底",
            "scroll to bottom", "go to bottom", "bottom", "bottom of page", "scroll to the bottom");
        Add(Chord("pagedown", "Page Down"), "下一页", "下翻一页", "向下翻页", "翻页", "往下翻页", "page down", "next page");
        Add(Chord("pagedown", "Page Down"), "向爷爷", "下一夜", "夏邑", "下一业");
        Add(Chord("pageup", "Page Up"), "上衣", "上一夜", "上一业");
        Add(Chord("ctrl+b", "Bold"), "加粗", "粗体", "bold", "make it bold");
        Add(Chord("ctrl+i", "Italic"), "斜体", "italic", "italics");
        Add(Chord("ctrl+u", "Underline"), "下划线", "underline");
        Add(Chord("pageup", "Page Up"), "上一页", "上翻一页", "向上翻页", "往上翻页", "page up", "previous page");
        // The Mac.
        Add(Step(new VoiceStep.LockScreen()), "锁屏", "锁定屏幕", "锁定电脑", "锁电脑", "锁上电脑", "lock screen", "lock", "lock the pc", "lock my pc", "lock computer", "lock the computer");
        Add(Chord("win+printscreen", "Screenshot"), "截图", "截屏", "截个图", "截个屏", "全屏截图", "屏幕截图", "screenshot", "take a screenshot", "take screenshot", "capture screen");
        Add(Chord("win+shift+s", "Screenshot Selection"), "区域截图", "截取部分", "选区截图", "截取区域", "部分截图", "screenshot selection", "capture selection", "screenshot area");
        Add(Chord("win+shift+r", "Screenshot Options"), "录屏", "屏幕录制", "录制屏幕", "截图工具", "screen recording", "record screen", "screenshot options");
        Add(Chord("win+tab", "Mission Control"), "任务视图", "调度中心", "任务控制", "显示所有窗口", "所有窗口", "task view", "mission control", "show all windows", "all windows");
        Add(Chord("win+d", "Show Desktop"), "显示桌面", "回到桌面", "桌面", "show desktop", "desktop");
        Add(Chord("win+s", "Spotlight"), "打开开始搜索", "聚焦搜索", "聚焦", "打开聚焦", "打开聚焦搜索", "spotlight", "open spotlight", "spotlight search");
        Add(Chord("win+.", "Emoji"), "表情", "表情符号", "打开表情", "emoji", "emoji picker", "emojis");
        Add(Chord("ctrl+,", "Settings"), "偏好设置", "应用设置", "打开偏好设置", "app设置", "preferences", "app settings", "open preferences");
        Add(Chord("ctrl+shift+escape", "Force Quit"), "强制退出", "force quit");
        // Media and sound.
        Add(Media(VoiceMediaKind.PlayPause), "播放", "暂停", "播放暂停", "继续播放", "暂停播放", "暂停音乐", "播放音乐", "继续", "停止播放",
            "play", "pause", "play pause", "resume", "play music", "pause music", "stop music");
        Add(Media(VoiceMediaKind.Next), "下一首", "下一曲", "下首歌", "下一首歌", "切歌", "换一首", "next song", "next track", "skip", "skip song");
        Add(Media(VoiceMediaKind.Previous), "上一首", "上一曲", "上首歌", "上一首歌", "previous song", "previous track", "last song");
        Add(Volume(VoiceVolumeKind.Mute), "静音", "关闭声音", "关掉声音", "别出声", "mute", "mute sound", "silence");
        Add(Volume(VoiceVolumeKind.Unmute), "取消静音", "打开声音", "恢复声音", "解除静音", "unmute", "unmute sound");
        return new PhraseTable(table, all);
    }

    // MARK: Numbers

    private static int Digit(char c) => c switch { '零' or '〇' => 0, '一' => 1, '二' or '两' => 2, '三' => 3, '四' => 4, '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9, _ => -1 };

    private static readonly (string Word, int Value)[] Words =
    [
        ("maximum", 100), ("hundred", 100), ("seventy", 70), ("thirty", 30), ("twenty", 20), ("eighty", 80), ("ninety", 90), ("forty", 40), ("fifty", 50), ("sixty", 60),
        ("seven", 7), ("three", 3), ("eight", 8), ("four", 4), ("five", 5), ("nine", 9), ("half", 50), ("full", 100), ("max", 100), ("one", 1), ("two", 2), ("six", 6), ("ten", 10),
        ("一半", 50), ("最大", 100), ("最高", 100),
    ];

    /// <summary>The first number in the text: "50", "五十", "二十五", "一百", "fifty".</summary>
    public static int? Number(string text)
    {
        var arabic = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsAsciiDigit(c)) arabic.Append(c);
            else if (arabic.Length > 0) break;
        }
        if (int.TryParse(arabic.ToString(), out var parsed)) return parsed;
        // Chinese: [x]百[y]十[z].
        var run = new StringBuilder();
        foreach (var c in text)
        {
            if (Digit(c) >= 0 || c is '十' or '百') run.Append(c);
            else if (run.Length > 0) break;
        }
        if (run.Length > 0)
        {
            int total = 0, current = 0;
            foreach (var c in run.ToString())
            {
                if (Digit(c) >= 0) current = Digit(c);
                else
                {
                    total += (current == 0 ? 1 : current) * (c == '十' ? 10 : 100);
                    current = 0;
                }
            }
            return total + current;
        }
        foreach (var (word, value) in Words)
            if (text.Contains(word, StringComparison.Ordinal)) return value;
        return null;
    }

    // MARK: Scroll, volume, brightness

    private static bool Has(string phrase, params string[] any) => any.Any(a => phrase.Contains(a, StringComparison.Ordinal));

    private static VoiceStep? ScrollStep(string phrase)
    {
        var isScroll = Has(phrase, "滚", "翻", "滑", "scroll", "拉") || phrase is "往下" or "往上" or "往左" or "往右";
        if (!isScroll || phrase.Contains('页') || phrase.Contains("page")) return null;
        VoiceDirection direction;
        if (Has(phrase, "下", "down")) direction = VoiceDirection.Down;
        else if (Has(phrase, "上", "up")) direction = VoiceDirection.Up;
        else if (Has(phrase, "左", "left")) direction = VoiceDirection.Left;
        else if (Has(phrase, "右", "right")) direction = VoiceDirection.Right;
        else return null;
        // What remains must be about scrolling, not a longer request.
        var rest = phrase;
        foreach (var word in new[] { "向", "往", "滚动", "滚", "翻动", "翻", "滑动", "滑", "拉", "scroll", "down", "up", "left", "right", "下", "上", "左", "右",
                     "次", "行", "屏", "格", "times", "lines", "time", "line", "more", "多", "再", "继续", "by", "大", "点" })
            rest = rest.Replace(word, "");
        var count = Number(phrase);
        rest = new string(rest.Where(c => !char.IsAsciiDigit(c) && Digit(c) < 0 && c != '十').ToArray());
        foreach (var (word, _) in Words) rest = rest.Replace(word, "");
        if (rest.Length > 0) return null;
        var big = Has(phrase, "屏", "多", "大");
        return new VoiceStep.Scroll(direction, Math.Clamp(count ?? 1, 1, 30) * (big ? 8 : 3));
    }

    private static VoiceStep? VolumeStep(string phrase)
    {
        if (!Has(phrase, "音量", "声音", "volume", "sound", "声", "louder", "quieter") || phrase.Length > 20) return null;
        var up = Has(phrase, "大", "高", "增", "加", "响", "up", "louder", "raise", "increase", "higher");
        var down = Has(phrase, "小", "低", "减", "降", "轻", "down", "quieter", "lower", "decrease", "softer");
        var setting = Has(phrase, "调到", "调成", "调为", "设为", "设置为", "设成", "设置成", "设到", "到", "to", "at", "percent");
        if ((setting || !(up || down)) && Number(phrase.Replace("百分之", "")) is { } value)
            return new VoiceStep.Volume(VoiceVolumeKind.Set, Math.Clamp(value, 0, 100));
        if (up) return new VoiceStep.Volume(VoiceVolumeKind.Up);
        if (down) return new VoiceStep.Volume(VoiceVolumeKind.Down);
        return null;
    }

    private static VoiceStep? BrightnessStep(string phrase)
    {
        if (phrase is "亮" or "调亮" or "屏幕亮" or "太暗了" or "brighter" or "调亮屏幕" or "屏幕调亮" or "屏幕亮一点" or "亮一点" or "漂亮屏幕") return new VoiceStep.Brightness(true);
        if (phrase is "暗" or "调暗" or "屏幕暗" or "太亮了" or "dimmer" or "darker" or "调暗屏幕" or "屏幕调暗" or "屏幕暗一点" or "暗一点") return new VoiceStep.Brightness(false);
        if (!Has(phrase, "亮度", "屏幕亮", "brightness", "screen bright") || phrase.Length > 20) return null;
        if (Has(phrase, "高", "亮点", "调亮", "增", "加", "大", "up", "brighter", "raise", "increase", "higher")) return new VoiceStep.Brightness(true);
        if (Has(phrase, "低", "暗", "减", "降", "小", "down", "dimmer", "lower", "decrease", "darker")) return new VoiceStep.Brightness(false);
        return null;
    }

    // MARK: Prefix commands

    /// <summary>The rest of <paramref name="text"/> after the first of <paramref name="verbs"/> it starts with (any case).</summary>
    private static string? Rest(string text, string[] verbs)
    {
        var original = Strip(text);
        foreach (var verb in verbs)
        {
            if (!original.StartsWith(verb, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = original[verb.Length..].Trim(' ', '：', ':', '\t', '\n', '\u3000');
            return rest.Length == 0 ? null : rest;
        }
        return null;
    }

    private static readonly string[] TypeVerbs = ["输入文字", "输入", "打字", "键入", "打出", "写下", "type in ", "type ", "enter text "];

    // "write" is not here: "write an email to my boss about the delay" asks for the email, not
    // for those words to be typed.
    private static readonly (string[] Verbs, string Site)[] SearchVerbs =
    [
        (["百度一下", "百度搜索", "百度搜", "用百度搜索", "百度", "baidu "], "baidu"),
        (["谷歌搜索", "谷歌搜", "用谷歌搜索", "谷歌一下", "谷歌", "google搜索", "google for ", "google "], "google"),
        (["搜索一下", "搜索", "搜一下", "搜一搜", "搜", "查一下", "查询", "查查", "查找一下", "上网查", "search for ", "search ", "look up "], ""),
    ];

    /// <summary>Commands that take the rest of the sentence as text: typing and searching.</summary>
    private static IReadOnlyList<VoiceStep>? FreeText(string text)
    {
        if (Rest(text, TypeVerbs) is { } typed) return [new VoiceStep.Type(typed)];
        // "在 B 站搜索 X", "search youtube for X".
        if (SiteSearch(text) is { } step) return [step];
        foreach (var (verbs, site) in SearchVerbs)
        {
            if (Rest(text, verbs) is not { } query || query.Length > 200) continue;
            if (VoiceSites.Search(query, site.Length == 0 ? VoiceSites.DefaultSearch : site) is { } url) return [new VoiceStep.OpenUrl(url)];
        }
        return null;
    }

    private static VoiceStep? SiteSearch(string text)
    {
        var subject = Core(text);
        if (subject.Length > 0 && "在去上用".Contains(subject[0]))
        {
            foreach (var marker in new[] { "上搜索", "里搜索", "搜索", "上搜", "里搜", "搜", "上查", "查" })
            {
                var at = subject.IndexOf(marker, StringComparison.Ordinal);
                if (at <= 0) continue;
                var site = subject[1..at].Trim();
                var query = subject[(at + marker.Length)..].Trim(' ', '：', ':', '一', '下');
                if (site.Length > 0 && query.Length > 0 && VoiceSites.Search(query, site) is { } url) return new VoiceStep.OpenUrl(url);
            }
        }
        if (!subject.StartsWith("search ", StringComparison.Ordinal)) return null;
        var forAt = subject.IndexOf(" for ", 7, StringComparison.Ordinal);
        if (forAt >= 0)
        {
            var query = subject[(forAt + 5)..];
            if (query.Length > 0 && VoiceSites.Search(query, subject[7..forAt]) is { } url) return new VoiceStep.OpenUrl(url);
        }
        foreach (var marker in new[] { " on ", " in " })
        {
            var at = subject.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 7) continue;
            var query = subject[7..at].Replace("for ", "");
            var site = subject[(at + marker.Length)..];
            if (query.Length > 0 && VoiceSites.Known(site) && VoiceSites.Search(query, site) is { } url) return new VoiceStep.OpenUrl(url);
        }
        return null;
    }

    private static readonly string[] OpenVerbs = ["打开一下", "打开", "启动", "开启", "运行", "切换到", "切到", "切换至", "切换", "跳到", "跳转到", "进入", "访问", "去",
        "open up ", "open ", "launch ", "start ", "switch to ", "go to ", "show ", "bring up ", "visit "];

    private static string DropSuffixes(string value, string[] suffixes)
    {
        foreach (var suffix in suffixes)
            if (value.Length > suffix.Length && value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) value = value[..^suffix.Length].Trim();
        return value;
    }

    private static string DropPrefixes(string value, string[] prefixes)
    {
        foreach (var prefix in prefixes)
            if (value.Length > prefix.Length && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) value = value[prefix.Length..];
        return value;
    }

    private static IReadOnlyList<VoiceStep>? Open(string text, VoiceContext context)
    {
        if (Rest(text, OpenVerbs) is not { } target) return null;
        target = DropPrefixes(DropSuffixes(target, ["应用", "程序", "软件", "网站", "网页", "官网", " app", " application", " website", ".app"]), ["the ", "my "]);
        if (VoiceSites.Address(target) is { } address) return [new VoiceStep.OpenUrl(address)];
        if (context.App(target) is { } app) return [new VoiceStep.OpenApp(app)];
        if (VoiceSites.Site(target) is { } home) return [new VoiceStep.OpenUrl(home)];
        return null;
    }

    private static readonly string[] QuitVerbs = ["退出", "关闭", "关掉", "关了", "结束", "quit ", "close ", "exit ", "kill "];

    private static IReadOnlyList<VoiceStep>? Quit(string text, VoiceContext context)
    {
        if (Rest(text, QuitVerbs) is not { } target) return null;
        target = DropSuffixes(target, ["应用", "程序", "软件", " app"]);
        return context.App(target) is { } app ? [new VoiceStep.QuitApp(app)] : null;
    }

    private static readonly string[] PressVerbs = ["按下", "按一下", "按", "press ", "hit "];

    private static readonly Dictionary<string, string> ModifierWords = new(StringComparer.Ordinal)
    {
        ["command"] = "ctrl", ["cmd"] = "ctrl", ["control"] = "ctrl", ["ctrl"] = "ctrl", ["控制"] = "ctrl", ["shift"] = "shift", ["上档"] = "shift",
        ["option"] = "alt", ["alt"] = "alt", ["选项"] = "alt", ["windows"] = "win", ["win"] = "win", ["徽标"] = "win",
    };

    private static readonly Dictionary<string, string> KeyWords = new(StringComparer.Ordinal)
    {
        ["回车"] = "return", ["回车键"] = "return", ["enter"] = "return", ["return"] = "return", ["空格"] = "space", ["空格键"] = "space", ["space"] = "space",
        ["退格"] = "backspace", ["删除"] = "backspace", ["删除键"] = "backspace", ["backspace"] = "backspace", ["delete"] = "backspace", ["esc"] = "escape", ["escape"] = "escape",
        ["退出键"] = "escape", ["tab"] = "tab", ["制表"] = "tab", ["上"] = "up", ["下"] = "down", ["左"] = "left", ["右"] = "right", ["up"] = "up", ["down"] = "down",
        ["left"] = "left", ["right"] = "right", ["上键"] = "up", ["下键"] = "down", ["左键"] = "left", ["右键"] = "right", ["加"] = "=", ["减"] = "-", ["plus"] = "=", ["minus"] = "-",
        ["逗号"] = ",", ["句号"] = ".", ["comma"] = ",", ["period"] = ".",
    };

    /// <summary>"按 control s", "press ctrl shift p", "按回车".</summary>
    private static VoiceStep? Press(string text)
    {
        if (Rest(text, PressVerbs)?.ToLowerInvariant() is not { } spec) return null;
        var tokens = spec.Replace("+", " ").Replace("加", " ").Replace("键", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        // Chinese has no spaces: peel known words off the front.
        if (tokens.Count == 1)
        {
            var word = tokens[0];
            tokens.Clear();
            var known = ModifierWords.Keys.Concat(KeyWords.Keys).OrderByDescending(k => k.Length).ToArray();
            while (word.Length > 0 && known.FirstOrDefault(k => word.StartsWith(k, StringComparison.Ordinal)) is { } match)
            {
                tokens.Add(match);
                word = word[match.Length..];
            }
            if (word.Length > 0) tokens.Add(word);
        }
        if (tokens.Count is 0 or > 4) return null;
        var parts = new List<string>();
        foreach (var token in tokens.Take(tokens.Count - 1))
        {
            if (!ModifierWords.TryGetValue(token, out var modifier)) return null;
            parts.Add(modifier);
        }
        var last = tokens[^1];
        var named = KeyWords.TryGetValue(last, out var key);
        var function = last.Length > 1 && last[0] == 'f' && int.TryParse(last[1..], out var f) && f is >= 1 and <= 12;
        if (!named)
        {
            if ((last.Length == 1 && char.IsAsciiLetterOrDigit(last[0])) || function) key = last;
            else return null;
        }
        // A bare letter is not a command ("按 a" is more likely a label); named keys are.
        if (parts.Count == 0 && !named && !function) return null;
        parts.Add(key!);
        var chord = string.Join('+', parts);
        return new VoiceStep.Key(chord, chord.ToUpperInvariant());
    }

    private static readonly string[] ClickVerbs = ["点击一下", "点击", "点一下", "点开", "点", "单击", "按一下", "按下", "按", "选择", "选中",
        "click on ", "click ", "tap on ", "tap ", "press ", "select ", "choose "];

    /// <summary>
    /// What a spoken single digit is written as on a button, with the words recognizers put in
    /// its place: "seven" and "七" are "7", and "aid" or "ate" were "eight".
    /// </summary>
    private static readonly Dictionary<string, string> SpokenDigits = new(StringComparer.Ordinal)
    {
        ["zero"] = "0", ["oh"] = "0", ["零"] = "0", ["one"] = "1", ["won"] = "1", ["一"] = "1", ["two"] = "2", ["to"] = "2", ["too"] = "2", ["二"] = "2", ["两"] = "2",
        ["three"] = "3", ["tree"] = "3", ["三"] = "3", ["four"] = "4", ["for"] = "4", ["四"] = "4", ["five"] = "5", ["fife"] = "5", ["五"] = "5",
        ["six"] = "6", ["sex"] = "6", ["六"] = "6", ["seven"] = "7", ["七"] = "7", ["eight"] = "8", ["ate"] = "8", ["aid"] = "8", ["八"] = "8",
        ["nine"] = "9", ["nein"] = "9", ["九"] = "9",
    };

    /// <summary>The names to look for when asked to click <paramref name="label"/>, the likeliest first.</summary>
    public static IReadOnlyList<string> ClickNames(string label)
    {
        var key = label.ToLowerInvariant().Trim();
        if (SpokenDigits.TryGetValue(key, out var digit)) return [label, digit];
        if (Number(key) is { } value && value.ToString() != key && !key.Contains(' ')
            && (Words.Any(w => w.Word == key) || key.All(c => Digit(c) >= 0 || c is '十' or '百')))
            return [label, value.ToString()];
        return [label];
    }

    private static VoiceStep? Click(string text)
    {
        if (Rest(text, ClickVerbs) is not { } label) return null;
        label = DropPrefixes(DropSuffixes(label, ["按钮", "按键", "链接", "选项", "菜单", "标签", " button", " link", " menu", " tab"]), ["the ", "那个", "这个"]);
        return label.Length is 0 or > 30 ? null : new VoiceStep.Click(label);
    }
}
