using System.Globalization;
using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

/// <summary>The calls of CommunityService.swift. Every failure is an <see cref="AccountApiException"/>.</summary>
public sealed class CommunityApi(AccountApiClient client)
{
    public async Task<IReadOnlyList<CommunityPost>> PostsAsync(string? query = null, int limit = 60, CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/community/posts", ct, ("limit", Int(limit)), ("offset", "0"), ("q", Clean(query))).ConfigureAwait(false),
            CommunityPost.Read, "items", "posts");

    public async Task<CommunityPost> PostAsync(string slug, CancellationToken ct = default) =>
        CommunityPost.Read(CloudJson.Require(await client.Get("/api/community/posts/" + Uri.EscapeDataString(slug), ct).ConfigureAwait(false)));

    /// <summary>The post of one of the user's projects, or null when it was never shared.</summary>
    public async Task<CommunityPost?> PostForProjectAsync(string projectId, CancellationToken ct = default)
    {
        var payload = await client.Get($"/api/community/projects/{Uri.EscapeDataString(projectId)}/post", ct).ConfigureAwait(false);
        return payload is { ValueKind: JsonValueKind.Object } e && CommunityPost.Read(e) is { Id: > 0 } post ? post : null;
    }

    /// <summary>
    /// Creates or updates a project's post. The server leaves a public post public when
    /// <paramref name="publish"/> is false, so its reply decides whether to take it down.
    /// </summary>
    public async Task UpsertPostAsync(string projectId, string title, string summary, bool publish, CancellationToken ct = default)
    {
        var body = CloudJson.Body(("project_id", projectId), ("title", title), ("summary", summary), ("publish", publish));
        var post = CommunityPost.Read(CloudJson.Require(await client.Post("/api/community/posts", body, ct).ConfigureAwait(false)));
        if (!publish && post.IsPublished) await SetPublishedAsync(post.Id, false, ct).ConfigureAwait(false);
    }

    public Task SetPublishedAsync(long postId, bool published, CancellationToken ct = default) =>
        client.Post($"/api/community/posts/{Int(postId)}/{(published ? "publish" : "unpublish")}", null, ct);

    /// <summary>Components with their like counts merged in (the list does not carry them).</summary>
    public async Task<IReadOnlyList<CommunityComponent>> ComponentsAsync(string? query = null, string? category = null, CancellationToken ct = default)
    {
        var items = CloudJson.List(await client.Get("/api/community-components", ct,
            ("limit", "48"), ("offset", "0"), ("q", Clean(query)), ("category", category == "all" ? null : Clean(category))).ConfigureAwait(false),
            CommunityComponent.Read, "items");
        var ids = string.Join(',', items.Select(i => i.Id).Where(i => i.Length > 0));
        if (ids.Length == 0) return items;
        try
        {
            var stats = CloudJson.List(await client.Get("/api/likes/stats", ct, ("content_type", "community_component"), ("content_ids", ids)).ConfigureAwait(false),
                e => (Id: Lenient.Str(e, "content_id") ?? "", Count: (int)(Lenient.Long(e, "like_count") ?? 0), Liked: Lenient.Bool(e, "is_liked") ?? false), "items");
            var byId = stats.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
            return items.Select(i => byId.TryGetValue(i.Id, out var s) ? i with { LikeCount = s.Count, IsLiked = s.Liked } : i).ToList();
        }
        catch (AccountApiException e) when (!e.IsCancelled)
        {
            return items; // the list is worth showing without its counts
        }
    }

    public async Task<IReadOnlyList<CommunitySkill>> SkillsAsync(string? query = null, CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/community-skills", ct, ("limit", "40"), ("offset", "0"), ("q", Clean(query))).ConfigureAwait(false),
            CommunitySkill.Read, "items");

    /// <param name="contentType"><c>community_post</c> or <c>community_component</c>.</param>
    public async Task<LikeState> ToggleLikeAsync(string contentType, string contentId, CancellationToken ct = default)
    {
        var e = CloudJson.Require(await client.Post("/api/likes/toggle", CloudJson.Body(("content_type", contentType), ("content_id", contentId)), ct).ConfigureAwait(false));
        return new LikeState(Lenient.Bool(e, "is_liked") ?? Lenient.Bool(e, "liked") ?? false, (int?)Lenient.Long(e, "like_count"));
    }

    public async Task<PublicUser> PublicUserAsync(string slug, CancellationToken ct = default) =>
        PublicUser.Read(CloudJson.Require(await client.Get("/api/user/public/slug/" + Uri.EscapeDataString(slug), ct).ConfigureAwait(false)));

    public async Task<IReadOnlyList<ActivityDay>> PromptActivityAsync(string slug, int days = 182, CancellationToken ct = default) =>
        CloudJson.List(await client.Get("/api/user/activity/prompt-daily/slug/" + Uri.EscapeDataString(slug), ct, ("days", Int(days))).ConfigureAwait(false),
            ActivityDay.Read, "counts");

    private static string Int(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? Clean(string? value) => value?.Trim() is { Length: > 0 } text ? text : null;
}
