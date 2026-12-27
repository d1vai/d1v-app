using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

// CommunityModels.swift, read as leniently as the Mac reads it.

/// <summary>A project shared in the community (<c>GET /api/community/posts</c>).</summary>
public sealed record CommunityPost
{
    public long Id { get; init; }
    public string Slug { get; init; } = "";
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Content { get; init; } = "";
    public string? CoverUrl { get; init; }
    public string? EmbedUrl { get; init; }
    public string? AuthorSlug { get; init; }
    public string? AuthorEmail { get; init; }
    public string? AuthorPicture { get; init; }
    public int LikeCount { get; init; }
    public bool IsLiked { get; init; }
    public string CreatedAt { get; init; } = "";
    public string? PublishedAt { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? ProjectId { get; init; }
    public string Status { get; init; } = "";
    public long? UserId { get; init; }

    public bool IsPublished => Status.Equals("published", StringComparison.OrdinalIgnoreCase);
    public DateTimeOffset? PublishedDate => CloudDates.Parse(PublishedAt) ?? CloudDates.Parse(CreatedAt);
    /// <summary>The public handle, else the part of the email before the @.</summary>
    public string AuthorName => !string.IsNullOrEmpty(AuthorSlug) ? AuthorSlug : AuthorEmail?.Split('@')[0] ?? "";
    public Uri? Cover => CommunityLinks.Web(CoverUrl);
    public Uri? LiveUrl => CommunityLinks.Web(EmbedUrl);
    public Uri ShareUrl => CommunityLinks.Post(Slug);

    public static CommunityPost Read(JsonElement e)
    {
        var author = Lenient.Obj(e, "author");
        var id = Lenient.Long(e, "id") ?? 0;
        return new CommunityPost
        {
            Id = id,
            Slug = Lenient.Str(e, "slug") ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Title = Lenient.Str(e, "title") ?? "",
            Summary = Lenient.Str(e, "summary") ?? "",
            Content = Lenient.Str(e, "content") ?? "",
            CoverUrl = Lenient.Str(e, "cover_url") ?? Lenient.Str(e, "image_url"),
            EmbedUrl = Lenient.Str(e, "embed_url"),
            AuthorSlug = author is { } a ? Lenient.Str(a, "slug") : null,
            AuthorEmail = author is { } b ? Lenient.Str(b, "email") : null,
            AuthorPicture = author is { } c ? Lenient.Str(c, "picture") : null,
            LikeCount = (int)(Lenient.Long(e, "like_count") ?? 0),
            IsLiked = Lenient.Bool(e, "is_liked") ?? false,
            CreatedAt = Lenient.Str(e, "created_at") ?? "",
            PublishedAt = Lenient.Str(e, "published_at"),
            Tags = CloudJson.Strings(e, "tags"),
            ProjectId = Lenient.Str(e, "project_id"),
            Status = Lenient.Str(e, "status") ?? "",
            UserId = Lenient.Long(e, "user_id"),
        };
    }
}

/// <summary>A reusable UI component (<c>GET /api/community-components</c>).</summary>
public sealed record CommunityComponent
{
    public string Id { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Category { get; init; } = "";
    public string? PreviewImageUrl { get; init; }
    public IReadOnlyList<string> Dependencies { get; init; } = [];
    public int LikeCount { get; init; }
    public bool IsLiked { get; init; }

    public Uri? PreviewImage => CommunityLinks.Web(PreviewImageUrl);
    public Uri PreviewUrl => CommunityLinks.ComponentPreview(Slug);

    public static CommunityComponent Read(JsonElement e) => new()
    {
        Id = Lenient.Str(e, "id") ?? "",
        Slug = Lenient.Str(e, "slug") ?? "",
        Title = Lenient.Str(e, "title") ?? "",
        Summary = Lenient.Str(e, "description") ?? "",
        Category = Lenient.Str(e, "category") ?? "",
        PreviewImageUrl = Lenient.Str(e, "preview_image_url") ?? Lenient.Str(e, "previewImageUrl"),
        Dependencies = CloudJson.Strings(e, "dependencies"),
        LikeCount = (int)(Lenient.Long(e, "like_count") ?? 0),
        IsLiked = Lenient.Bool(e, "is_liked") ?? false,
    };
}

/// <summary>An agent skill published to the community (<c>GET /api/community-skills</c>).</summary>
public sealed record CommunitySkill
{
    public long Id { get; init; }
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Category { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string RepoUrl { get; init; } = "";
    public string? SourcePath { get; init; }
    public string? Version { get; init; }
    public string? RiskLevel { get; init; }
    public string PublisherName { get; init; } = "";

    /// <summary>The skill's folder on GitHub when the path is known, else the repository.</summary>
    public Uri? SourceUrl
    {
        get
        {
            if (CommunityLinks.Web(RepoUrl) is not { } repo) return null;
            if (string.IsNullOrEmpty(SourcePath) || !repo.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase)) return repo;
            var path = string.Join('/', SourcePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s is not ("." or ".."))
                .Select(Uri.EscapeDataString));
            return new Uri(repo.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/tree/HEAD/" + path);
        }
    }

