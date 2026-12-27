using System.Text;
using System.Text.Json;
using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Core.Tests;

/// <summary>The project pages' calls against a fake HTTP handler, and their rules.</summary>
public sealed class CloudProjectsDetailTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<AccountHttpRequest> Requests { get; } = [];
        public string Data { get; set; } = "null";

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AccountHttpResponse(200, Encoding.UTF8.GetBytes($$"""{"code":0,"msg":"ok","data":{{Data}}}""")));
        }
    }

    private static (ProjectDetailApi Api, FakeHttp Http) Make(string data = "null")
    {
        var http = new FakeHttp { Data = data };
        var client = new AccountApiClient(http, new Uri("http://127.0.0.1:9/")) { Token = "test-token" };
        return (new ProjectDetailApi(client, "p1"), http);
    }

    private static string Sent(AccountHttpRequest r) => $"{r.Method} {r.Url.PathAndQuery}";
    private static JsonElement Body(AccountHttpRequest r) => JsonDocument.Parse(r.Body!).RootElement;
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public async Task EnvVarsAreReadMaskedUnlessAsked()
    {
        var (api, http) = Make("""[{"id":"4","key":"API_KEY","value":"***","value_preview":"sk-…9","environment":"production","source":"platform"}]""");
        var variable = Assert.Single(await api.EnvVarsAsync(EnvScope.Prod));
        await api.EnvVarsAsync(EnvScope.Dev, showValues: true);
        Assert.Equal("Get /api/projects/p1/env-vars?environment=prod", Sent(http.Requests[0]));
        Assert.Equal("Get /api/projects/p1/env-vars?environment=dev&show_values=true", Sent(http.Requests[1]));
        Assert.Equal((4L, EnvScope.Prod, true, true), (variable.Id, variable.Scope, variable.IsMasked, variable.IsPlatformManaged));
    }

    [Fact]
    public void SecretsStayOutOfToString()
    {
        Assert.DoesNotContain("s3cret", new ProjectEnvVar(1, "A", "s3cret").ToString());
        Assert.DoesNotContain("s3cret", new EnvExport("A=s3cret", ".env").ToString());
    }

    [Theory]
    [InlineData("password_hash", "x", true)]
    [InlineData("apiKey", "x", true)]
    [InlineData("url", "postgres://u:pw@host/db", true)]
    [InlineData("url", "https://example.com/a", false)]
    [InlineData("name", "Bakery", false)]
    [InlineData("token", "", false)]
    public void SecretLookingCellsAreHidden(string name, string value, bool hidden) => Assert.Equal(hidden, SecretText.Looks(name, value));

    [Fact]
    public async Task ARowChangeWithoutConditionsIsNeverSent()
    {
        var (api, http) = Make();
        var table = new DatabaseTable("public", "users", "table", [], ["id"]);
        var none = new Dictionary<string, JsonElement>();
        await Assert.ThrowsAsync<ArgumentException>(() => api.DeleteRowAsync(table, EnvScope.Prod, none));
        await Assert.ThrowsAsync<ArgumentException>(() => api.UpdateRowAsync(table, EnvScope.Prod, none, none));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void ARowIsIdentifiedByItsKeyElseByItsScalars()
    {
        var row = new DatabaseRow(new Dictionary<string, JsonElement> { ["id"] = Json("3"), ["name"] = Json("\"a\""), ["meta"] = Json("{}"), ["gone"] = Json("null") });
        Assert.Equal(["id"], row.Identity(new DatabaseTable("public", "t", "table", [], ["id"])).Keys);
        Assert.Equal(["id", "name"], row.Identity(new DatabaseTable("public", "t", "table", [], [])).Keys.Order());
        Assert.Equal("""{"id":3,"name":"a","meta":{},"gone":null}""", row.ToJson());
    }

    [Theory]
    [InlineData("integer", "12", "12")]
    [InlineData("numeric", "1.50", "1.50")]
    [InlineData("boolean", "Yes", "true")]
    [InlineData("jsonb", "[1]", "[1]")]
    [InlineData("integer", "abc", null)]
    [InlineData("jsonb", "{", null)]
    public void TypedCellsBecomeJson(string type, string text, string? json) =>
        Assert.Equal(json, DatabaseRow.Parse(text, new DatabaseColumn("c", type))?.GetRawText());

    [Fact]
    public void TextCellsKeepTheirCharacters() =>
        Assert.Equal("a \"b\"\n中", DatabaseRow.Parse("a \"b\"\n中", new DatabaseColumn("c"))!.Value.GetString());

    [Fact]
    public void AReleaseNeedsItsValuesAndTheReuseConfirmation()
    {
        var preflight = ReleasePreflight.From(Json("""
            {"first_release":true,"database":{"can_copy_development_data":true},"variables":[
              {"key":"A","recommended_action":"reuse_dev"},{"key":"B","prod_configured":true},{"key":"C"}]}
            """));
        var draft = new ReleaseDraft(preflight);
        Assert.Equal(ReleaseEnvAction.ReuseDev, draft.Actions["A"]);
        Assert.Equal(ReleaseEnvAction.UseProdExisting, draft.Actions["B"]);
        Assert.DoesNotContain(ReleaseEnvAction.UseProdExisting, draft.Available(preflight.Variables[2]));
        Assert.False(draft.CanSubmit);
        draft.ConfirmedReuse = true;
        draft.Actions["C"] = ReleaseEnvAction.SetProd;
        Assert.False(draft.CanSubmit);
        draft.Values["C"] = "live";
        Assert.True(draft.CanSubmit);
        var body = Json(Encoding.UTF8.GetString(draft.ToJson("p1", DateTimeOffset.UnixEpoch)));
        Assert.True(body.GetProperty("confirm_managed_reuse").GetBoolean());
        Assert.False(body.GetProperty("copy_development_data").GetBoolean());
        var decisions = body.GetProperty("environment_decisions").EnumerateArray().ToList();
        Assert.Equal(["reuse_dev", "use_prod_existing", "set_prod"], decisions.Select(d => d.GetProperty("action").GetString()));
        Assert.False(decisions[0].TryGetProperty("value", out _));
        Assert.Equal("live", decisions[2].GetProperty("value").GetString());
    }

    [Fact]
    public void AnOldStatusIsNotBelievedDuringTheGracePeriod()
    {
        var start = DateTimeOffset.UnixEpoch;
        var tracker = new PreviewDeployTracker(start);
        var ready = new DeployResponse(true, Url: "a.example.com");
        Assert.Equal(PreviewDeployPhase.Building, tracker.Interpret(ready, start.AddSeconds(2)).Phase);
        Assert.Equal("BUILDING", tracker.Interpret(new DeployResponse(false, "Deployment state: building"), start.AddSeconds(3)).Detail);
        var done = tracker.Interpret(ready, start.AddSeconds(4));
        Assert.Equal((PreviewDeployPhase.Ready, "https://a.example.com/"), (done.Phase, done.Url!.AbsoluteUri));
    }

    [Theory]
    [InlineData("https://Shop.Example.com/path", true)]
    [InlineData("localhost", false)]
    [InlineData("a_b.example.com", false)]
    [InlineData("-a.example.com", false)]
    public void DomainNamesAreChecked(string name, bool valid) => Assert.Equal(valid, DomainName.IsValid(name));

    [Fact]
    public async Task TheCallsUseTheMacsPaths()
    {
        var (api, http) = Make("{}");
        await api.DeployPreviewAsync();
        await api.PreflightAsync();
        await api.AddDomainAsync("a.example.com");
        Assert.Equal(["Post /api/deployment/p1/preview", "Get /api/deployment/p1/release-preflight", "Post /api/deployment/p1/domains"],
            http.Requests.Select(Sent));
        Assert.Equal("a.example.com", Body(http.Requests[2]).GetProperty("domain").GetString());
    }
}
