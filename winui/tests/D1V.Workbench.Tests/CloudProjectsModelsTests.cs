using System.Text;
using System.Text.Json;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Core.Cloud.Shells;
using D1V.Core.Store;
using D1V.Workbench.Cloud;
using D1V.Workbench.Cloud.Areas.Projects;
using D1V.Workbench.Cloud.Areas.Terminal;

namespace D1V.Workbench.Tests;

/// <summary>The project tabs' and the terminal's models over a fake HTTP handler.</summary>
public sealed class CloudProjectsModelsTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<string> Requests { get; } = [];
        /// <summary>"Method path" to the data answered, in turn; the last one stays.</summary>
        public Dictionary<string, Queue<string>> Data { get; } = [];

        public void Answer(string request, params string[] data) => Data[request] = new(data);

        public Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            var key = $"{request.Method} {request.Url.AbsolutePath}";
            Requests.Add(key);
            var found = Data.TryGetValue(key, out var queue);
            var data = !found ? "null" : queue!.Count > 1 ? queue.Dequeue() : queue.Peek();
            var body = data.StartsWith('!') ? data[1..] : $$"""{"code":0,"msg":"ok","data":{{data}}}""";
            return Task.FromResult(new AccountHttpResponse(found ? 200 : 404, Encoding.UTF8.GetBytes(body)));
        }
    }

    private sealed class ImmediateUi : IUiDispatcher
    {
        public bool HasThreadAccess => true;
        public void Post(Action action) => action();
    }

    private static (ProjectDetailApi Api, FakeHttp Http, AccountApiClient Client) Make()
    {
        var http = new FakeHttp();
        var client = new AccountApiClient(http, new Uri("http://127.0.0.1:9/")) { Token = "test-token" };
        return (new ProjectDetailApi(client, "p1"), http, client);
    }

    private static DeployModel Deploy(ProjectDetailApi api, Action finished)
    {
        var now = DateTimeOffset.UnixEpoch;
        return new DeployModel(api, () => { finished(); return Task.CompletedTask; }, (_, _) => Task.CompletedTask, () => now = now.AddSeconds(15));
    }

    [Fact]
    public async Task APreviewIsFollowedUntilItIsReady()
    {
        var (api, http, _) = Make();
        var finished = 0;
        http.Answer("Post /api/deployment/p1/preview", """{"success":true}""");
        http.Answer("Get /api/deployment/p1/preview/status", """{"success":false,"message":"Deployment state: BUILDING"}""",
            """{"success":true,"vercel_url":"a.example.com"}""");
        var model = Deploy(api, () => finished++);
        await model.DeployPreviewAsync();
        Assert.Equal(PreviewDeployPhase.Ready, model.Preview.Phase);
        Assert.Equal(2, finished);
    }

    [Fact]
    public async Task AReleaseIsFollowedToItsEndAndDroppedPollsAreForgiven()
    {
        var (api, http, _) = Make();
        http.Answer("Post /api/deployment/p1/releases", """{"release_id":"r1","status":"pending"}""");
        http.Answer("Get /api/deployment/p1/releases/r1", "!oops", """{"release_id":"r1","status":"succeeded","phase":"completed"}""");
        var model = Deploy(api, () => { });
        await model.StartReleaseAsync(new ReleaseDraft(new ReleasePreflight(false, "isolated", "ready", "ready", false, [])));
        Assert.True(model.Release!.IsSucceeded);
        Assert.Null(model.ReleaseError);
    }

    [Fact]
    public async Task AnIncompleteReleaseIsNotSent()
    {
        var (api, http, _) = Make();
        var draft = new ReleaseDraft(new ReleasePreflight(false, "isolated", "ready", "ready", false, [new ReleaseVariable("A")]));
        draft.Actions["A"] = ReleaseEnvAction.SetProd;
        await Deploy(api, () => { }).StartReleaseAsync(draft);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task ValuesStayMaskedUntilRevealed()
    {
        var (api, http, _) = Make();
        http.Answer("Get /api/projects/p1/env-vars", """[{"id":1,"key":"A","value":"***"}]""");
        var model = new EnvVarsModel(api);
        await model.List.LoadAsync();
        var variable = model.List.Value!.Dev[0];
        Assert.Equal(SecretText.Mask, model.Display(variable));
        http.Answer("Get /api/projects/p1/env-vars", """[{"id":1,"key":"A","value":"real"}]""");
        await model.ToggleRevealAsync(variable);
        Assert.Equal("real", model.Display(variable));
        model.Hide();
        Assert.Equal(SecretText.Mask, model.Display(variable));
    }

    [Fact]
    public async Task AProductionValueIsNeverReadInClear()
    {
        var (api, http, _) = Make();
        var model = new EnvVarsModel(api);
        var variable = new ProjectEnvVar(1, "A", "***", "ab…", Scope: EnvScope.Prod);
        await model.ToggleRevealAsync(variable);
        Assert.Equal("ab…", model.Display(variable));
        Assert.Null(await model.ValueAsync(variable));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("a@b.co", true)]
    [InlineData("a@b", false)]
    [InlineData("a @b.co", false)]
    [InlineData("a@@b.co", false)]
    public void TransferNeedsAnAddress(string email, bool valid) => Assert.Equal(valid, ProjectActions.IsValidEmail(email));

    [Fact]
    public async Task ADeletedProjectLeavesTheList()
    {
        var (_, http, client) = Make();
        http.Answer("Get /api/projects", """[{"id":"p1","project_name":"Shop"}]""");
        http.Answer("Delete /api/projects/p1", "null");
        var list = new ProjectsModel(new ProjectsApi(client), AccountStore.SignedIn(client, new AccountUser(1), "test-token", new ImmediateUi()));
        await list.LoadAsync();
        var result = await new ProjectActions(list).DeleteAsync(list.Projects[0]);
        Assert.True(result.Ok, result.Error);
        Assert.Empty(list.Projects);
    }

    [Fact]
    public void OnlyChangedCellsAreUpdated()
    {
        DatabaseColumn[] columns = [new("id", "serial", false, "nextval"), new("name"), new("n", "int")];
        var row = new DatabaseRow(new Dictionary<string, JsonElement> { ["id"] = JsonDocument.Parse("1").RootElement, ["name"] = JsonDocument.Parse("\"a\"").RootElement });
        var draft = new RowDraft(columns, row);
        draft.Fields["name"] = new("b", false);
        Assert.True(draft.TryUpdate(out var changed, out _));
        Assert.Equal(["name"], changed.Keys);

        var added = new RowDraft(columns, null);
        added.Fields["n"] = new("x", false);
        Assert.False(added.TryInsert(out _, out var invalid));
        Assert.Equal("n", invalid!.Name);
    }

    [Fact]
    public async Task ClosingAShellSelectsItsNeighbourAndASessionEndDropsAll()
    {
        var (_, http, client) = Make();
        var sessions = new ShellSessionsApi(client);
        var store = new TerminalStore((projectId, name) => new RemoteShell(sessions, () => throw new InvalidOperationException(), new ImmediateUi(), projectId, name));
        var removed = 0;
        store.Removed += _ => removed++;
        var first = store.Open(null, "");
        var second = store.Open("p1", "Shop");
        store.Prefer(null);
        Assert.Same(first, store.Selected);
        await store.CloseAsync(first);
        Assert.Same(second, store.Selected);
        store.Reset();
        Assert.Empty(store.Shells);
        Assert.Null(store.Selected);
        Assert.Equal(2, removed);
    }
}
