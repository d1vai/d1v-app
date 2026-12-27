using System.Text.RegularExpressions;
using D1V.Core.Json;
using D1V.Core.Protocol;

namespace D1V.Core.Voice;

/// <summary>
/// Spoken words about scheduled tasks, recognized without a model: running one by name, and
/// asking for a new one with a time in it. A new one is only drafted: what it may do is chosen
/// by hand in the form.
/// </summary>
public abstract record VoiceScheduleCommand
{
    public sealed record Run(string Id, string Name) : VoiceScheduleCommand;
    public sealed record Draft(LocalScheduleRule Rule, string Prompt) : VoiceScheduleCommand;

    public static VoiceScheduleCommand? Match(string transcript, IReadOnlyList<(string Id, string Name)> names)
    {
        var text = VoiceCommandRouter.Simplified(transcript.Trim()).Trim('。', '．', '.', '！', '!', '？', '?', '，', ',');
        return (VoiceScheduleCommand?)MatchRun(text, names) ?? MatchDraft(text);
    }

    private static Run? MatchRun(string text, IReadOnlyList<(string Id, string Name)> names)
    {
        var lower = text.ToLowerInvariant();
        var verb = new[] { "运行一下", "执行一下", "跑一下", "运行", "执行", "run the ", "run " }.FirstOrDefault(v => lower.StartsWith(v, StringComparison.Ordinal));
        if (verb is null) return null;
        var wanted = Key(lower[verb.Length..]);
        if (wanted.Length == 0) return null;
        // The whole name, so "运行测试" stays an ordinary request unless a task is called that.
        foreach (var (id, name) in names)
            if (new[] { "", "定时任务", "任务", "scheduledtask", "task" }.Any(suffix => wanted == Key(name.ToLowerInvariant()) + suffix)) return new Run(id, name);
        return null;
    }

    private static string Key(string text) => new(text.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)).ToArray());

    private static Draft? MatchDraft(string text)
    {
        var sentence = text;
        foreach (var opening in new[] { "帮我", "请", "给我", "新建一个定时任务", "创建一个定时任务", "建一个定时任务", "定时任务", "，", "," })
            if (sentence.StartsWith(opening, StringComparison.Ordinal)) sentence = sentence[opening.Length..];

        var every = Regex.Match(sentence, @"^每(隔)?\s*([0-9]+|[一二两三四五六七八九十半]+)?\s*(个)?\s*(分钟|小时)");
        if (every.Success)
        {
            var unit = every.Groups[4].Value == "小时" ? 60 : 1;
            var amount = every.Groups[2].Value;
            var minutes = amount == "半" ? unit / 2 : (amount.Length == 0 ? 1 : ChineseNumber(amount) ?? 0) * unit;
            return Finished(new LocalScheduleRule.Every(minutes), sentence, every.Length, minutes >= 5);
        }
        var daily = Regex.Match(sentence,
            @"^(每天|每个工作日|工作日|每周([一二三四五六日天]))\s*(早上|早晨|上午|中午|下午|晚上)?\s*([0-9]{1,2}|[零一二两三四五六七八九十]+)\s*(点|:|：)\s*(半|[0-9]{1,2}分?|[零一二三四五六七八九十]+分)?");
        if (daily.Success && ChineseNumber(daily.Groups[4].Value) is { } hour)
        {
            if (daily.Groups[3].Value is "下午" or "晚上" or "中午" && hour < 11) hour += 12;
            var tail = daily.Groups[6].Value;
            var minute = tail == "半" ? 30 : ChineseNumber(tail.Replace("分", "")) ?? 0;
            var weekdays = daily.Groups[1].Value.Contains("工作日") ? new[] { 1, 2, 3, 4, 5 } : [];
            var day = "一二三四五六日".IndexOf(daily.Groups[2].Value.Replace("天", "日"), StringComparison.Ordinal);
            if (daily.Groups[2].Value.Length == 1 && day >= 0) weekdays = [day + 1];
            return Finished(new LocalScheduleRule.Daily(hour, minute, weekdays.ToValueList()), sentence, daily.Length, hour < 24 && minute < 60);
        }
        var english = Regex.Match(sentence, @"^(?i:every day|every weekday|daily) at ([0-9]{1,2})(?::([0-9]{2}))?\s*(?i:(am|pm))?");
        if (english.Success)
        {
            var h = int.Parse(english.Groups[1].Value);
            var half = english.Groups[3].Value.ToLowerInvariant();
            if (half == "pm" && h < 12) h += 12;
            if (half == "am" && h == 12) h = 0;
            var minute = english.Groups[2].Success ? int.Parse(english.Groups[2].Value) : 0;
            var weekdays = sentence.StartsWith("every weekday", StringComparison.OrdinalIgnoreCase) ? new[] { 1, 2, 3, 4, 5 } : [];
            return Finished(new LocalScheduleRule.Daily(h, minute, weekdays.ToValueList()), sentence, english.Length, h < 24 && minute < 60);
        }
        return null;
    }

    private static Draft? Finished(LocalScheduleRule rule, string sentence, int length, bool valid)
    {
        var prompt = sentence[length..].Trim(' ', '，', ',', '、', '的');
        // A time with nothing to do at it is not a task.
        return valid && prompt.Length >= 2 ? new Draft(rule, prompt) : null;
    }

    /// <summary>Digits, or Chinese numbers up to 99.</summary>
    private static int? ChineseNumber(string text)
    {
        if (int.TryParse(text, out var value)) return value;
        var parts = text.Split('十');
        static int? Digit(string s) => s.Length == 1 ? "零一二三四五六七八九".IndexOf(s[0] == '两' ? '二' : s[0]) is var i and >= 0 ? i : null : null;
        if (parts.Length == 1) return Digit(text);
        if (parts.Length != 2) return null;
        var tens = parts[0].Length == 0 ? 1 : Digit(parts[0]);
        var ones = parts[1].Length == 0 ? 0 : Digit(parts[1]);
        return tens is { } t && ones is { } o ? t * 10 + o : null;
    }
}
