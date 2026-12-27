using System.Text.RegularExpressions;

namespace D1V.Core.Voice;

/// <summary>Web sites voice control opens and searches by name, so "打开百度" and "在 B 站搜索猫" need no model.</summary>
public static class VoiceSites
{
    /// <summary><see cref="Template"/> is the search address with <c>{0}</c> for the query; null when the site has no simple one.</summary>
    private sealed record Entry(string[] Names, string Home, string? Template);

    public const string DefaultSearch = "google";

    private static readonly Entry[] All =
    [
        new(["google", "谷歌", "谷歌搜索"], "https://www.google.com", "https://www.google.com/search?q={0}"),
        new(["baidu", "百度"], "https://www.baidu.com", "https://www.baidu.com/s?wd={0}"),
        new(["bing", "必应"], "https://www.bing.com", "https://www.bing.com/search?q={0}"),
        new(["github", "git hub"], "https://github.com", "https://github.com/search?q={0}"),
        new(["youtube", "油管", "you tube"], "https://www.youtube.com", "https://www.youtube.com/results?search_query={0}"),
        new(["bilibili", "b站", "哔哩哔哩", "哔哩", "b 站"], "https://www.bilibili.com", "https://search.bilibili.com/all?keyword={0}"),
        new(["知乎", "zhihu"], "https://www.zhihu.com", "https://www.zhihu.com/search?q={0}"),
        new(["微博", "weibo"], "https://weibo.com", "https://s.weibo.com/weibo?q={0}"),
        new(["淘宝", "taobao"], "https://www.taobao.com", "https://s.taobao.com/search?q={0}"),
        new(["京东", "jd"], "https://www.jd.com", "https://search.jd.com/Search?keyword={0}"),
        new(["小红书", "xiaohongshu"], "https://www.xiaohongshu.com", "https://www.xiaohongshu.com/search_result?keyword={0}"),
        new(["豆瓣", "douban"], "https://www.douban.com", "https://www.douban.com/search?q={0}"),
        new(["维基百科", "wikipedia", "维基", "wiki"], "https://www.wikipedia.org", "https://zh.wikipedia.org/w/index.php?search={0}"),
        new(["twitter", "推特", "x"], "https://x.com", "https://x.com/search?q={0}"),
        new(["reddit"], "https://www.reddit.com", "https://www.reddit.com/search/?q={0}"),
        new(["amazon", "亚马逊"], "https://www.amazon.com", "https://www.amazon.com/s?k={0}"),
        new(["stack overflow", "stackoverflow"], "https://stackoverflow.com", "https://stackoverflow.com/search?q={0}"),
        new(["hacker news", "hackernews"], "https://news.ycombinator.com", "https://hn.algolia.com/?q={0}"),
        new(["npm"], "https://www.npmjs.com", "https://www.npmjs.com/search?q={0}"),
        new(["地图", "maps", "bing maps", "必应地图"], "https://www.bing.com/maps", "https://www.bing.com/maps?q={0}"),
        new(["谷歌地图", "google maps"], "https://maps.google.com", "https://www.google.com/maps/search/{0}"),
        new(["gmail", "谷歌邮箱"], "https://mail.google.com", "https://mail.google.com/mail/u/0/#search/{0}"),
        new(["chatgpt"], "https://chatgpt.com", null),
        new(["claude"], "https://claude.ai", null),
        new(["d1v", "d1v官网", "d1v.ai"], "https://d1v.ai", null),
        new(["抖音", "douyin"], "https://www.douyin.com", "https://www.douyin.com/search/{0}"),
        new(["网易云音乐", "网易云"], "https://music.163.com", "https://music.163.com/#/search/m/?s={0}"),
        new(["v2ex"], "https://www.v2ex.com", null),
        new(["linkedin", "领英"], "https://www.linkedin.com", "https://www.linkedin.com/search/results/all/?keywords={0}"),
        new(["notion"], "https://www.notion.so", null),
        new(["figma"], "https://www.figma.com", null),
        new(["vercel"], "https://vercel.com", null),
        new(["cloudflare"], "https://dash.cloudflare.com", null),
    ];

    private static readonly Dictionary<string, Entry> ByName = All.SelectMany(e => e.Names.Select(n => (Name: Normal(n), Entry: e)))
        .GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Entry, StringComparer.Ordinal);

    public static IEnumerable<string> Names => All.SelectMany(e => e.Names);

    private static string Normal(string name) => new(name.ToLowerInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray());

    public static bool Known(string name) => ByName.ContainsKey(Normal(name));

    /// <summary>The home page of a site said by name.</summary>
    public static string? Site(string name) => ByName.GetValueOrDefault(Normal(name))?.Home;

    /// <summary>The search page of <paramref name="site"/> for <paramref name="query"/>.</summary>
    public static string? Search(string query, string site) =>
        ByName.GetValueOrDefault(Normal(site))?.Template is { } template ? string.Format(template, Uri.EscapeDataString(query)) : null;

    private static readonly HashSet<string> TopLevelDomains = ["com", "cn", "net", "org", "io", "ai", "dev", "app", "co", "me", "tv", "edu", "gov", "info",
        "xyz", "top", "jp", "uk", "de", "fr", "hk", "tw", "us", "so", "sh", "cc", "tech", "cloud"];

    /// <summary>A spoken or dictated address: "github.com", "d1v 点 ai", "https://example.com/x".</summary>
    public static string? Address(string text)
    {
        var value = text.Trim().Replace(" 点 ", ".").Replace("点", ".").Replace(" dot ", ".").Replace(" ", "");
        if (value.Length == 0 || !value.All(char.IsAscii) || value.StartsWith('-')) return null;
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Host.Contains('.') ? value : null;
        var host = value.ToLowerInvariant().Split('/', 2)[0];
        var labels = host.Split('.');
        if (labels.Length < 2 || !labels.All(l => l.Length > 0 && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) || !TopLevelDomains.Contains(labels[^1])) return null;
        return "https://" + value;
    }
}
