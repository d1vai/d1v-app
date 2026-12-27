using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud;

/// <summary>Personal API keys (APIKeysView). The secret of a new key is handed to the caller, never kept here.</summary>
public sealed class ApiKeysModel(AccountPagesApi api)
{
    public CloudRemote<IReadOnlyList<ApiKey>> Keys { get; } = new();

    public Task LoadAsync() => Keys.LoadAsync(() => api.ApiKeysAsync());

    public async Task<(CreatedApiKey? Key, string? Error)> CreateAsync(string name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return (null, "");
        CreatedApiKey? created = null;
        var error = await CloudAction.RunAsync(async () => created = await api.CreateApiKeyAsync(trimmed));
        return (created, error);
    }

    /// <summary>Permanent; the view confirms first. A failure reloads: the key may be revoked but not removed.</summary>
    public async Task<string?> DeleteAsync(ApiKey key)
    {
        var error = await CloudAction.RunAsync(() => api.DeleteApiKeyAsync(key));
        if (error is null) Keys.Set((Keys.Value ?? []).Where(k => k.Id != key.Id).ToList());
        else await LoadAsync();
        return error;
    }

    public static string Masked(string prefix) => prefix + "••••••••";
    public static string MaskedSecret(string secret) => Masked(secret[..Math.Min(6, secret.Length / 4)]);
}

/// <summary>The GitHub connection (GitHubConnectionView).</summary>
public sealed class GitHubModel(AccountPagesApi api)
{
    public CloudRemote<GitHubConnection> Connection { get; } = new();

    public Task LoadAsync() => Connection.LoadAsync(() => api.GitHubAsync());

    /// <summary>The page to open in the browser.</summary>
    public async Task<(Uri? Url, string? Error)> ConnectAsync()
    {
        Uri? url = null;
        var error = await CloudAction.RunAsync(async () => url = await api.GitHubConnectUrlAsync());
        return (url, error);
    }

    public async Task<string?> DisconnectAsync()
    {
        var error = await CloudAction.RunAsync(() => api.DisconnectGitHubAsync());
        if (error is null) await LoadAsync();
        return error;
    }
}

/// <summary>The invite code and who joined with it (InvitesView).</summary>
public sealed class InvitesModel(AccountPagesApi api)
{
    public CloudRemote<UserProfile> Profile { get; } = new();
    public CloudRemote<IReadOnlyList<AccountUser>> People { get; } = new();

    public string Code => Profile.Value?.InviteCode ?? "";

    public static Uri InviteLink(string code) => new("https://www.d1v.ai/login?invite=" + Uri.EscapeDataString(code));

    public Task LoadAsync() => Task.WhenAll(
        Profile.LoadAsync(() => api.ProfileAsync()),
        People.LoadAsync(() => api.InviteesAsync()));
}

/// <summary>Plan, limits, wallet and history, read only (PlanUsageView). Buying and cancelling are on d1v.ai.</summary>
public sealed class PlanModel(AccountPagesApi api, AccountStore account)
{
    public CloudRemote<PlanDetails> Plan { get; } = new();
    public CloudRemote<WalletBalances> Balances { get; } = new();
    public CloudRemote<IReadOnlyList<CreditIssuance>> Credits { get; } = new();
    public CloudRemote<IReadOnlyList<OrderItem>> Orders { get; } = new();
    public CloudRemote<IReadOnlyList<ProjectUsage>> Usage { get; } = new();
    public CloudRemote<IReadOnlyList<PlanPackage>> Packages { get; } = new();
    public int Months { get; private set; } = 6;

    public Task LoadAsync() => Task.WhenAll(
        Plan.LoadAsync(() => api.PlanAsync()),
        // The rest of the app reads the session's copy of the plan.
        account.RefreshMembershipAsync(),
        Balances.LoadAsync(() => api.BalancesAsync()),
        Credits.LoadAsync(() => api.CreditsAsync()),
        Orders.LoadAsync(() => api.OrdersAsync()),
        LoadUsageAsync(Months),
        Packages.LoadAsync(() => api.PackagesAsync()));

    public Task LoadUsageAsync(int months)
    {
        Months = months;
        return Usage.LoadAsync(() => api.UsageAsync(months));
    }

    /// <summary>Cost per month over all projects, oldest first, empty months included.</summary>
    public static IReadOnlyList<UsageMonth> MonthlyTotals(IReadOnlyList<ProjectUsage> projects, int months, DateTimeOffset now)
    {
        var first = new DateOnly(now.UtcDateTime.Year, now.UtcDateTime.Month, 1);
        var sums = projects.SelectMany(p => p.Monthly).GroupBy(m => (m.Year, m.Month)).ToDictionary(g => g.Key, g => g.Sum(m => m.CostUsd));
        return Enumerable.Range(0, months).Select(i => first.AddMonths(i - months + 1))
            .Select(d => new UsageMonth(d.Year, d.Month, sums.GetValueOrDefault((d.Year, d.Month)))).ToList();
    }
}
