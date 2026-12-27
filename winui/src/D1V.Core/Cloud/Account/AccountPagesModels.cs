using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

// AccountModels.swift, Billing.swift, CommerceModels.swift and the extra Membership.swift fields.

/// <summary>The profile fields the session's <see cref="AccountUser"/> does not carry (<c>GET /api/user/info</c>).</summary>
public sealed record UserProfile(string Picture = "", string CompanyName = "", string CompanyWebsite = "", string Industry = "",
    string Email = "", string InviteCode = "")
{
    public static UserProfile Read(JsonElement e) => new(
        Lenient.Str(e, "picture") ?? "",
        Lenient.Str(e, "company_name") ?? "",
        Lenient.Str(e, "company_website") ?? "",
        Lenient.Str(e, "industry") ?? "",
        Lenient.Str(e, "email") ?? "",
        Lenient.Str(e, "invite_code") ?? "");
}

/// <summary>A personal API key. The secret itself is only in <see cref="CreatedApiKey"/>.</summary>
public sealed record ApiKey(long Id, string Name, string KeyPrefix, string? CreatedAt = null, string? LastUsedAt = null,
    string? RevokedAt = null, string? OriginAppName = null)
{
    public bool IsRevoked => !string.IsNullOrEmpty(RevokedAt);

    public static ApiKey Read(JsonElement e) => new(
        Lenient.Long(e, "id") ?? 0,
        Lenient.Str(e, "name") ?? "",
        Lenient.Str(e, "key_prefix") ?? "",
        Lenient.Str(e, "created_at"),
        Lenient.Str(e, "last_used_at"),
        Lenient.Str(e, "revoked_at"),
        Lenient.Str(e, "origin_app_name"));
}

/// <summary>A new key: the only time its secret exists here. Never logged or stored.</summary>
public sealed class CreatedApiKey(string name, string secret)
{
    public string Name { get; } = name;
    public string Secret { get; } = secret;

    public override string ToString() => $"CreatedApiKey({Name}, secret hidden)";
}

public sealed record GitHubConnection(bool Configured, bool Connected, bool TokenValid, string? Login, string? AvatarUrl)
{
    public bool NeedsReconnect => Connected && !TokenValid;

    public static GitHubConnection Read(JsonElement e) => new(
        Lenient.Bool(e, "configured") ?? false,
        Lenient.Bool(e, "connected") ?? false,
        Lenient.Bool(e, "token_valid") ?? false,
        Lenient.Str(e, "github_login"),
        Lenient.Str(e, "github_avatar_url"));
}

/// <summary>What the plan includes beyond what <see cref="AccountMembership"/> reads.</summary>
public sealed record PlanDetails(AccountMembership Membership, string WorkspaceProfile, int WorkspaceStorageGib)
{
    public static PlanDetails Read(JsonElement e)
    {
        var limits = Lenient.Obj(e, "limits");
        return new(AccountMembership.Read(e),
            limits is { } a ? Lenient.Str(a, "workspace_profile") ?? "" : "",
            limits is { } b ? (int)(Lenient.Long(b, "workspace_storage_gib") ?? 0) : 0);
    }
}

public sealed record WalletBalances(double ExpiringUsd, string? ExpiringExpiresAt, double NonExpiringUsd, double TotalUsd)
{
    public static WalletBalances Read(JsonElement e)
    {
        var expiring = CloudJson.Double(e, "balance_expiring_usd") ?? 0;
        var permanent = CloudJson.Double(e, "balance_nonexpiring_usd") ?? 0;
        return new(expiring, Lenient.Str(e, "balance_expiring_expires_at"), permanent,
            CloudJson.Double(e, "total_balance_usd") ?? expiring + permanent);
    }
}

public enum CreditKind { Subscription, TopUp, Gift, Refund, Other }

public sealed record CreditIssuance(long Id, double AmountUsd, string Bucket, string Source, string? IssuedAt, string? ExpiresAt)
{
    public bool IsExpiring => Bucket.Equals("expiring", StringComparison.OrdinalIgnoreCase);

