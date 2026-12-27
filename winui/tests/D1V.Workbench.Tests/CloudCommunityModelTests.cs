using System.Text;
using System.Text.RegularExpressions;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Core.Store;
using D1V.Tests.Shared;
using D1V.Workbench.Cloud;

namespace D1V.Workbench.Tests;

/// <summary>A fake backend and a signed-in account for the community and account models.</summary>
internal sealed class CloudFake : IAccountHttp, IUiDispatcher
{
    public List<string> Requests { get; } = [];
    /// <summary>"METHOD path" or path to envelope data; "!" starts a whole body.</summary>
    public Dictionary<string, string> Data { get; } = [];
    public TaskCompletionSource? Hold { get; set; }
    public AccountApiClient Api { get; }
    public AccountStore Account { get; }

    public CloudFake(string? email = "me@example.com")
    {
        Api = new AccountApiClient(this, new Uri("http://127.0.0.1:9/"));
        Account = AccountStore.SignedIn(Api, new AccountUser(5, Email: email), "test-token", this);
    }

    public bool HasThreadAccess => true;
    public void Post(Action action) => action();

    public async Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
    {
        var line = $"{request.Method} {request.Url.AbsolutePath}";
        Requests.Add(line);
        if (Hold is { } hold) await hold.Task;
        var data = Data.GetValueOrDefault(line) ?? Data.GetValueOrDefault(request.Url.AbsolutePath) ?? "null";
        var body = data.StartsWith('!') ? data[1..] : $$"""{"code":0,"msg":"ok","data":{{data}}}""";
        return new AccountHttpResponse(200, Encoding.UTF8.GetBytes(body));
    }
}

public sealed class CloudCommunityModelTests
{
    private const string Posts = """
        [{"id":1,"slug":"a","title":"A","status":"published","like_count":1,"user_id":9,"published_at":"2026-02-01T00:00:00"},
         {"id":2,"slug":"b","title":"B","status":"published","like_count":5,"user_id":5,"published_at":"2026-01-01T00:00:00"},
         {"id":3,"slug":"c","title":"C","status":"draft","user_id":5}]
        """;

    private static (CloudFake Fake, CommunityModel Model) Make()
    {
        var fake = new CloudFake();
        fake.Data["/api/community/posts"] = Posts;
        return (fake, new CommunityModel(new CommunityApi(fake.Api), fake.Account));
    }

    [Fact]
    public async Task PostsSortFilterAndLoadOnce()
    {
        var (fake, model) = Make();
        await model.LoadAsync(CommunitySection.Posts, "");
        await model.LoadAsync(CommunitySection.Mine, "ignored");
        Assert.Single(fake.Requests);
        Assert.Equal([1L, 2L], model.VisiblePosts(mine: false).Select(p => p.Id));
        model.Sort = CommunitySort.MostLiked;
        Assert.Equal([2L, 1L], model.VisiblePosts(mine: false).Select(p => p.Id));
        Assert.Equal([2L, 3L], model.VisiblePosts(mine: true).Select(p => p.Id));
    }

    [Fact]
    public async Task ARefusedLikeIsTakenBack()
    {
        var (fake, model) = Make();
        await model.LoadAsync(CommunitySection.Posts, "");
        fake.Data["/api/likes/toggle"] = """!{"code":500,"msg":"Not now"}""";
        fake.Hold = new TaskCompletionSource();
        var post = model.Posts.Value![0];
        var like = model.ToggleLikeAsync(post);
        Assert.Equal(2, model.Current(post).LikeCount);
        // A second press while the first is out sends nothing.
        Assert.Null((await model.ToggleLikeAsync(post)).Error);
        fake.Hold.SetResult();
        Assert.Equal("Not now", (await like).Error);
        Assert.Equal((1, false), (model.Current(post).LikeCount, model.Current(post).IsLiked));
        Assert.Single(fake.Requests, r => r.EndsWith("/toggle"));
    }

    [Fact]
    public async Task NothingIsPublishedByLoadingOrChoosing()
    {
        var (fake, model) = Make();
        fake.Data["/api/community/projects/p1/post"] = """{"id":2,"title":"Posted","status":"draft"}""";
        var share = new ShareProjectModel(model.Api, [new CloudProject { Id = "p1", Name = "Shop" }, new CloudProject { Id = "p2", Status = "archived" }]);
        Assert.Single(share.Projects);
        Assert.Equal("", await share.SaveAsync());
        await share.SelectAsync("p1");
        Assert.Equal(("Posted", false, true), (share.Title, share.Publish, share.CanSave));
        await model.LoadAsync(CommunitySection.Posts, "");
        Assert.All(fake.Requests, r => Assert.StartsWith("Get ", r));
    }

    [Fact]
    public async Task SignOutDropsTheListsAndLateAnswers()
    {
        var (fake, model) = Make();
        fake.Hold = new TaskCompletionSource();
        var load = model.LoadAsync(CommunitySection.Posts, "");
        fake.Account.SignOut();
        fake.Hold.SetResult();
        await load;
        Assert.Null(model.Posts.Value);
        Assert.Equal(CloudLoad.Idle, model.Posts.State);
    }

    [Fact]
    public void WeeksStartOnSunday()
    {
        var weeks = PublicUserModel.Weeks([new("2026-01-03", 1), new("2026-01-04", 2), new("bad", 9)]);
        Assert.Equal(2, weeks.Count);
        Assert.Equal(1, weeks[0][6]);
        Assert.Equal(2, weeks[1][0]);
    }

    [SourceFact]
    public void EveryCommunityAndAccountKeyUsedExists()
    {
        var keys = CloudStrings.Table("en-US").Keys.ToHashSet();
        var sources = SourceTree.CSharpFiles("src/D1V.Workbench/Cloud").Concat(SourceTree.CSharpFiles("src/D1V.App/Shell")).Select(File.ReadAllText).ToList();
        var used = sources.SelectMany(s => Regex.Matches(s, @"""((?:Community|Account)_\w*)""").Select(m => m.Groups[1].Value)).Distinct();
        // Stems ending in "_" and the empty states' "…Detail" are completed at run time.
        var missing = used.Where(k => !k.EndsWith('_') && !keys.Contains(k)).ToList();
        Assert.True(missing.Count == 0, string.Join(", ", missing));
        foreach (var name in Enum.GetNames<CommunitySection>()) Assert.Contains("Community_Section_" + name, keys);
        foreach (var name in Enum.GetNames<CommunitySort>()) Assert.Contains("Community_Sort_" + name, keys);
        foreach (var name in Enum.GetNames<CreditKind>()) Assert.Contains("Account_Credit_" + name, keys);
        foreach (var name in new[] { "Profile", "ApiKeys", "Connections", "Invites" }) Assert.Contains("Account_Tab_" + name, keys);
        foreach (var name in new[] { "NoPosts", "NothingShared", "NoComponents", "NoSkills" }) Assert.Contains($"Community_{name}Detail", keys);
    }
}
