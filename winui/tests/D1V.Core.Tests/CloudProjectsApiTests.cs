using System.Text;
using System.Text.Json;
using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Core.Tests;

/// <summary>The project calls against a fake HTTP handler: the Mac's paths and bodies, and its lenient reading.</summary>
public sealed class CloudProjectsApiTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<AccountHttpRequest> Requests { get; } = [];
        public Queue<(int Status, string Body)> Answers { get; } = new();

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var (status, body) = Answers.Dequeue();
            return Task.FromResult(new AccountHttpResponse(status, Encoding.UTF8.GetBytes(body)));
        }
    }

    private static (ProjectsApi Api, FakeHttp Http) Make(string? data = null)
    {
        var http = new FakeHttp();
        if (data is not null) http.Answers.Enqueue((200, $$"""{"code":0,"msg":"ok","data":{{data}}}"""));
        var client = new AccountApiClient(http, new Uri("http://127.0.0.1:9/")) { Token = "test-token" };
        return (new ProjectsApi(client), http);
    }

    private static string Sent(AccountHttpRequest r) => $"{r.Method} {r.Url.PathAndQuery}";
    private static JsonElement Body(AccountHttpRequest r) => JsonDocument.Parse(r.Body!).RootElement;

    [Fact]
    public async Task ListsAndReadsLeniently()
    {
        var (api, http) = Make("""
            [{"id":7,"project_name":"Shop","project_description":"d","updated_at":"2026-12-01T08:00:00","user_id":"3","tags":["web",1],
              "latest_preview_url":"shop.example.com","project_database_id":"0","project_pay_id":" ","repository_default_branch":"main"}]
            """);
        var project = Assert.Single(await api.ListAsync(organizationId: 5));
        Assert.Equal("Get /api/projects?organization_id=5", Sent(http.Requests[0]));
        Assert.True(http.Requests[0].HasAuthorization);
        Assert.Equal("7", project.Id);
        Assert.Equal(3, project.UserId);
        Assert.Equal(["web"], project.Tags);
        Assert.Equal("active", project.Status);
        Assert.Equal("https://shop.example.com/", project.PreviewUrl!.AbsoluteUri);
        Assert.Null(project.ProductionUrl);
        Assert.False(project.HasDatabase);
        Assert.False(project.HasPayments);
        Assert.Equal("main", project.CurrentBranch);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), project.UpdatedDate);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///c:/windows/system32/calc.exe")]
    [InlineData("ms-settings://x")]
    [InlineData("https://user:pw@example.com")]
    public void OnlyWebAddressesAreOpened(string raw) => Assert.Null(CloudLinks.Web(raw));

    [Fact]
    public async Task CreateSendsTheMacsBody()
    {
        var (api, http) = Make("""{"project":{"id":"p1","project_name":"Bakery"}}""");
        var project = await api.CreateAsync(new CreateProjectRequest("A bakery", " "));
        Assert.Equal("p1", project.Id);
        var sent = http.Requests[0];
        Assert.Equal("Post /api/projects/create-with-integrations", Sent(sent));
        Assert.Equal(ProjectsApi.CreateTimeout, sent.Timeout);
        var body = Body(sent);
        Assert.Equal("A bakery", body.GetProperty("prompt").GetString());
        Assert.Equal(120, body.GetProperty("max_desc_len").GetInt32());
        Assert.False(body.GetProperty("enable_pay").GetBoolean());
        Assert.True(body.GetProperty("enable_database").GetBoolean());
        Assert.False(body.TryGetProperty("template_repo", out _));
    }

    [Fact]
    public async Task PlanLimitIsItsOwnKind()
    {
        var (api, http) = Make();
        http.Answers.Enqueue((200, """{"code":40301,"msg":"limit","data":null}"""));
        var error = await Assert.ThrowsAsync<AccountApiException>(() => api.CreateAsync(new CreateProjectRequest("A bakery")));
        Assert.Equal(AccountErrorKind.ProjectLimitReached, error.Kind);
    }

    [Fact]
    public async Task OtherCallsUseTheMacsPaths()
    {
        var (api, http) = Make("""[{"template_repo":"o/r","name":"T","rank":"2"}]""");
        Assert.Equal(2, Assert.Single(await api.TemplatesAsync()).Rank);
        http.Answers.Enqueue((200, """{"code":0,"msg":"ok","data":{"id":"a/b"}}"""));
        http.Answers.Enqueue((200, """{"code":0,"msg":"ok","data":null}"""));
        http.Answers.Enqueue((200, """{"code":0,"msg":"ok","data":null}"""));
        http.Answers.Enqueue((200, """{"code":0,"msg":"ok","data":null}"""));
        await api.ProjectAsync("a/b");
        Assert.Null(await api.UpdateAsync("p", "n", "s", "e"));
        await api.DeleteAsync("p");
        await api.TransferAsync("p", "new@example.com");
        Assert.Equal(
            ["Get /api/projects/templates", "Get /api/projects/a%2Fb", "Put /api/projects/p", "Delete /api/projects/p", "Post /api/projects/p/transfer"],
            http.Requests.Select(Sent));
        Assert.Equal("n", Body(http.Requests[2]).GetProperty("project_name").GetString());
        Assert.Equal("new@example.com", Body(http.Requests[4]).GetProperty("target_email").GetString());
    }

    [Theory]
    [InlineData("""[{"id":"d1","status":"ready","environment":"Production","git_commit_message":"Fix\nmore","commit_hash":"0123456789"}]""")]
    [InlineData("""{"deployments":[{"id":"d1","status":"ready","environment":"prod","git_commit_message":"Fix\nmore","git_commit_sha":"0123456789"}]}""")]
    [InlineData("""{"items":[{"id":"d1","status":"succeeded","environment":"prod","git_commit_message":"Fix","git_commit_sha":"0123456"}]}""")]
    public async Task DeploymentsComeWrappedOrBare(string data)
    {
        var (api, http) = Make(data);
        var d = Assert.Single(await api.DeploymentsAsync("p1"));
        Assert.Equal("Get /api/deployment/p1/deployments?limit=50", Sent(http.Requests[0]));
        Assert.Equal(DeploymentState.Success, d.State);
        Assert.True(d.IsProduction);
        Assert.Equal("Fix", d.CommitTitle);
        Assert.Equal("0123456", d.ShortSha);
    }

    [Fact]
    public async Task AListThatIsNotAListFails()
    {
        var (api, _) = Make("""{"oops":1}""");
        var error = await Assert.ThrowsAsync<AccountApiException>(() => api.ListAsync());
        Assert.Equal(AccountErrorKind.Decoding, error.Kind);
    }
}
