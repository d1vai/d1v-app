using System.Globalization;
using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

/// <summary>
/// The project page's calls of ProjectDetailService.swift for one project, over the account's
/// client. Every failure is an <see cref="AccountApiException"/>; request bodies and answers
/// (which carry secrets) are never logged.
/// </summary>
public sealed class ProjectDetailApi(AccountApiClient client, string projectId)
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Slowest = TimeSpan.FromSeconds(120);
    private static readonly byte[] EmptyBody = "{}"u8.ToArray();

    public string ProjectId { get; } = projectId;

    private string Project => "/api/projects/" + Uri.EscapeDataString(ProjectId);
    private string Deployment => "/api/deployment/" + Uri.EscapeDataString(ProjectId);

    // MARK: Deployments

    public async Task<string> BuildLogAsync(string deploymentId, CancellationToken ct = default) =>
        Read.Str(await Get("/api/deployment/logs/" + Segment(deploymentId), ct: ct).ConfigureAwait(false), "build_log");

    public async Task<DeployResponse> DeployPreviewAsync(CancellationToken ct = default) =>
        DeployResponse.From(await Post(Deployment + "/preview", EmptyBody, Slowest, ct: ct).ConfigureAwait(false));

    public async Task<DeployResponse> PreviewStatusAsync(CancellationToken ct = default) =>
        DeployResponse.From(await Get(Deployment + "/preview/status", ct: ct).ConfigureAwait(false));

    public async Task<ReleasePreflight> PreflightAsync(CancellationToken ct = default) =>
        ReleasePreflight.From(await Get(Deployment + "/release-preflight", timeout: Slow, ct: ct).ConfigureAwait(false));

    public async Task<ProductionRelease> CreateReleaseAsync(byte[] request, CancellationToken ct = default) =>
        ProductionRelease.From(await Post(Deployment + "/releases", request, Slow, ct: ct).ConfigureAwait(false));

    public async Task<ProductionRelease> ReleaseAsync(string releaseId, CancellationToken ct = default) =>
        ProductionRelease.From(await Get($"{Deployment}/releases/{Segment(releaseId)}", ct: ct).ConfigureAwait(false));

    public async Task<ProductionRelease> RetryReleaseAsync(string releaseId, CancellationToken ct = default) =>
        ProductionRelease.From(await Post($"{Deployment}/releases/{Segment(releaseId)}/retry", EmptyBody, ct: ct).ConfigureAwait(false));

    // MARK: Environment variables

    public async Task<IReadOnlyList<ProjectEnvVar>> EnvVarsAsync(EnvScope scope, bool showValues = false, CancellationToken ct = default) =>
        Read.List(await Get(Project + "/env-vars", [("environment", scope.Wire()), ("show_values", showValues ? "true" : null)], ct: ct)
            .ConfigureAwait(false), ProjectEnvVar.From);

    public async Task<ProjectEnvVar> CreateEnvVarAsync(EnvScope scope, string key, string value, string? description, bool sensitive,
        CancellationToken ct = default) =>
        ProjectEnvVar.From(await Post(Project + "/env-vars", ProjectsApi.Json(w =>
        {
            w.WriteString("key", key);
            w.WriteString("value", value);
            if (!string.IsNullOrEmpty(description)) w.WriteString("description", description);
            w.WriteBoolean("is_sensitive", sensitive);
        }), query: Scope(scope), ct: ct).ConfigureAwait(false));

    /// <summary>A null <paramref name="value"/> keeps the current one.</summary>
    public async Task<ProjectEnvVar> UpdateEnvVarAsync(EnvScope scope, long id, string? value, string description, bool sensitive,
        CancellationToken ct = default) =>
        ProjectEnvVar.From(await Send(AccountHttpMethod.Patch, EnvVar(id), ProjectsApi.Json(w =>
        {
            if (value is not null) w.WriteString("value", value);
            w.WriteString("description", description);
            w.WriteBoolean("is_sensitive", sensitive);
        }), Scope(scope), ct: ct).ConfigureAwait(false));

    public Task DeleteEnvVarAsync(EnvScope scope, long id, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Delete, EnvVar(id), Scope(scope), null, null, ct);

    /// <summary>Development variables as <c>.env</c> text; the server does not export production values.</summary>
    public async Task<EnvExport> ExportEnvAsync(CancellationToken ct = default)
    {
        var e = await Get(Project + "/env-vars/export", Scope(EnvScope.Dev), ct: ct).ConfigureAwait(false);
        return new(Read.Str(e, "content"), Lenient.Str(e, "filename") ?? ".env");
    }

    public async Task<EnvImportResult> ImportEnvAsync(EnvScope scope, string content, bool overwrite, CancellationToken ct = default)
    {
        var e = await Post(Project + "/env-vars/batch-import", ProjectsApi.Json(w =>
        {
            w.WriteString("env_content", content);
            w.WriteBoolean("overwrite", overwrite);
        }), query: Scope(scope), ct: ct).ConfigureAwait(false);
        return new(Lenient.Long(e, "created") ?? 0, Lenient.Long(e, "updated") ?? 0, Lenient.Long(e, "skipped") ?? 0);
    }

    /// <summary>True when hosting already had every value.</summary>
    public async Task<bool> SyncEnvToHostingAsync(CancellationToken ct = default)
    {
        var e = await Post(Project + "/env-vars/sync-vercel", EmptyBody, Slow, ct: ct).ConfigureAwait(false);
        return (Lenient.Bool(e, "dev_up_to_date") ?? false) && (Lenient.Bool(e, "prod_up_to_date") ?? false);
    }

    // MARK: Domains

    public async Task<DomainList> DomainsAsync(CancellationToken ct = default)
    {
        var e = await Get(Deployment + "/domains", ct: ct).ConfigureAwait(false);
        return new(Lenient.Str(e, "platform_domain"), Read.List(e, "domains", ProjectDomain.From));
    }

    public Task AddDomainAsync(string domain, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, Deployment + "/domains", null, ProjectsApi.Json(w => w.WriteString("domain", domain)), null, ct);

    public async Task<ProjectDomain> VerifyDomainAsync(long id, CancellationToken ct = default) =>
        ProjectDomain.From(await Post($"{Deployment}/domains/{id}/verify", EmptyBody, ct: ct).ConfigureAwait(false));

    public Task DeleteDomainAsync(long id, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Delete, $"{Deployment}/domains/{id}", null, null, null, ct);

    // MARK: Database

    public Task ActivateDatabaseAsync(CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, Project + "/integrations/activate-database", null, EmptyBody, Slowest, ct);

    public async Task<IReadOnlyList<DatabaseTable>> TablesAsync(EnvScope scope, CancellationToken ct = default) =>
        Read.List(await Get(Project + "/db/schema", [("environment", scope.Wire()), ("with_row_counts", "true"), ("include_views", "true")], Slow, ct)
            .ConfigureAwait(false), "tables", DatabaseTable.From).Where(t => t.Name.Length > 0).ToList();

    public async Task<IReadOnlyList<DatabaseBranch>> DatabaseBranchesAsync(EnvScope scope, CancellationToken ct = default) =>
        Read.List(await Get(Project + "/db/branches", Scope(scope), ct: ct).ConfigureAwait(false), DatabaseBranch.From);

    /// <summary>This month's usage, or null when the server reports none for this project.</summary>
    public async Task<DatabaseUsage?> DatabaseUsageAsync(CancellationToken ct = default)
    {
        var e = await Get("/api/projects/db/neon-usage", [("granularity", "daily")], Slow, ct).ConfigureAwait(false);
        foreach (var item in Read.List(e, "projects", p => p))
        {
            if (Lenient.Str(item, "project_id") != ProjectId || Lenient.Obj(item, "totals") is not { } totals) continue;
            return new(Read.Number(totals, "compute_unit_seconds"),
                Read.Number(totals, "public_network_transfer_bytes") + Read.Number(totals, "private_network_transfer_bytes"));
        }
        return null;
    }

    private string Rows(DatabaseTable table) => $"{Project}/db/tables/{Segment(table.Schema)}/{Segment(table.Name)}/rows";

    public async Task<IReadOnlyList<DatabaseRow>> RowsAsync(DatabaseTable table, EnvScope scope, int limit, int offset, CancellationToken ct = default) =>
        Read.List(await Get(Rows(table), [("environment", scope.Wire()), ("limit", Number(limit)), ("offset", Number(offset))], Slow, ct)
            .ConfigureAwait(false), DatabaseRow.From);

    public Task InsertRowAsync(DatabaseTable table, EnvScope scope, IReadOnlyDictionary<string, JsonElement> values, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, Rows(table), null, Mutation(scope, null, values), null, ct);

    public Task UpdateRowAsync(DatabaseTable table, EnvScope scope, IReadOnlyDictionary<string, JsonElement> where,
        IReadOnlyDictionary<string, JsonElement> values, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Patch, Rows(table), null, Mutation(scope, NotEmpty(where), values), null, ct);

    public Task DeleteRowAsync(DatabaseTable table, EnvScope scope, IReadOnlyDictionary<string, JsonElement> where, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, Rows(table) + "/delete", null, Mutation(scope, NotEmpty(where), null), null, ct);

    /// <summary>A change without conditions would reach every row: refused before anything is sent.</summary>
    private static IReadOnlyDictionary<string, JsonElement> NotEmpty(IReadOnlyDictionary<string, JsonElement> where) =>
        where.Count > 0 ? where : throw new ArgumentException("A row change needs conditions.", nameof(where));

    private static byte[] Mutation(EnvScope scope, IReadOnlyDictionary<string, JsonElement>? where, IReadOnlyDictionary<string, JsonElement>? values) =>
        ProjectsApi.Json(w =>
        {
            foreach (var (name, map) in new[] { ("where", where), ("values", values) })
            {
                if (map is null) continue;
                w.WriteStartObject(name);
                foreach (var (column, value) in map)
                {
                    w.WritePropertyName(column);
                    value.WriteTo(w);
                }
                w.WriteEndObject();
            }
            w.WriteString("environment", scope.Wire());
        });

    // MARK: Analytics

    public Task EnableAnalyticsAsync(CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, $"/api/analytics/{Uri.EscapeDataString(ProjectId)}/init", null, EmptyBody, Slow, ct);

    public async Task<AnalyticsSnapshot> AnalyticsAsync(AnalyticsRange range, DateTimeOffset now, string timeZone, CancellationToken ct = default)
    {
        var root = "/api/analytics/data/" + Uri.EscapeDataString(ProjectId);
        var length = range switch
        {
            AnalyticsRange.Day => TimeSpan.FromDays(1),
            AnalyticsRange.Week => TimeSpan.FromDays(7),
            AnalyticsRange.Month => TimeSpan.FromDays(30),
            _ => TimeSpan.FromDays(90),
        };
        var end = now.ToUnixTimeMilliseconds();
        var bounds = new (string, string?)[] { ("startAt", Number(end - (long)length.TotalMilliseconds)), ("endAt", Number(end)) };
        // The series decides whether the page loads; a failing breakdown just stays empty.
        var series = await Get(root + "/pageviews", [.. bounds, ("unit", range == AnalyticsRange.Day ? "hour" : "day"), ("timezone", timeZone)], ct: ct)
            .ConfigureAwait(false);
        async Task<IReadOnlyList<AnalyticsPoint>> Metric(string type) =>
            await Optional(async () => Read.List(await Get(root + "/metrics", [.. bounds, ("type", type), ("limit", "8")], ct: ct).ConfigureAwait(false),
                AnalyticsPoint.From)).ConfigureAwait(false) ?? [];
        var pages = Metric("path");
        var referrers = Metric("referrer");
        var countries = Metric("country");
        var online = Optional(async () =>
        {
            var e = await Get(root + "/website/active", ct: ct).ConfigureAwait(false);
            return (object)(Lenient.Long(e, "visitors") ?? Lenient.Long(e, "x") ?? 0);
        });
        return new(Read.List(series, "pageviews", AnalyticsPoint.From), Read.List(series, "sessions", AnalyticsPoint.From),
            await pages.ConfigureAwait(false), await referrers.ConfigureAwait(false), await countries.ConfigureAwait(false),
            (long?)await online.ConfigureAwait(false));
    }

    // MARK: Storage

    public async Task<StorageState> StorageAsync(CancellationToken ct = default)
    {
        var e = await Get(Project + "/integrations/storage-status", ct: ct).ConfigureAwait(false);
        var ready = (Lenient.Bool(e, "enabled") ?? false) && (Lenient.Bool(e, "provisioned") ?? false);
        var files = ready
            ? Read.List(await Get(Project + "/integrations/storage-files", ct: ct).ConfigureAwait(false), "files", StorageFile.From)
                .Where(f => f.Id.Length > 0).ToList()
            : [];
        return new(ready, Lenient.Bool(e, "writable") ?? false,
            Lenient.Obj(e, "usage") is { } usage ? Read.Number(usage, "storedBytes") : null, files);
    }

    public Task EnableStorageAsync(CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, Project + "/integrations/ensure", null, ProjectsApi.Json(w => w.WriteBoolean("storage", true)), Slowest, ct);

    public Task DeleteStorageFileAsync(string fileId, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Delete, $"{Project}/integrations/storage-files/{Segment(fileId)}", null, null, null, ct);

    // MARK: Payments

    public Task ActivatePaymentsAsync(CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Post, Project + "/integrations/activate-pay", null, EmptyBody, Slowest, ct);

    public async Task<PayOverview> PaymentsAsync(CancellationToken ct = default)
    {
        // Products decide whether the page loads; the rest degrade to empty.
        var products = Read.List(await Get(Project + "/pay/products", ct: ct).ConfigureAwait(false), PayProduct.From);
        var transactions = await Optional(async () =>
            Read.List(await Get(Project + "/pay/transactions", ct: ct).ConfigureAwait(false), PayTransaction.From)).ConfigureAwait(false);
        var metrics = await Optional(async () =>
            (object)await Get(Project + "/pay/dashboard/metrics", [("days", "30")], ct: ct).ConfigureAwait(false)).ConfigureAwait(false);
        return new(metrics is JsonElement m ? Read.Number(m, "totalRevenue") : null,
            metrics is JsonElement u ? Lenient.Long(u, "activeUsers") : null, products, transactions ?? []);
    }

    // MARK: Repository

    public async Task<IReadOnlyList<RepoBranch>> BranchesAsync(CancellationToken ct = default) =>
        Read.List(await Get($"/api/github-ops/{Uri.EscapeDataString(ProjectId)}/branches", ct: ct).ConfigureAwait(false), RepoBranch.From)
            .Where(b => b.Name.Length > 0).DistinctBy(b => b.Name).ToList();

    public async Task<IReadOnlyList<RepoCommit>> CommitsAsync(string branch, CancellationToken ct = default) =>
        Read.List(await Get($"/api/github-ops/{Uri.EscapeDataString(ProjectId)}/commits",
            [("branch", branch), ("limit", "50"), ("include_stats", "false")], ct: ct).ConfigureAwait(false), RepoCommit.From);

    public async Task<IReadOnlyList<CommitFile>> CommitFilesAsync(string sha, CancellationToken ct = default) =>
        Read.List(await Get($"/api/github-ops/{Uri.EscapeDataString(ProjectId)}/commits/{Segment(sha)}/diff", timeout: Slow, ct: ct)
            .ConfigureAwait(false), "files", CommitFile.From);

    // MARK: Plumbing

    private static (string, string?)[] Scope(EnvScope scope) => [("environment", scope.Wire())];
    private string EnvVar(long id) => $"{Project}/env-vars/{Number(id)}";
    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>One path segment: it cannot change the shape of the endpoint.</summary>
    private static string Segment(string value) => value is "." or ".." ? "_" : Uri.EscapeDataString(value.Replace('/', '_').Replace('?', '_'));

    private static async Task<T?> Optional<T>(Func<Task<T>> read) where T : class
    {
        try { return await read().ConfigureAwait(false); }
        catch (AccountApiException e) when (!e.IsCancelled && !e.IsUnauthorized) { return null; }
    }

    /// <summary>The payload, or an undefined element (read as empty) when the server sent none.</summary>
    private async Task<JsonElement> Send(AccountHttpMethod method, string path, byte[]? body, IReadOnlyList<(string, string?)>? query = null,
        TimeSpan? timeout = null, CancellationToken ct = default) =>
        await client.RequestAsync(method, path, query, body, timeout, ct).ConfigureAwait(false) ?? default;

    private Task<JsonElement> Get(string path, IReadOnlyList<(string, string?)>? query = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        Send(AccountHttpMethod.Get, path, null, query, timeout, ct);

    private Task<JsonElement> Post(string path, byte[] body, TimeSpan? timeout = null, IReadOnlyList<(string, string?)>? query = null, CancellationToken ct = default) =>
        Send(AccountHttpMethod.Post, path, body, query, timeout, ct);
}
