using System.Globalization;
using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

/// <summary>
/// The project calls of ProjectService.swift and ProjectDetailService.swift, over the account's
/// <see cref="AccountApiClient"/> (which adds the token and recovers from a 401). Every failure
/// is an <see cref="AccountApiException"/>.
/// </summary>
public sealed class ProjectsApi(AccountApiClient client)
{
    /// <summary>Bootstrapping a project can take minutes.</summary>
    public static readonly TimeSpan CreateTimeout = TimeSpan.FromSeconds(480);

    public AccountApiClient Client { get; } = client;

    public async Task<IReadOnlyList<CloudProject>> ListAsync(long? organizationId = null, CancellationToken ct = default)
    {
        var query = organizationId is { } org ? new (string, string?)[] { ("organization_id", org.ToString(CultureInfo.InvariantCulture)) } : null;
        return Array(await Get("/api/projects", query, ct).ConfigureAwait(false), CloudProject.Read);
    }

    public async Task<CloudProject> ProjectAsync(string id, CancellationToken ct = default) =>
        CloudProject.Read(Require(await Get(Project(id), null, ct).ConfigureAwait(false)));

    public async Task<IReadOnlyList<ProjectTemplate>> TemplatesAsync(CancellationToken ct = default) =>
        Array(await Get("/api/projects/templates", null, ct).ConfigureAwait(false), ProjectTemplate.Read);

    /// <summary>Creates a project from a prompt. <see cref="AccountErrorKind.ProjectLimitReached"/> at the plan's limit.</summary>
    public async Task<CloudProject> CreateAsync(CreateProjectRequest request, CancellationToken ct = default)
    {
        var payload = Require(await Client.RequestAsync(AccountHttpMethod.Post, "/api/projects/create-with-integrations", null, request.ToJson(),
            CreateTimeout, ct).ConfigureAwait(false));
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.Object)
            return CloudProject.Read(p);
        throw new AccountApiException(AccountErrorKind.Decoding, "missing project");
    }

    /// <summary>The updated project, or null when the server answered without one (fetch it again).</summary>
    public async Task<CloudProject?> UpdateAsync(string id, string name, string summary, string emoji, CancellationToken ct = default)
    {
        var body = Json(w => { w.WriteString("project_name", name); w.WriteString("project_description", summary); w.WriteString("emoji", emoji); });
        var payload = await Client.RequestAsync(AccountHttpMethod.Put, Project(id), null, body, null, ct).ConfigureAwait(false);
        return payload is { } e && CloudProject.Read(e) is { Id.Length: > 0 } project ? project : null;
    }

    public Task DeleteAsync(string id, CancellationToken ct = default) =>
        Client.SendAsync(AccountHttpMethod.Delete, Project(id), null, null, null, ct);

    /// <summary>Sends a transfer request to another account; the recipient has to accept it.</summary>
    public Task TransferAsync(string id, string targetEmail, CancellationToken ct = default) =>
        Client.SendAsync(AccountHttpMethod.Post, Project(id) + "/transfer", null, Json(w => w.WriteString("target_email", targetEmail)), null, ct);

    public async Task<IReadOnlyList<CloudDeployment>> DeploymentsAsync(string projectId, int limit = 50, CancellationToken ct = default) =>
        await Get($"/api/deployment/{Uri.EscapeDataString(projectId)}/deployments", [("limit", limit.ToString(CultureInfo.InvariantCulture))], ct)
            .ConfigureAwait(false) is { } e ? CloudDeployment.ReadList(e) : [];

    private static string Project(string id) => "/api/projects/" + Uri.EscapeDataString(id);

    private Task<JsonElement?> Get(string path, IReadOnlyList<(string, string?)>? query, CancellationToken ct) =>
        Client.RequestAsync(AccountHttpMethod.Get, path, query, null, null, ct);

    private static JsonElement Require(JsonElement? payload) =>
        payload ?? throw new AccountApiException(AccountErrorKind.Decoding, "Response has no data");

    private static IReadOnlyList<T> Array<T>(JsonElement? payload, Func<JsonElement, T> read) =>
        Require(payload) is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(read).ToList()
            : throw new AccountApiException(AccountErrorKind.Decoding, "Response is not a list");

    internal static byte[] Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        return stream.ToArray();
    }
}
