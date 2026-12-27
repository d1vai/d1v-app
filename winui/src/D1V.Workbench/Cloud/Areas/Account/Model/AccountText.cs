using System.Globalization;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Core.Localization;

namespace D1V.Workbench.Cloud;

/// <summary>Formatting of the plan and account pages (PlanFormatting.swift).</summary>
public static class AccountText
{
    private static CultureInfo Culture => CultureInfo.GetCultureInfo(L.IsChinese ? "zh-CN" : "en-US");

    /// <summary>Wallet credit is always held in US dollars.</summary>
    public static string Usd(double value) => (value < 0 ? "-" : "") + "$" + Math.Abs(value).ToString("N2", CultureInfo.InvariantCulture);

    public static string Money(long cents, string currency) => currency == "USD"
        ? Usd(cents / 100.0)
        : (cents / 100.0).ToString("N2", CultureInfo.InvariantCulture) + " " + currency;

    public static string Day(string? raw) => CloudDates.Parse(raw) is { } date ? date.ToLocalTime().ToString("d", Culture) : "";

    public static string Tokens(long count) => count switch
    {
        >= 1_000_000 => (count / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (count / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => count.ToString(CultureInfo.InvariantCulture),
    };

    public static string Profile(string profile) => CloudStrings.T(profile.ToLowerInvariant() switch
    {
        "performance" => "Account_Profile_Performance",
        "standard" => "Account_Profile_Standard",
        _ => "Account_Profile_Basic",
    });

    /// <summary>Where the plan comes from and how long it lasts.</summary>
    public static string SourceLine(AccountMembership m)
    {
        if (m.Plan == AccountPlan.Free) return CloudStrings.T("Account_Source_Free");
        var until = Day(m.ExpiresAt);
        if (m.Source == "grant")
            return until.Length > 0 ? CloudStrings.TF("Account_Source_GrantUntil", until) : CloudStrings.T("Account_Source_Grant");
        return until.Length > 0 ? CloudStrings.TF("Account_Source_Ends", until) : CloudStrings.T("Account_Source_Active");
    }

    public static string Credit(CreditKind kind) => CloudStrings.T("Account_Credit_" + kind);

    public static string OrderTitle(OrderItem order)
    {
        if (order.IsTopUp) return CloudStrings.T("Account_Credit_TopUp");
        var plan = AccountPlans.Parse(order.PackageName.Split('-')[0]);
        if (plan == AccountPlan.Free) return order.PackageName;
        return order.Interval?.ToLowerInvariant() switch
        {
            "year" => plan.DisplayName() + " · " + CloudStrings.T("Account_Yearly"),
            "month" => plan.DisplayName() + " · " + CloudStrings.T("Account_Monthly"),
            _ => plan.DisplayName(),
        };
    }

    public static string OrderStatus(string status) => status switch
    {
        "paid" => CloudStrings.T("Account_Order_Paid"),
        "cancelled" or "canceled" => CloudStrings.T("Account_Order_Cancelled"),
        "past_due" => CloudStrings.T("Account_Order_Failed"),
        _ => L.CapitalizeFirst(status),
    };
}
