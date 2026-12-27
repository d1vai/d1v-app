using System.Text.RegularExpressions;

namespace D1V.Core.Voice;

/// <summary>What is in front when a command runs, as far as safety needs to know.</summary>
public sealed record VoiceFront
{
    public string App { get; init; } = "";
    public string Window { get; init; } = "";
    /// <summary>The window in front is D1V's own: approvals are shown there.</summary>
    public bool IsSelf { get; init; }
    /// <summary>The name of the control with the keyboard focus.</summary>
    public string Focused { get; init; } = "";
    public bool FocusIsText { get; init; }
    public bool FocusIsPassword { get; init; }
    /// <summary>The focus could not be read: keys that press things are refused.</summary>
    public bool FocusUnknown { get; init; }
    /// <summary>A terminal is in front: command line agents ask for permission there, answered by a key.</summary>
    public bool IsTerminal { get; init; }
}

/// <summary>
/// What speech may never do, and what must be confirmed on screen before it runs even though the
/// user said it: speech is misheard now and then.
/// </summary>
public static class VoiceSafety
{
    private static readonly string[] Destructive = ["delete", "remove", "trash", "erase", "send", "submit", "purchase", "buy", "pay", "checkout", "publish", "post",
        "confirm", "approve", "allow", "grant", "revoke", "format", "reset", "sign out", "log out", "uninstall", "empty",
        "删除", "移除", "清空", "抹掉", "发送", "提交", "购买", "支付", "付款", "下单", "发布", "确认", "允许", "授权", "批准",
        "格式化", "重置", "退出登录", "注销", "卸载", "回收站", "废纸篓", "转账", "同意"];

    /// <summary>Answers to a permission request. A spoken command never gives one, confirmed or not.</summary>
    private static readonly Regex Approval = new(
        @"\b(allow|approve|approval|grant|authorize|authorise|accept|agree|trust|bypass|permit|yes|run anyway|always)\b|允许|批准|授权|同意|接受|信任|绕过|仍要运行|始终|^是$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsDestructive(string label) => Destructive.Any(word => label.Contains(word, StringComparison.OrdinalIgnoreCase));

    public static bool IsApproval(string label) => Approval.IsMatch(label.Trim());

    /// <summary>The question to ask before <paramref name="step"/> (its subject), or null when it just runs.</summary>
    public static string? Confirmation(VoiceStep step) => step switch
    {
        VoiceStep.Click c when IsDestructive(c.Label) => c.Label,
        VoiceStep.QuitApp q => q.App.Name,
        VoiceStep.Key { Chord: "alt+f4" or "ctrl+shift+escape" } k => k.Name,
        _ => null,
    };

    /// <summary>Keys that press whatever has the focus, or a dialog's default button.</summary>
    public static bool Activates(string chord) => chord.EndsWith("return", StringComparison.Ordinal) || chord.EndsWith("space", StringComparison.Ordinal);

    /// <summary>
    /// Why <paramref name="step"/> must not run with <paramref name="front"/> in front, or null.
    /// The key of the reason is an <c>L</c> string.
    /// </summary>
    public static string? Refusal(VoiceStep step, VoiceFront front) => step switch
    {
        VoiceStep.Click c when IsApproval(c.Label) => ApprovalReason,
        // Pressing anything in D1V by voice could answer one of its permission cards.
        VoiceStep.Click when front.IsSelf => SelfReason,
        VoiceStep.Key k when Activates(k.Chord) && front.IsSelf => SelfReason,
        VoiceStep.Key k when Activates(k.Chord) && IsApproval(front.Focused) => ApprovalReason,
        VoiceStep.Key k when Activates(k.Chord) && front.FocusUnknown => UnknownReason,
        VoiceStep.Key k when Activates(k.Chord) && front.IsTerminal => TerminalReason,
        VoiceStep.Type when front.FocusIsPassword => PasswordReason,
        // "y" or "1" alone answers a command line prompt.
        VoiceStep.Type t when front.IsTerminal && t.Text.Trim().Length <= 3 => TerminalReason,
        VoiceStep.Type when front.IsSelf && !front.FocusIsText => SelfReason,
        _ => null,
    };

    public const string ApprovalReason = "Voice can’t approve a permission request. Answer it on screen.";
    public const string SelfReason = "Voice can’t press buttons in D1V. Do this on screen.";
    public const string TerminalReason = "Voice can’t answer prompts in a terminal. Press the key yourself.";
    public const string UnknownReason = "Voice can’t tell what Enter would press here. Press it yourself.";
    public const string PasswordReason = "That is a password field; type passwords yourself";
}