    public CreditKind Kind
    {
        get
        {
            var s = Source.ToLowerInvariant();
            bool Has(params string[] words) => words.Any(s.Contains);
            if (Has("refund")) return CreditKind.Refund;
            if (s.StartsWith("topup", StringComparison.Ordinal) || Has("top-up")) return CreditKind.TopUp;
            if (Has("subscription", "package", "renew")) return CreditKind.Subscription;
            return Has("grant", "gift", "admin", "promo", "invite", "signup", "bonus") ? CreditKind.Gift : CreditKind.Other;
        }
    }

    public static CreditIssuance Read(JsonElement e) => new(
        Lenient.Long(e, "id") ?? 0,
        CloudJson.Double(e, "amount_usd") ?? 0,
        Lenient.Str(e, "bucket") ?? "",
        Lenient.Str(e, "source") ?? "",
        Lenient.Str(e, "issued_at"),
        Lenient.Str(e, "expires_at"));
}

public sealed record OrderItem(long Id, string PackageName, long PriceCents, string Currency, string? Interval, string OrderType,
    string Status, string? CreatedAt)
{
    public bool IsTopUp => OrderType.Equals("topup", StringComparison.OrdinalIgnoreCase);

    public static OrderItem Read(JsonElement e) => new(
        Lenient.Long(e, "id") ?? 0,
        Lenient.Str(e, "package_name") ?? "",
        Lenient.Long(e, "package_price") ?? 0,
        (Lenient.Str(e, "package_currency") ?? "usd").ToUpperInvariant(),
        Lenient.Str(e, "package_interval"),
        Lenient.Str(e, "order_type") ?? "package",
        (Lenient.Str(e, "plan_status") ?? "").ToLowerInvariant(),
        Lenient.Str(e, "created_at"));
}

public sealed record UsageMonth(int Year, int Month, double CostUsd)
{
    public static UsageMonth Read(JsonElement e) => new(
        (int)(Lenient.Long(e, "year") ?? 0), (int)(Lenient.Long(e, "month") ?? 0), CloudJson.Double(e, "total_cost_usd") ?? 0);
}

public sealed record ProjectUsage(string ProjectId, string ProjectName, bool Archived, IReadOnlyList<UsageMonth> Monthly,
    double CostUsd, long InputTokens, long OutputTokens)
{
    public static ProjectUsage Read(JsonElement e) => new(
        Lenient.Str(e, "project_id") ?? "",
        Lenient.Str(e, "project_name") ?? "",
        Lenient.Bool(e, "archived") ?? false,
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("monthly", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Select(UsageMonth.Read).ToList() : [],
        CloudJson.Double(e, "total_cost_usd") ?? 0,
        Lenient.Long(e, "total_input_tokens") ?? 0,
        Lenient.Long(e, "total_output_tokens") ?? 0);
}

/// <summary>A plan on sale (<c>GET /api/package_info/package_info</c>). Buying happens on d1v.ai.</summary>
public sealed record PlanPackage(long Id, string Name, long PriceCents, long CreditCents, string? Interval, long IntervalCount,
    string CatalogGroup, bool ContactOnly)
{
    /// <summary>Build or Launch; null for anything else.</summary>
    public AccountPlan? Plan
    {
        get
        {
            var plan = AccountPlans.Parse(CatalogGroup);
            if (plan == AccountPlan.Free) plan = AccountPlans.Parse(Name.Split('-')[0]);
            return plan == AccountPlan.Free ? null : plan;
        }
    }

    public bool IsYearly => Interval?.ToLowerInvariant() switch
    {
        "year" => true,
        "month" => IntervalCount >= 12,
        _ => Name.EndsWith("yearly", StringComparison.OrdinalIgnoreCase) || Name.EndsWith("annual", StringComparison.OrdinalIgnoreCase),
    };

    public static PlanPackage Read(JsonElement e) => new(
        Lenient.Long(e, "id") ?? 0,
        Lenient.Str(e, "name") ?? "",
        Lenient.Long(e, "price") ?? 0,
        Lenient.Long(e, "credit_cents") ?? 0,
        Lenient.Str(e, "interval"),
        Lenient.Long(e, "interval_count") ?? 1,
        Lenient.Str(e, "catalog_group") ?? "",
        Lenient.Bool(e, "is_contact_only") ?? false);
}