    public static CommunitySkill Read(JsonElement e)
    {
        var publisher = Lenient.Obj(e, "publisher");
        var name = publisher is { } p ? Lenient.Str(p, "name") : null;
        if (string.IsNullOrEmpty(name)) name = publisher is { } q ? Lenient.Str(q, "login") : null;
        return new CommunitySkill
        {
            Id = Lenient.Long(e, "id") ?? 0,
            Slug = Lenient.Str(e, "slug") ?? "",
            Name = Lenient.Str(e, "name") ?? "",
            Summary = Lenient.Str(e, "description") ?? "",
            Category = Lenient.Str(e, "category") ?? "",
            Tags = CloudJson.Strings(e, "source_tags"),
            RepoUrl = Lenient.Str(e, "repo_url") ?? "",
            SourcePath = Lenient.Str(e, "source_path"),
            Version = Lenient.Str(e, "version"),
            RiskLevel = Lenient.Str(e, "risk_level"),
            PublisherName = name ?? "",
        };
    }
}

/// <summary>A public profile (<c>GET /api/user/public/slug/{slug}</c>).</summary>
public sealed record PublicUser(string Slug, string Picture, bool IsCompany, string CompanyName, string CompanyWebsite)
{
    public static PublicUser Read(JsonElement e) => new(
        Lenient.Str(e, "slug") ?? "",
        Lenient.Str(e, "picture") ?? "",
        Lenient.Bool(e, "is_company") ?? false,
        Lenient.Str(e, "company_name") ?? "",
        Lenient.Str(e, "company_website") ?? "");
}

/// <summary>Prompts sent per day (<c>YYYY-MM-DD</c>, UTC).</summary>
public sealed record ActivityDay(string Date, int Count)
{
    public static ActivityDay Read(JsonElement e) => new(Lenient.Str(e, "date") ?? "", (int)(Lenient.Long(e, "count") ?? 0));
}

public sealed record LikeState(bool IsLiked, int? LikeCount);

/// <summary>Web pages of community content (CommunityLinks).</summary>
public static class CommunityLinks
{
    private const string Site = "https://www.d1v.ai/";

    public static Uri Post(string slug) => new(Site + "c/" + Uri.EscapeDataString(slug));
    public static Uri ComponentPreview(string slug) => new(Site + "compreview/" + Uri.EscapeDataString(slug));
    public static Uri User(string slug) => new(Site + "u/" + Uri.EscapeDataString(slug));

    /// <summary>An http(s) address that names its scheme, else null.</summary>
    public static Uri? Web(string? raw) =>
        raw?.Contains("://", StringComparison.Ordinal) == true ? CloudLinks.Web(raw) : null;
}
