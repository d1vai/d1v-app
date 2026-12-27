using System.Globalization;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

/// <summary>
/// The calls of AccountService.swift and the read-only part of CommerceService.swift. There is no
/// checkout or payment call here: buying happens on d1v.ai, in the browser.
/// </summary>
public sealed class AccountPagesApi(AccountApiClient client)
{
    private Func<string> Locale => () => client.Headers(null).GetValueOrDefault("X-D1V-Locale", "en");

    public async Task<UserProfile> ProfileAsync(CancellationToken ct = default) =>
        UserProfile.Read(CloudJson.Require(await client.Get("/api/user/info", ct).ConfigureAwait(false)));

    /// <summary>Only the changed fields: the server overwrites every field it receives.</summary>
    public async Task UpdateProfileAsync(IReadOnlyDictionary<string, string> changes, CancellationToken ct = default)
    {
        if (changes.Count == 0) return;
        var body = CloudJson.Body(changes.Select(c => (c.Key, (object)c.Value)).ToArray());
        await client.RequestAsync(AccountHttpMethod.Put, "/api/user/info", null, body, null, ct).ConfigureAwait(false);
    }

    public Task SendEmailCodeAsync(string email, bool hasEmail, CancellationToken ct = default) => hasEmail
        ? client.Post("/api/user/email/change/send", CloudJson.Body(("new_email", email), ("locale", Locale())), ct)
        : client.Post("/api/user/bind-email/send", CloudJson.Body(("email", email), ("locale", Locale())), ct);

    public Task ConfirmEmailAsync(string email, string code, bool hasEmail, CancellationToken ct = default) => hasEmail
        ? client.Post("/api/user/email/change/confirm", CloudJson.Body(("new_email", email), ("code", code)), ct)
        : client.Post("/api/user/bind-email/confirm", CloudJson.Body(("email", email), ("code", code)), ct);

    public Task SetPasswordAsync(string password, CancellationToken ct = default) =>
        client.Post("/api/user/password/set", CloudJson.Body(("password", password)), ct);

    public Task SendDeleteAccountCodeAsync(CancellationToken ct = default) =>
        client.Post("/api/user/account/delete/send", CloudJson.Body(("locale", Locale())), ct);

    public Task DeleteAccountAsync(string code, CancellationToken ct = default) =>
        client.RequestAsync(AccountHttpMethod.Delete, "/api/user/account", null, CloudJson.Body(("code", code)), TimeSpan.FromSeconds(120), ct);

    public async Task<IReadOnlyList<ApiKey>> ApiKeysAsync(CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/user/api-keys", ct).ConfigureAwait(false), ApiKey.Read, "items");

    public async Task<CreatedApiKey> CreateApiKeyAsync(string name, CancellationToken ct = default)
    {
        var e = CloudJson.Require(await client.Post("/api/user/api-keys", CloudJson.Body(("name", name)), ct).ConfigureAwait(false));
        var secret = Lenient.Str(e, "api_key");
        if (string.IsNullOrEmpty(secret)) throw new AccountApiException(AccountErrorKind.Decoding, "missing key");
        return new CreatedApiKey(name, secret);
    }

    /// <summary>Revokes the key, then removes it from the list for good.</summary>
    public async Task DeleteApiKeyAsync(ApiKey key, CancellationToken ct = default)
    {
        var path = "/api/user/api-keys/" + key.Id.ToString(CultureInfo.InvariantCulture);
        if (!key.IsRevoked) await client.RequestAsync(AccountHttpMethod.Delete, path, null, null, null, ct).ConfigureAwait(false);
        await client.RequestAsync(AccountHttpMethod.Delete, path + "/permanent", null, null, null, ct).ConfigureAwait(false);
    }

    public async Task<GitHubConnection> GitHubAsync(CancellationToken ct = default) =>
        GitHubConnection.Read(CloudJson.Require(await client.Get("/api/github-app/status", ct).ConfigureAwait(false)));

    public async Task<Uri> GitHubConnectUrlAsync(CancellationToken ct = default)
    {
        var e = CloudJson.Require(await client.Get("/api/github-app/connect-url", ct).ConfigureAwait(false));
        return CommunityLinks.Web(Lenient.Str(e, "url")) ?? throw new AccountApiException(AccountErrorKind.InvalidUrl);
    }

    public Task DisconnectGitHubAsync(CancellationToken ct = default) =>
        client.RequestAsync(AccountHttpMethod.Delete, "/api/github-app/disconnect", null, null, null, ct);

    public async Task<IReadOnlyList<AccountUser>> InviteesAsync(CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/user/invitations", ct).ConfigureAwait(false), AccountUser.Read, "items");

    public async Task<PlanDetails> PlanAsync(CancellationToken ct = default) =>
        PlanDetails.Read(CloudJson.Require(await client.Get("/api/user/membership", ct).ConfigureAwait(false)));

    public async Task<WalletBalances> BalancesAsync(CancellationToken ct = default) =>
        WalletBalances.Read(CloudJson.Require(await client.Get("/api/wallet/balances", ct).ConfigureAwait(false)));

    public async Task<IReadOnlyList<CreditIssuance>> CreditsAsync(CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/wallet/credit-issuances", ct, ("limit", "50")).ConfigureAwait(false), CreditIssuance.Read, "items");

    public async Task<IReadOnlyList<OrderItem>> OrdersAsync(CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/package_order/my-orders", ct, ("include_topups", "true"), ("limit", "50")).ConfigureAwait(false),
            OrderItem.Read, "items");

    public async Task<IReadOnlyList<ProjectUsage>> UsageAsync(int months, CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/billing/usage", ct, ("months", months.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false),
            ProjectUsage.Read, "projects");

    public async Task<IReadOnlyList<PlanPackage>> PackagesAsync(CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/package_info/package_info", ct, ("public_only", "true")).ConfigureAwait(false), PlanPackage.Read, "items");
}
