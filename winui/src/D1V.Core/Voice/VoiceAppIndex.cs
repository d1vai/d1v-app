namespace D1V.Core.Voice;

/// <summary>
/// The installed apps by the names people say, so "打开微信" is a dictionary lookup.
///
/// Matching, cheapest first: the exact name (or a spoken alias), then the same sounds (pinyin
/// without tones, which also forgives a homophone the recognizer picked, "威信" for "微信"), then
/// a prefix, then a part of the name. Building it is the platform's job.
/// </summary>
public sealed class VoiceAppIndex
{
    private readonly List<(VoiceApp App, string[] Names)> _entries = [];
    private readonly Dictionary<string, int> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sounds = new(StringComparer.Ordinal);

    public VoiceAppIndex(IEnumerable<(VoiceApp App, IReadOnlyList<string> Names)>? apps = null)
    {
        foreach (var (app, names) in apps ?? [])
        {
            var normalized = names.Select(VoiceText.Normal).Where(n => n.Length > 0).Distinct().ToArray();
            if (normalized.Length == 0) continue;
            var index = _entries.Count;
            _entries.Add((app, normalized));
            foreach (var name in normalized)
            {
                _exact.TryAdd(name, index);
                var sound = VoiceText.Sound(name);
                if (sound.Length > 0) _sounds.TryAdd(sound, index);
            }
        }
    }

    public int Count => _entries.Count;
    public IEnumerable<string> DisplayNames => _entries.Select(e => e.App.Name);

    /// <summary>
    /// Names people say for apps whose own name on Windows is different (or in another language):
    /// the names the app may be listed under, the likeliest first.
    /// </summary>
    private static readonly Dictionary<string, string[]> Aliases = Build(
        (["微信", "wechat"], ["微信", "wechat", "weixin"]), (["企业微信"], ["企业微信", "wxwork", "wecom"]), (["qq"], ["qq"]), (["腾讯会议"], ["腾讯会议", "wemeet", "voovmeeting"]),
        (["钉钉"], ["钉钉", "dingtalk"]), (["飞书", "lark"], ["飞书", "feishu", "lark"]),
        (["浏览器", "edge", "edge浏览器"], ["microsoftedge", "edge"]), (["谷歌浏览器", "chrome", "chrome浏览器", "谷歌"], ["googlechrome", "chrome"]), (["火狐", "火狐浏览器"], ["firefox"]),
        (["终端", "命令行", "terminal"], ["terminal", "终端", "windowsterminal", "命令提示符", "commandprompt"]),
        (["访达", "finder", "文件管理器", "文件资源管理器", "资源管理器", "我的电脑", "文件", "explorer"], ["fileexplorer", "文件资源管理器", "explorer"]),
        (["系统设置", "设置", "settings", "systemsettings", "systempreferences", "系统偏好设置", "控制面板"], ["settings", "设置"]),
        (["备忘录", "记事本", "notes", "笔记", "notepad", "文本编辑", "文本编辑器", "textedit"], ["notepad", "记事本"]),
        (["日历", "calendar"], ["calendar", "日历", "outlook"]), (["邮件", "邮箱", "mail"], ["mail", "邮件", "outlook", "outlooknew"]),
        (["音乐", "music"], ["mediaplayer", "媒体播放器", "音乐", "spotify"]), (["照片", "相册", "photos"], ["photos", "照片"]),
        (["地图", "maps"], ["maps", "地图"]), (["计算器", "calculator"], ["calculator", "计算器"]),
        (["任务管理器", "活动监视器", "taskmanager", "activitymonitor"], ["taskmanager", "任务管理器"]),
        (["应用商店", "appstore", "商店"], ["microsoftstore", "store"]), (["天气"], ["weather", "天气", "msnweather"]), (["时钟"], ["clock", "时钟"]),
        (["截图", "snippingtool"], ["snippingtool", "截图工具"]), (["画图", "paint"], ["paint", "画图"]),
        (["vscode", "vs code", "代码编辑器", "code"], ["visualstudiocode", "code"]), (["网易云音乐", "网易云"], ["网易云音乐", "cloudmusic", "neteasemusic"]), (["qq音乐"], ["qq音乐", "qqmusic"]),
        (["word"], ["word"]), (["excel", "表格"], ["excel"]), (["ppt", "powerpoint", "幻灯片"], ["powerpoint"]), (["文稿"], ["word"]),
        (["d1v"], ["d1v"]));

    private static Dictionary<string, string[]> Build(params (string[] Said, string[] Listed)[] rows) =>
        rows.SelectMany(r => r.Said.Select(said => (Said: VoiceText.Normal(said), Listed: r.Listed.Select(VoiceText.Normal).ToArray())))
            .GroupBy(p => p.Said).ToDictionary(g => g.Key, g => g.First().Listed, StringComparer.Ordinal);

    /// <summary>The app said as <paramref name="spoken"/>, or null when nothing is close enough.</summary>
    public VoiceApp? Find(string spoken)
    {
        var name = VoiceText.Normal(spoken);
        if (name.Length == 0) return null;
        if (_exact.TryGetValue(name, out var index)) return _entries[index].App;
        if (Aliases.TryGetValue(name, out var listed))
            foreach (var other in listed)
                if (_exact.TryGetValue(other, out index)) return _entries[index].App;
        var sound = VoiceText.Sound(name);
        if (sound.Length >= 4 && _sounds.TryGetValue(sound, out index)) return _entries[index].App;
        if (name.Length < 2) return null;
        // A prefix of the name ("visual studio" → Visual Studio Code); the shortest name wins.
        if (Shortest(n => n.StartsWith(name, StringComparison.Ordinal)) is { } prefixed) return prefixed;
        // Part of the name, for names of four letters or two Chinese characters and up.
        var longEnough = name.All(char.IsAscii) ? name.Length >= 4 : name.Length >= 2;
        return longEnough ? Shortest(n => n.Contains(name, StringComparison.Ordinal)) : null;
    }

    private VoiceApp? Shortest(Func<string, bool> matches)
    {
        VoiceApp? best = null;
        var length = int.MaxValue;
        foreach (var (app, names) in _entries)
            foreach (var candidate in names)
                if (candidate.Length < length && matches(candidate)) (best, length) = (app, candidate.Length);
        return best;
    }
}
