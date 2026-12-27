using System.Text;
using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Core.Tests;

/// <summary>The account pages' client over a fake HTTP handler.</summary>
public sealed class CloudAccountApiTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<(string Line, string Body)> Requests { get; } = [];
        public Dictionary<string, string> Data { get; } = [];

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(($"{request.Method} {request.Url.PathAndQuery}", request.Body is { } b ? Encoding.UTF8.GetString(b) : ""));
            var data = Data.GetValueOrDefault(request.Url.AbsolutePath, "null");
            return Task.FromResult(new AccountHttpResponse(200, Encoding.UTF8.GetBytes($$"""{"code":0,"msg":"ok","data":{{data}}}""")));
        }
    }

    private static (AccountPagesApi Api, FakeHttp Http) Make()
    {
        var http = new FakeHttp();
        return (new AccountPagesApi(new AccountApiClient(http, new Uri("http://127.0.0.1:9/")) { Token = "test-token" }), http);
    }

    [Fact]
    public async Task ANewKeysSecretNeverShowsInText()
    {
        var (api, http) = Make();
        http.Data["/api/user/api-keys"] = """{"api_key":"d1v_super_secret","item":{"id":1}}""";
        var key = await api.CreateApiKeyAsync("laptop");
        Assert.Equal("d1v_super_secret", key.Secret);
        Assert.DoesNotContain("secret_", key.ToString().Replace("secret hidden", ""));
        Assert.DoesNotContain("d1v_super_secret", key.ToString());
    }

    [Fact]
    public async Task DeletingRevokesFirstUnlessRevoked()
    {
        var (api, http) = Make();
        await api.DeleteApiKeyAsync(new ApiKey(3, "a", "d1v_"));
        await api.DeleteApiKeyAsync(new ApiKey(4, "b", "d1v_", RevokedAt: "2026-01-01T00:00:00"));
        Assert.Equal(["Delete /api/user/api-keys/3", "Delete /api/user/api-keys/3/permanent", "Delete /api/user/api-keys/4/permanent"],
            http.Requests.Select(r => r.Line));
    }

    [Fact]
    public async Task EmailCodesGoToTheRightEndpoint()
    {
        var (api, http) = Make();
        await api.SendEmailCodeAsync("a@example.com", hasEmail: true);
        await api.ConfirmEmailAsync("a@example.com", "1234", hasEmail: false);
        await api.UpdateProfileAsync(new Dictionary<string, string>());
        Assert.Equal(["Post /api/user/email/change/send", "Post /api/user/bind-email/confirm"], http.Requests.Select(r => r.Line));
        Assert.Contains("\"new_email\":\"a@example.com\"", http.Requests[0].Body);
    }

    [Fact]
    public async Task WalletAndPlansAreRead()
    {
        var (api, http) = Make();
        http.Data["/api/wallet/balances"] = """{"balance_expiring_usd":"2.5","balance_nonexpiring_usd":1}""";
        Assert.Equal(3.5, (await api.BalancesAsync()).TotalUsd);
        http.Data["/api/package_info/package_info"] = """[{"id":1,"name":"build-yearly","price":19000,"interval":"year"}]""";
        var package = Assert.Single(await api.PackagesAsync());
        Assert.Equal((AccountPlan.Build, true), (package.Plan!.Value, package.IsYearly));
        Assert.Contains("public_only=true", http.Requests[^1].Line);
    }

    [Fact]
    public async Task GitHubOnlyOpensWebAddresses()
    {
        var (api, http) = Make();
        http.Data["/api/github-app/connect-url"] = """{"url":"file:///c:/windows"}""";
        await Assert.ThrowsAsync<AccountApiException>(() => api.GitHubConnectUrlAsync());
    }
}
