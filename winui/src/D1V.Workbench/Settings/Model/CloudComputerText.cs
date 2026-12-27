using System.Globalization;
using D1V.Core.Protocol;
using D1V.Core.Store;
using D1V.Workbench.Common;

namespace D1V.Workbench.Settings;

/// <summary>The words of Cloud Computer (CloudComputerText.swift).</summary>
public static class CloudComputerText
{
    public static readonly IReadOnlyList<LocalRemoteAccess> Levels = [LocalRemoteAccess.View, LocalRemoteAccess.Control, LocalRemoteAccess.Full];

    /// <summary>The state in plain words, as the account menu and the settings say it.</summary>
    public static string Line(LocalRemoteControl remote) => remote.State switch
    {
        CloudComputerState.SignedOut => ViewStrings.T("Cloud_SignedOut"),
        CloudComputerState.Off => ViewStrings.T("Cloud_Off"),
        CloudComputerState.Connecting => ViewStrings.T("Cloud_Connecting"),
        CloudComputerState.Ready => ViewStrings.T("Cloud_Ready"),
        CloudComputerState.Connected => remote.ConnectedCount == 1
            ? ViewStrings.T("Cloud_OneConnected") : ViewStrings.TF("Cloud_Connected", remote.ConnectedCount),
        CloudComputerState.Asking => ViewStrings.TF("Cloud_Asking", remote.Requests.FirstOrDefault()?.Name ?? ""),
        CloudComputerState.Offline => ViewStrings.T("Cloud_Offline"),
        CloudComputerState.Paused => ViewStrings.T("Cloud_Paused"),
        _ => ViewStrings.T("Cloud_Rejected"),
    };

    public static string Title(LocalRemoteAccess access) => ViewStrings.T(access switch
    {
        LocalRemoteAccess.View => "Cloud_View",
        LocalRemoteAccess.Control => "Cloud_Control",
        LocalRemoteAccess.Full => "Cloud_Full",
        _ => "Cloud_Unknown",
    });

    public static string Explanation(LocalRemoteAccess access) => ViewStrings.T(access switch
    {
        LocalRemoteAccess.View => "Cloud_ViewDetail",
        LocalRemoteAccess.Control => "Cloud_ControlDetail",
        LocalRemoteAccess.Full => "Cloud_FullDetail",
        _ => "Cloud_UnknownDetail",
    });

    /// <summary>"482 193".</summary>
    public static string Code(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;

    /// <summary>A tablet or a phone glyph, by what the device says it is.</summary>
    public static string Glyph(string platform, string model) =>
        platform == "ipados" || model.StartsWith("iPad", StringComparison.Ordinal) ? "\uE70A" : "\uE8EA";

    public static string Compare(LocalRemoteRequest request) =>
        request.Platform == "ipados" || request.Model.StartsWith("iPad", StringComparison.Ordinal) ? ViewStrings.TF("Cloud_Compare", "iPad")
        : request.Platform == "ios" ? ViewStrings.TF("Cloud_Compare", "iPhone")
        : ViewStrings.T("Cloud_ComparePhone");

    public static string Seen(LocalRemoteDevice device, DateTimeOffset now)
    {
        if (device.Online) return ViewStrings.T("Cloud_ConnectedNow");
        if (device.LastSeenAt <= 0) return ViewStrings.T("Cloud_NeverConnected");
        var ago = now - DateTimeOffset.FromUnixTimeMilliseconds(device.LastSeenAt);
        var when = ago.TotalMinutes < 60 ? ViewStrings.TF("Cloud_MinutesAgo", Math.Max((int)ago.TotalMinutes, 1))
            : ago.TotalHours < 24 ? ViewStrings.TF("Cloud_HoursAgo", (int)ago.TotalHours)
            : DateTimeOffset.FromUnixTimeMilliseconds(device.LastSeenAt).ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
        return ViewStrings.TF("Cloud_LastSeen", when);
    }

    /// <summary>Why the plan pauses this PC, as far as the daemon knows the plan.</summary>
    public static string Paused(string? plan, int? maxComputers)
    {
        if (plan is not { Length: > 0 } || maxComputers is not > 0) return ViewStrings.T("Cloud_PausedDetail");
        var name = char.ToUpper(plan[0], CultureInfo.InvariantCulture) + plan[1..];
        return maxComputers == 1 ? ViewStrings.TF("Cloud_PausedOne", name) : ViewStrings.TF("Cloud_PausedMany", name, maxComputers);
    }
}
