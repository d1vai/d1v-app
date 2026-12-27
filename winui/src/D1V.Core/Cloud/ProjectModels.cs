using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

// Project.swift and DeploymentModels.swift, read as leniently as the Mac reads them.

/// <summary>A user project, from <c>GET /api/projects</c> and <c>GET /api/projects/{id}</c>.</summary>
public sealed record CloudProject
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Summary { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public long UserId { get; init; }
    public long? OrganizationId { get; init; }
    public long Port { get; init; }
    public string? Emoji { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string Status { get; init; } = "active";
    public string? LatestDevDeploymentUrl { get; init; }
    public string? LatestPreviewUrl { get; init; }
    public string? LatestProdDeploymentUrl { get; init; }
    public string? VercelProdDomain { get; init; }
    public string? AnalyticsId { get; init; }
    public string? DatabaseId { get; init; }
    public string? PayId { get; init; }
    public string? WorkspaceCurrentBranch { get; init; }
    public string? RepositoryCurrentBranch { get; init; }
    public string? RepositoryFullName { get; init; }
    public string? RepositoryDefaultBranch { get; init; }
    public bool? RepositoryIsPrivate { get; init; }
    public string? LastAccessedAt { get; init; }
    public string? Kind { get; init; }
    public string? DeviceTag { get; init; }

    public string DisplayName => Name.Length > 0 ? Name : Id;
    public DateTimeOffset? UpdatedDate => CloudDates.Parse(UpdatedAt);
    public DateTimeOffset? CreatedDate => CloudDates.Parse(CreatedAt);
    /// <summary>Dev domain first, then the generic preview, then production.</summary>
    public Uri? PreviewUrl => First(LatestDevDeploymentUrl, LatestPreviewUrl, LatestProdDeploymentUrl);
    public Uri? ProductionUrl => First(VercelProdDomain, LatestProdDeploymentUrl);
    public bool IsDevEnvironment => Kind == AccountProject.DevEnvironmentKind;
    public bool IsDeviceDefault => !string.IsNullOrEmpty(DeviceTag);
    public bool IsLive => ProductionUrl is not null;
    public bool HasDatabase => !string.IsNullOrEmpty(DatabaseId) && DatabaseId != "0";
    public bool HasPayments => !string.IsNullOrWhiteSpace(PayId);
    public bool HasAnalytics => !string.IsNullOrEmpty(AnalyticsId);
    /// <summary>The branch the workspace is on, falling back to the repository default.</summary>
    public string? CurrentBranch => new[] { WorkspaceCurrentBranch, RepositoryCurrentBranch, RepositoryDefaultBranch }
        .Select(b => b?.Trim()).FirstOrDefault(b => !string.IsNullOrEmpty(b));

    private static Uri? First(params string?[] raw) =>
        raw.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)) is { } first ? CloudLinks.Web(first) : null;

    public static CloudProject Read(JsonElement e) => new()
    {
        Id = Lenient.Str(e, "id") ?? "",
        Name = Lenient.Str(e, "project_name") ?? "",
        Summary = Lenient.Str(e, "project_description") ?? "",
        CreatedAt = Lenient.Str(e, "created_at") ?? "",
        UpdatedAt = Lenient.Str(e, "updated_at") ?? "",
        UserId = Lenient.Long(e, "user_id") ?? 0,
        OrganizationId = Lenient.Long(e, "organization_id"),
        Port = Lenient.Long(e, "project_port") ?? 0,
        Emoji = Lenient.Str(e, "emoji"),
        Tags = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            ? tags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : [],
        Status = Lenient.Str(e, "status") ?? "active",
        LatestDevDeploymentUrl = Lenient.Str(e, "latest_dev_deployment_url"),
        LatestPreviewUrl = Lenient.Str(e, "latest_preview_url"),
        LatestProdDeploymentUrl = Lenient.Str(e, "latest_prod_deployment_url"),
        VercelProdDomain = Lenient.Str(e, "vercel_prod_domain"),
        AnalyticsId = Lenient.Str(e, "analytics_id"),
        DatabaseId = Lenient.Str(e, "project_database_id"),
        PayId = Lenient.Str(e, "project_pay_id"),
        WorkspaceCurrentBranch = Lenient.Str(e, "workspace_current_branch"),
        RepositoryCurrentBranch = Lenient.Str(e, "repository_current_branch"),
        RepositoryFullName = Lenient.Str(e, "repository_full_name"),
        RepositoryDefaultBranch = Lenient.Str(e, "repository_default_branch"),
        RepositoryIsPrivate = Lenient.Bool(e, "repository_is_private"),
        LastAccessedAt = Lenient.Str(e, "opcode_last_accessed_at"),
        Kind = Lenient.Str(e, "project_kind"),
        DeviceTag = Lenient.Str(e, "device_tag"),
    };
}

