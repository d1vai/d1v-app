using System.Globalization;
using System.Text;
using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud.Chat;

/// <summary>
/// The chat calls of ChatService.swift (sessions, history, model selection, the cloud workspace)
/// over the account's <see cref="AccountApiClient"/>. Every failure is an <see cref="AccountApiException"/>.
/// </summary>
/// <param name="upload">
/// Sends the multipart image upload, which the account client cannot (it only sends JSON). Null:
/// no attachments (demo mode).
/// </param>
public sealed class ChatApi(AccountApiClient client, IAccountHttp? upload = null)
{
    public const int HistoryPageSize = 60;
    private static readonly TimeSpan ExecuteTimeout = TimeSpan.FromSeconds(120);

    public AccountApiClient Client { get; } = client;
    public bool CanUpload => upload is not null;

    /// <summary>Starts a run. <see cref="AccountErrorKind.WorkspaceHoursExhausted"/> when the plan has no time left.</summary>
    public async Task<ExecuteSessionResponse> ExecuteAsync(string projectId, ExecuteSessionRequest request, CancellationToken ct = default)
    {
        var payload = await Client.RequestAsync(AccountHttpMethod.Post, $"/api/projects/{Esc(projectId)}/sessions/execute", null, request.ToJson(),
            ExecuteTimeout, ct).ConfigureAwait(false);
        return (payload is { } e ? ExecuteSessionResponse.Read(e) : null)
            ?? throw new AccountApiException(AccountErrorKind.Decoding, "Missing session_id");
    }

    public Task CancelAsync(string sessionId, CancellationToken ct = default) =>
        Client.SendAsync(AccountHttpMethod.Post, $"/api/projects/sessions/{Esc(sessionId)}/cancel", null, Encoding.UTF8.GetBytes("{}"), null, ct);

    public async Task<ActiveSession?> ActiveSessionAsync(string projectId, CancellationToken ct = default) =>
        await Get($"/api/projects/{Esc(projectId)}/sessions/active", null, ct).ConfigureAwait(false) is { } e ? ActiveSession.Read(e) : null;

    /// <summary>One page of history, oldest first. Pass the oldest loaded entry as <paramref name="before"/> to page back.</summary>
    public async Task<IReadOnlyList<ChatHistoryEntry>> HistoryAsync(string projectId, ChatHistoryEntry? before = null, int limit = HistoryPageSize,
        CancellationToken ct = default)
    {
        var payload = await Get($"/api/projects/{Esc(projectId)}/history", HistoryQuery(before, limit), ct).ConfigureAwait(false);
        if (payload is not { } e) return [];
        var list = e.ValueKind == JsonValueKind.Array ? e
            : new[] { "data", "items", "history", "messages" }.Select(name => e.At(name)).FirstOrDefault(v => v.ValueKind == JsonValueKind.Array);
        var entries = list.Items().Select(ChatHistoryEntry.Read).OfType<ChatHistoryEntry>().ToList();
        entries.Sort(ChatHistoryEntry.Compare);
        return entries;
    }

    /// <summary>
    /// The cursor is the entry's timestamp exactly as the server sent it (zone-less UTC; the server
    /// rejects a zoned one) plus its id, which keeps rows of the same second from being skipped.
    /// </summary>
    public static IReadOnlyList<(string, string?)> HistoryQuery(ChatHistoryEntry? before, int limit)
    {
        var timestamp = before?.CreatedAtRaw.Trim().NonEmpty();
        return
        [
            ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ("message_type", "all"),
            ("include_payload", "true"),
            ("before_ts", timestamp),
            ("before_id", timestamp is null ? null : before!.NumericId?.ToString(CultureInfo.InvariantCulture)),
        ];
    }

    public async Task<ModelConfig> ModelConfigAsync(CancellationToken ct = default) =>
        ModelConfig.Read(await Require(Get("/api/model-config", null, ct)).ConfigureAwait(false));

    public Task SetModelAsync(string id, CancellationToken ct = default) =>
        Client.SendAsync(AccountHttpMethod.Put, "/api/model-config", null, ProjectsApi.Json(w => w.WriteString("model", id)), null, ct);

    /// <summary>The workspace's state. Also tells the server it is in use, which keeps it from idling out.</summary>
    public async Task<WorkspaceState> WorkspaceStatusAsync(string projectId, CancellationToken ct = default) =>
        WorkspaceState.Read(await Require(Get("/api/workspace/status", [("keepalive", "1"), ("project_id", projectId)], ct)).ConfigureAwait(false));

    /// <summary>Asks the server to start the workspace.</summary>
    public async Task<WorkspaceState> DiscoverWorkspaceAsync(string projectId, CancellationToken ct = default) =>
        WorkspaceState.Read(await Require(Client.RequestAsync(AccountHttpMethod.Post, "/api/workspace/discover", [("project_id", projectId)],
            Encoding.UTF8.GetBytes("{}"), TimeSpan.FromSeconds(60), ct)).ConfigureAwait(false));

    /// <summary>Uploads an image and returns its public URL.</summary>
    public async Task<string> UploadImageAsync(byte[] data, string filename, string contentType, CancellationToken ct = default)
    {
        var http = upload ?? throw new AccountApiException(AccountErrorKind.Transport, "Uploads are not available");
        try
        {
            return await SendUploadAsync(http, data, filename, contentType, ct).ConfigureAwait(false);
        }
        catch (AccountApiException e) when (e.IsUnauthorized)
        {
            // The account client owns the refresh: any call through it renews the token or ends the session.
            await Get("/api/user/info", null, ct).ConfigureAwait(false);
            return await SendUploadAsync(http, data, filename, contentType, ct).ConfigureAwait(false);
        }
    }

    private async Task<string> SendUploadAsync(IAccountHttp http, byte[] data, string filename, string contentType, CancellationToken ct)
    {
        var boundary = "d1v-" + Guid.NewGuid().ToString("N");
        var headers = Client.Headers(Client.Token);
        headers["Content-Type"] = "multipart/form-data; boundary=" + boundary;
        var request = new AccountHttpRequest(AccountHttpMethod.Post, Client.Url("/api/upload/pic"), headers,
            Multipart(boundary, filename, contentType, data), ExecuteTimeout);
        AccountHttpResponse response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw AccountApiException.From(e);
        }
        var payload = AccountEnvelope.Payload(response.Body, response.Status);
        return payload?.Text().NonEmpty() ?? throw new AccountApiException(AccountErrorKind.Decoding, "Upload returned no address");
    }

    /// <summary>One file in the <c>file</c> field.</summary>
    public static byte[] Multipart(string boundary, string filename, string contentType, byte[] data)
    {
        static string Escape(string v) => v.Replace("\"", "%22").Replace("\r", "").Replace("\n", "");
        using var body = new MemoryStream();
        void Append(string text) => body.Write(Encoding.UTF8.GetBytes(text));
        Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{Escape(filename)}\"\r\n");
        Append($"Content-Type: {Escape(contentType)}\r\n\r\n");
        body.Write(data);
        Append($"\r\n--{boundary}--\r\n");
        return body.ToArray();
    }

    private static string Esc(string id) => Uri.EscapeDataString(id);

    private Task<JsonElement?> Get(string path, IReadOnlyList<(string, string?)>? query, CancellationToken ct) =>
        Client.RequestAsync(AccountHttpMethod.Get, path, query, null, null, ct);

    private static async Task<JsonElement> Require(Task<JsonElement?> request) =>
        await request.ConfigureAwait(false) ?? throw new AccountApiException(AccountErrorKind.Decoding, "Response has no data");
}
