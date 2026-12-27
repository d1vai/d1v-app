using System.Text;
using System.Text.RegularExpressions;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Core.Localization;
using D1V.Core.Store;
using D1V.Tests.Shared;
using D1V.Workbench.Cloud;

namespace D1V.Workbench.Tests;

/// <summary>The cloud pages' navigation, gating, models and strings, over a fake HTTP handler.</summary>
public sealed class CloudPagesTests
{
    private sealed class FakeHttp : IAccountHttp
    {
        public List<string> Requests { get; } = [];
        /// <summary>Path to envelope data.</summary>
        public Dictionary<string, string> Data { get; } = new()
        {
            ["/api/projects"] = """
                [{"id":"old","project_name":"Old","updated_at":"2026-01-01T00:00:00","tags":["florist"]},
                 {"id":"new","project_name":"New shop","updated_at":"2026-02-01T00:00:00"}]
                """,
            ["/api/user/membership"] = """{"plan":"free","can_create_project":true}""",
        };
        public Exception? Failure { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        public async Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add($"{request.Method} {request.Url.AbsolutePath}");
            if (Hold is { } hold) await hold.Task;
            if (Failure is not null) throw Failure;
            var found = Data.TryGetValue(request.Url.AbsolutePath, out var data);
            var body = data?.StartsWith('!') == true ? data[1..] : $$"""{"code":0,"msg":"ok","data":{{data ?? "null"}}}""";
            return new AccountHttpResponse(found ? 200 : 404, Encoding.UTF8.GetBytes(body));
        }
    }

    private static (ProjectsModel Model, AccountStore Account, FakeHttp Http) Make()
    {
        var http = new FakeHttp();
        var api = new AccountApiClient(http, new Uri("http://127.0.0.1:9/"));
        var account = AccountStore.SignedIn(api, new AccountUser(1), "test-token", ImmediateUi.Instance);
        return (new ProjectsModel(new ProjectsApi(api), account), account, http);
    }

    private sealed class ImmediateUi : IUiDispatcher
    {
        public static readonly ImmediateUi Instance = new();
        public bool HasThreadAccess => true;
        public void Post(Action action) => action();
    }

