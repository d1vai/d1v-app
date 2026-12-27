using System.Text;
using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Core.Tests;

/// <summary>The community client over a fake HTTP handler.</summary>
public sealed class CloudCommunityApiTests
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

    private static (CommunityApi Api, FakeHttp Http) Make()
    {
        var http = new FakeHttp();
        return (new CommunityApi(new AccountApiClient(http, new Uri("http://127.0.0.1:9/")) { Token = "test-token" }), http);
    }

    [Fact]
    public async Task PostsAreReadLeniently()
    {
        var (api, http) = Make();
        http.Data["/api/community/posts"] = """
            [{"id":"7","title":"Shop","image_url":"https://img.example.com/a.png","embed_url":"javascript:alert(1)",
              "like_count":"3","is_liked":1,"status":"Published","user_id":5,"author":{"email":"mika@example.com"},"tags":["a",1]}]
            """;
        var post = Assert.Single(await api.PostsAsync(" shop "));
        Assert.Equal("Get /api/community/posts?limit=60&offset=0&q=shop", http.Requests[0].Line);
        Assert.Equal((7L, "7", 3, true, true, "mika"), (post.Id, post.Slug, post.LikeCount, post.IsLiked, post.IsPublished, post.AuthorName));
        Assert.Equal("https://img.example.com/a.png", post.Cover!.AbsoluteUri);
        Assert.Null(post.LiveUrl);
        Assert.Equal(["a"], post.Tags);
        Assert.Equal("https://www.d1v.ai/c/7", post.ShareUrl.AbsoluteUri);
    }

    [Fact]
    public async Task ComponentsTakeTheirLikes()
    {
        var (api, http) = Make();
        http.Data["/api/community-components"] = """{"items":[{"id":"a","slug":"s","title":"T","description":"D"}]}""";
        http.Data["/api/likes/stats"] = """[{"content_id":"a","like_count":4,"is_liked":true}]""";
        var item = Assert.Single(await api.ComponentsAsync(category: "all"));
        Assert.Equal((4, true, "D"), (item.LikeCount, item.IsLiked, item.Summary));
        Assert.Equal("Get /api/community-components?limit=48&offset=0", http.Requests[0].Line);
    }

    [Fact]
    public async Task SavingADraftTakesAPublicPostDown()
    {
        var (api, http) = Make();
        http.Data["/api/community/posts"] = """{"id":9,"status":"published"}""";
        await api.UpsertPostAsync("p1", "Title", "", publish: false);
        Assert.Equal(["Post /api/community/posts", "Post /api/community/posts/9/unpublish"], http.Requests.Select(r => r.Line));
        Assert.Contains("\"publish\":false", http.Requests[0].Body);
        Assert.Null(await api.PostForProjectAsync("p2"));
    }

    [Fact]
    public void SkillSourceLinksStayInTheRepository()
    {
        var skill = new CommunitySkill { RepoUrl = "https://github.com/o/r", SourcePath = "skills/../a b" };
        Assert.Equal("https://github.com/o/r/tree/HEAD/skills/a%20b", skill.SourceUrl!.AbsoluteUri);
        Assert.Null(new CommunitySkill { RepoUrl = "file:///etc/passwd" }.SourceUrl);
    }
}
