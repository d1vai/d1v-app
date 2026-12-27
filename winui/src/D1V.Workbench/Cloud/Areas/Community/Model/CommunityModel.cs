using System.Globalization;
using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud;

public enum CommunitySection { Posts, Components, Skills, Mine }

public enum CommunitySort { Latest, MostLiked }

/// <summary>
/// The community lists, one for the app (CommunityStore.swift) so a like shows everywhere. Nothing
/// is kept on disk, and everything is dropped when the session ends. UI thread only.
/// </summary>
public sealed class CommunityModel
{
    private readonly AccountStore _account;
    private readonly Dictionary<CommunitySection, string> _loaded = [];
    private readonly HashSet<string> _liking = [];
    private int _session;

    public CommunityModel(CommunityApi api, AccountStore account)
    {
        Api = api;
        _account = account;
        Posts.Changed += Raise;
        Components.Changed += Raise;
        Skills.Changed += Raise;
        account.SessionEnded += _ => Reset();
    }

    public CommunityApi Api { get; }
    public CloudRemote<IReadOnlyList<CommunityPost>> Posts { get; } = new();
    public CloudRemote<IReadOnlyList<CommunityComponent>> Components { get; } = new();
    public CloudRemote<IReadOnlyList<CommunitySkill>> Skills { get; } = new();
    public CommunitySort Sort { get; set; }
    /// <summary>Component category filter; empty means all.</summary>
    public string Category { get; set; } = "";
    public long? UserId => _account.User?.Id;
    public event Action? Changed;

    /// <summary>Loads a section unless it already holds the answer to this search.</summary>
    public Task LoadAsync(CommunitySection section, string? query, bool force = false)
    {
        if (!_account.IsSignedIn) return Task.CompletedTask;
        var key = section == CommunitySection.Mine ? CommunitySection.Posts : section;
        var needle = section == CommunitySection.Mine ? "" : (query ?? "").Trim();
        var signature = key == CommunitySection.Components ? needle + "\n" + Category : needle;
        var state = key switch { CommunitySection.Posts => Posts.State, CommunitySection.Components => Components.State, _ => Skills.State };
        if (!force && _loaded.GetValueOrDefault(key) == signature && state is CloudLoad.Loading or CloudLoad.Loaded) return Task.CompletedTask;
        _loaded[key] = signature;
        var category = Category;
        return key switch
        {
            CommunitySection.Posts => Posts.LoadAsync(() => Api.PostsAsync(needle)),
            CommunitySection.Components => Components.LoadAsync(() => Api.ComponentsAsync(needle, category)),
            _ => Skills.LoadAsync(() => Api.SkillsAsync(needle)),
        };
    }

    /// <summary>The published posts, or all of the user's own, in the chosen order.</summary>
    public IReadOnlyList<CommunityPost> VisiblePosts(bool mine)
    {
        var all = Posts.Value ?? [];
        var visible = mine ? all.Where(p => UserId is { } me && p.UserId == me) : all.Where(p => p.IsPublished);
        return Sort == CommunitySort.MostLiked
            ? visible.OrderByDescending(p => p.LikeCount).ThenByDescending(p => p.Id).ToList()
            : visible.OrderByDescending(p => p.PublishedDate ?? DateTimeOffset.MinValue).ToList();
    }

    public IReadOnlyList<string> Categories => (Components.Value ?? []).Select(c => c.Category).Where(c => c.Length > 0)
        .Append(Category).Where(c => c.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();

    public CommunityPost Current(CommunityPost post) => Posts.Value?.FirstOrDefault(p => p.Id == post.Id) ?? post;
    public CommunityComponent Current(CommunityComponent c) => Components.Value?.FirstOrDefault(p => p.Id == c.Id) ?? c;

    /// <summary>
    /// Shows the like at once and takes it back if the server refuses. Returns the post as it now
    /// is (it may not be in the list), and the error to show.
    /// </summary>
    public async Task<(CommunityPost Post, string? Error)> ToggleLikeAsync(CommunityPost post)
    {
        var before = Current(post);
        var key = "p" + before.Id.ToString(CultureInfo.InvariantCulture);
        if (!_liking.Add(key)) return (before, null);
        var session = _session;
        var after = before with { IsLiked = !before.IsLiked, LikeCount = Math.Max(0, before.LikeCount + (before.IsLiked ? -1 : 1)) };
        Replace(after);
        var error = await CloudAction.RunAsync(async () =>
        {
            var state = await Api.ToggleLikeAsync("community_post", before.Id.ToString(CultureInfo.InvariantCulture));
            after = after with { IsLiked = state.IsLiked, LikeCount = state.LikeCount ?? after.LikeCount };
        });
        _liking.Remove(key);
        var result = error is null ? after : before;
        if (session == _session) Replace(result);
        return (result, error);
    }

    public async Task<(CommunityComponent Component, string? Error)> ToggleLikeAsync(CommunityComponent component)
    {
        var before = Current(component);
        var key = "c" + before.Id;
        if (!_liking.Add(key)) return (before, null);
        var session = _session;
        var after = before with { IsLiked = !before.IsLiked, LikeCount = Math.Max(0, before.LikeCount + (before.IsLiked ? -1 : 1)) };
        Replace(after);
        var error = await CloudAction.RunAsync(async () =>
        {
            var state = await Api.ToggleLikeAsync("community_component", before.Id);
            after = after with { IsLiked = state.IsLiked, LikeCount = state.LikeCount ?? after.LikeCount };
        });
        _liking.Remove(key);
        var result = error is null ? after : before;
        if (session == _session) Replace(result);
        return (result, error);
    }

    public async Task<string?> SetPublishedAsync(CommunityPost post, bool published)
    {
        var session = _session;
        var error = await CloudAction.RunAsync(() => Api.SetPublishedAsync(post.Id, published));
        if (error is null && session == _session) Replace(Current(post) with { Status = published ? "published" : "draft" });
        return error;
    }

    public void Reset()
    {
        _session++;
        _loaded.Clear();
        _liking.Clear();
        Category = "";
        Posts.Reset();
        Components.Reset();
        Skills.Reset();
    }

    private void Replace(CommunityPost post)
    {
        if (Posts.Value is { } list && list.Any(p => p.Id == post.Id)) Posts.Set(list.Select(p => p.Id == post.Id ? post : p).ToList());
    }

    private void Replace(CommunityComponent component)
    {
        if (Components.Value is { } list && list.Any(p => p.Id == component.Id))
            Components.Set(list.Select(p => p.Id == component.Id ? component : p).ToList());
    }

    private void Raise() => Changed?.Invoke();
}