/// <summary>A starter template, from <c>GET /api/projects/templates</c>.</summary>
public sealed record ProjectTemplate(string TemplateRepo, string Name, string Summary = "", string Category = "foundation",
    string Kind = "foundation", bool Featured = false, long Rank = 9999)
{
    public static ProjectTemplate Read(JsonElement e) => new(
        Lenient.Str(e, "template_repo") ?? "",
        Lenient.Str(e, "name") ?? "",
        Lenient.Str(e, "description") ?? "",
        Lenient.Str(e, "category") ?? "foundation",
        Lenient.Str(e, "kind") ?? "foundation",
        Lenient.Bool(e, "featured") ?? false,
        Lenient.Long(e, "rank") ?? 9999);
}

/// <summary>Body of <c>POST /api/projects/create-with-integrations</c> from the New Project dialog (CreateProjectRequest).</summary>
public sealed record CreateProjectRequest(string Prompt, string? TemplateRepo = null)
{
    public byte[] ToJson() => ProjectsApi.Json(w =>
    {
        w.WriteString("prompt", Prompt);
        w.WriteNumber("max_desc_len", 120);
        if (TemplateRepo?.Trim() is { Length: > 0 } repo) w.WriteString("template_repo", repo);
        w.WriteBoolean("enable_pay", false);
        w.WriteBoolean("enable_database", true);
    });
}

/// <summary>Where a deployment is (ProjectDeployment.Status).</summary>
public enum DeploymentState { Pending, Building, Deploying, Success, Failed, Cancelled, Other }

/// <summary>One entry of <c>GET /api/deployment/{projectId}/deployments</c>.</summary>
public sealed record CloudDeployment(string Id, string RawStatus, string Environment = "", string? CreatedAt = null, string? StartedAt = null,
    string? CommitSha = null, string? CommitMessage = null, string? Branch = null, string? Url = null)
{
    public DeploymentState State => RawStatus.ToLowerInvariant() switch
    {
        "pending" or "queued" => DeploymentState.Pending,
        "building" or "initializing" => DeploymentState.Building,
        "deploying" => DeploymentState.Deploying,
        "success" or "ready" or "succeeded" => DeploymentState.Success,
        "failed" or "error" => DeploymentState.Failed,
        "cancelled" or "canceled" => DeploymentState.Cancelled,
        _ => DeploymentState.Other,
    };

    public bool IsProduction => Environment.ToLowerInvariant() is "prod" or "production";
    public DateTimeOffset? Date => CloudDates.Parse(CreatedAt ?? StartedAt);
    public string? ShortSha => CommitSha is { Length: > 7 } sha ? sha[..7] : CommitSha;
    /// <summary>First line of the commit message.</summary>
    public string? CommitTitle => CommitMessage?.Split('\n', '\r').FirstOrDefault()?.Trim() is { Length: > 0 } line ? line : null;

    public static CloudDeployment Read(JsonElement e)
    {
        static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        return new(
            Lenient.Str(e, "id") ?? "",
            Lenient.Str(e, "status") ?? "",
            Lenient.Str(e, "environment") ?? "",
            Lenient.Str(e, "created_at"),
            Lenient.Str(e, "started_at"),
            Trimmed(Lenient.Str(e, "git_commit_sha")) ?? Trimmed(Lenient.Str(e, "commit_hash")),
            Lenient.Str(e, "git_commit_message"),
            Lenient.Str(e, "git_branch"),
            Trimmed(Lenient.Str(e, "vercel_deployment_url")) ?? Trimmed(Lenient.Str(e, "url")) ?? Trimmed(Lenient.Str(e, "vercel_domain")));
    }

    /// <summary>A bare array, or <c>{"deployments": […]}</c> / <c>{"items": […]}</c> (ProjectDeploymentList).</summary>
    public static IReadOnlyList<CloudDeployment> ReadList(JsonElement e)
    {
        var list = e;
        if (e.ValueKind == JsonValueKind.Object && !(e.TryGetProperty("deployments", out list) && list.ValueKind == JsonValueKind.Array)
            && !(e.TryGetProperty("items", out list) && list.ValueKind == JsonValueKind.Array)) return [];
        return list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(Read).ToList() : [];
    }
}