    [Fact]
    public async Task ListLoadsNewestFirstAndSearches()
    {
        var (model, _, http) = Make();
        await model.LoadAsync();
        await model.LoadAsync();
        Assert.Equal(["Get /api/projects"], http.Requests);
        Assert.Equal(["new", "old"], model.Projects.Select(p => p.Id));
        Assert.Equal(["old"], model.Filtered(" FLORIST ").Select(p => p.Id));
        Assert.Equal(["new"], model.Filtered("shop").Select(p => p.Id));
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheList()
    {
        var (model, _, http) = Make();
        http.Failure = new AccountTransportException("down");
        await model.LoadAsync();
        Assert.Equal(CloudLoad.Failed, model.State);
        Assert.NotNull(model.Error);
        http.Failure = null;
        await model.LoadAsync(force: true);
        http.Failure = new AccountTransportException("down");
        await model.LoadAsync(force: true);
        Assert.Equal(CloudLoad.Loaded, model.State);
        Assert.Equal(2, model.Projects.Count);
        Assert.NotNull(model.Error);
    }

    [Fact]
    public async Task SignOutDropsTheListAndAnyAnswerOnItsWay()
    {
        var (model, account, http) = Make();
        await model.LoadAsync();
        http.Hold = new TaskCompletionSource();
        var load = model.LoadAsync(force: true);
        account.SignOut();
        http.Hold.SetResult();
        await load;
        Assert.Empty(model.Projects);
        Assert.Equal(CloudLoad.Idle, model.State);
        await model.LoadAsync();
        Assert.Empty(model.Projects);
    }

    [Fact]
    public async Task CreatingAddsTheProjectOrSaysWhy()
    {
        var (model, _, http) = Make();
        await model.LoadAsync();
        Assert.IsType<CreateOutcome.Cancelled>(await model.CreateAsync(" a ", null));

        const string path = "/api/projects/create-with-integrations";
        http.Data[path] = """{"project":{"id":"p3","project_name":"Bakery","updated_at":"2026-03-01T00:00:00"}}""";
        var created = Assert.IsType<CreateOutcome.Created>(await model.CreateAsync("A bakery", null));
        Assert.Equal("p3", created.Project.Id);
        Assert.Equal("p3", model.Projects[0].Id);

        http.Data[path] = """!{"code":40301,"msg":"limit"}""";
        Assert.IsType<CreateOutcome.PlanLimit>(await model.CreateAsync("A bakery", null));
        http.Data[path] = """!{"code":500,"msg":"No capacity"}""";
        Assert.Equal("No capacity", Assert.IsType<CreateOutcome.Failed>(await model.CreateAsync("A bakery", null)).Message);
    }

    [Fact]
    public async Task DetailShowsTheListsCopyThenTheServers()
    {
        var (list, _, http) = Make();
        await list.LoadAsync();
        http.Data["/api/projects/old"] = """{"id":"old","project_name":"Renamed","updated_at":"2026-04-01T00:00:00"}""";
        http.Data["/api/deployment/old/deployments"] = """{"deployments":[{"id":"d1","status":"building"}]}""";
        var detail = new ProjectDetailModel(list, "old");
        Assert.Equal("Old", detail.Project!.Name);
        await detail.LoadAsync();
        Assert.Equal("Renamed", detail.Project.Name);
        Assert.Equal("Renamed", list.Projects[0].Name);
        Assert.Equal(CloudLoad.Loaded, detail.DeploymentsState);
        Assert.Single(detail.Deployments);

        var unknown = new ProjectDetailModel(list, "gone");
        await unknown.LoadAsync();
        Assert.False(unknown.HasData);
        Assert.NotNull(unknown.Error);
        Assert.Equal(CloudLoad.Failed, unknown.DeploymentsState);
    }

    [Fact]
    public void BackStackKeepsEntriesAndReplacesTabsInPlace()
    {
        var nav = new CloudNavigator(new ProjectsRoute());
        var changes = 0;
        nav.Changed += () => changes++;
        Assert.False(nav.Back());
        nav.Push(new ProjectRoute("p"));
        nav.Push(new ProjectRoute("p"));
        var entry = nav.Current;
        nav.Replace(new ProjectRoute("p", ProjectTab.Chat));
        Assert.Same(entry, nav.Current);
        Assert.Equal(2, nav.Stack.Count);
        Assert.True(nav.Back());
        Assert.IsType<ProjectsRoute>(nav.Current.Route);
        Assert.Equal(3, changes);
        nav.Push(new CommunityRoute());
        nav.PopToRoot();
        Assert.False(nav.CanGoBack);
    }

    [Theory]
    [InlineData(AccountPhase.Restoring, true, false, CloudScreen.Restoring)]
    [InlineData(AccountPhase.SignedOut, true, false, CloudScreen.SignedOut)]
    [InlineData(AccountPhase.SignedOut, false, true, CloudScreen.SignedOut)]
    [InlineData(AccountPhase.SignedIn, false, false, CloudScreen.Offline)]
    [InlineData(AccountPhase.SignedIn, false, true, CloudScreen.Content)]
    [InlineData(AccountPhase.SignedIn, true, false, CloudScreen.Content)]
    public void Gating(AccountPhase phase, bool online, bool hasData, CloudScreen screen) =>
        Assert.Equal(screen, CloudGate.Evaluate(phase, online, hasData));

    [Fact]
    public void StatusAndWebPagesFollowTheMac()
    {
        using var _ = L.Use("en");
        Assert.Equal("Draft", ProjectText.Status(new CloudProject { Id = "p" }).Text);
        Assert.Equal("Live", ProjectText.Status(new CloudProject { Id = "p", VercelProdDomain = "a.example.com" }).Text);
        Assert.Equal("Setting Up", ProjectText.Status(new CloudProject { Id = "p", Status = "Provisioning" }).Text);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal("1 hour ago", ProjectText.Relative(now.AddMinutes(-61), now));
        Assert.Equal("https://www.d1v.ai/project/p1/payment", new ProjectRoute("p1", ProjectTab.Payments).WebUrl.AbsoluteUri);
    }

    [Fact]
    public void StringsAreInBothLanguages()
    {
        var english = CloudStrings.Table("en-US");
        var chinese = CloudStrings.Table("zh-Hans");
        Assert.NotEmpty(english);
        Assert.Equal(english.Keys.Order(), chinese.Keys.Order());
        foreach (var (key, value) in english)
        {
            Assert.NotEmpty(chinese[key]);
            Assert.Equal(Regex.Matches(value, @"\{\d\}").Count, Regex.Matches(chinese[key], @"\{\d\}").Count);
        }
    }

    [SourceFact]
    public void EveryCloudKeyUsedExists()
    {
        var keys = CloudStrings.Table("en-US").Keys.ToHashSet();
        var used = SourceTree.CSharpFiles("src/D1V.Workbench/Cloud")
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"""((?:Cloud|Projects|New|Limit|Status|Deploy|Time|Tabs|Tab|Overview)_\w*)""").Select(m => m.Groups[1].Value))
            .Where(k => !k.EndsWith('_')).Distinct();
        // Plural stems are completed at run time.
        var missing = used.Where(k => !keys.Contains(k) && !keys.Contains(k + "_Many")).ToList();
        Assert.True(missing.Count == 0, string.Join(", ", missing));
        Assert.All(Enum.GetNames<ProjectTab>(), tab => Assert.Contains("Tab_" + tab, keys));
    }
}
