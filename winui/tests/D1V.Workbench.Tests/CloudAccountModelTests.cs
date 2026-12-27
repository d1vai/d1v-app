using D1V.Core.Cloud;
using D1V.Core.Localization;
using D1V.Workbench.Cloud;

namespace D1V.Workbench.Tests;

public sealed class CloudAccountModelTests
{
    [Fact]
    public async Task OnlyChangedProfileFieldsAreSent()
    {
        var fake = new CloudFake();
        fake.Data["/api/user/info"] = """{"id":5,"company_name":"Acme","industry":"Food"}""";
        var model = new ProfileModel(new AccountPagesApi(fake.Api), fake.Account);
        await model.LoadAsync();
        Assert.Null(await model.SaveAsync("Acme", "", "Food"));
        Assert.DoesNotContain(fake.Requests, r => r.StartsWith("Put "));
        Assert.Equal(["company_website"], model.Changes("Acme", "a.example.com", "Food").Keys);
        Assert.Null(await model.SaveAsync("Acme", "a.example.com", "Food"));
        Assert.Contains("Put /api/user/info", fake.Requests);
        Assert.Empty(model.Changes("Acme", "a.example.com", "Food"));
    }

    [Theory]
    [InlineData("1234", "delete", true)]
    [InlineData("12", "DELETE", false)]
    [InlineData("1234", "remove", false)]
    public async Task DeletingTheAccountNeedsTheCodeAndTheWord(string code, string word, bool allowed)
    {
        var fake = new CloudFake();
        var model = new ProfileModel(new AccountPagesApi(fake.Api), fake.Account);
        await model.DeleteAccountAsync(code, word);
        Assert.Equal(allowed, fake.Requests.Contains("Delete /api/user/account"));
        Assert.Equal(!allowed, fake.Account.IsSignedIn);
    }

    [Fact]
    public async Task KeysAreCreatedOnRequestAndTheSecretIsNotKept()
    {
        var fake = new CloudFake();
        fake.Data["Get /api/user/api-keys"] = """[{"id":1,"name":"a","key_prefix":"d1v_ab"}]""";
        fake.Data["Post /api/user/api-keys"] = """{"api_key":"d1v_abcdefghijklmnopqrstuvwxyz"}""";
        var model = new ApiKeysModel(new AccountPagesApi(fake.Api));
        await model.LoadAsync();
        Assert.Equal(["Get /api/user/api-keys"], fake.Requests);
        Assert.Null((await model.CreateAsync("  ")).Key);
        var (key, error) = await model.CreateAsync("ci");
        Assert.Null(error);
        Assert.Equal("d1v_ab••••••••", ApiKeysModel.MaskedSecret(key!.Secret));
        Assert.DoesNotContain("uvwxyz", string.Join('|', model.Keys.Value!) + key);
        Assert.Null(await model.DeleteAsync(model.Keys.Value![0]));
        Assert.Empty(model.Keys.Value!);
    }

    [Fact]
    public void MonthsWithoutUsageAreFilled()
    {
        ProjectUsage Project(double cost) => new("p", "P", false, [new UsageMonth(2025, 12, cost)], cost, 0, 0);
        var totals = PlanModel.MonthlyTotals([Project(1), Project(2)], 3, new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal([(2025, 11, 0d), (2025, 12, 3d), (2026, 1, 0d)], totals.Select(t => (t.Year, t.Month, t.CostUsd)));
    }

    [Fact]
    public void PlanTextFollowsTheMac()
    {
        using var _ = L.Use("en");
        Assert.Equal("Build · Yearly", AccountText.OrderTitle(new OrderItem(1, "build-yearly", 100, "USD", "year", "package", "paid", null)));
        Assert.Equal("Granted by D1V · no end date",
            AccountText.SourceLine(new D1V.Core.Account.AccountMembership(D1V.Core.Account.AccountPlan.Build, Source: "grant")));
        Assert.Equal("$1,234.50", AccountText.Usd(1234.5));
        Assert.Equal("1.5K", AccountText.Tokens(1500));
    }
}
