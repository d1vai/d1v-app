using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud.Shells;

/// <summary>What opens a shell's WebSocket. The ticket is a credential: ToString never shows it.</summary>
public sealed record ShellConnection(string SessionId, string WebSocketUrl, string Ticket, string Cwd = "", DateTimeOffset? TicketExpiresAt = null)
{
    public override string ToString() => $"ShellConnection({SessionId})";

    public static ShellConnection From(JsonElement? payload)
    {
        if (payload is { } e && Lenient.Str(e, "session_id")?.Trim() is { Length: > 0 } id
            && Lenient.Str(e, "websocket_url")?.Trim() is { Length: > 0 } url
            && Lenient.Str(e, "connection_ticket")?.Trim() is { Length: > 0 } ticket)
            return new(id, url, ticket, Lenient.Str(e, "cwd") ?? "", CloudDates.Parse(Lenient.Str(e, "ticket_expires_at")));
        throw new AccountApiException(AccountErrorKind.Decoding, "incomplete shell connection");
    }
}

/// <summary>The REST side of the terminal (ShellSessionService.swift).</summary>
public sealed class ShellSessionsApi(AccountApiClient client)
{
    /// <summary>A shell in a project's workspace, or in the account's (null).</summary>
    public async Task<ShellConnection> CreateAsync(string? projectId, int columns, int rows, CancellationToken ct = default)
    {
        var path = projectId is null ? "/api/workspace/shell-sessions" : $"/api/projects/{Uri.EscapeDataString(projectId)}/shell-sessions";
        var body = ProjectsApi.Json(w =>
        {
            w.WriteString("target", projectId is null ? "workspace" : "project");
            w.WriteNumber("cols", columns);
            w.WriteNumber("rows", rows);
            w.WriteString("shell", "auto");
        });
        return ShellConnection.From(await client.RequestAsync(AccountHttpMethod.Post, path, null, body, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));
    }

    /// <summary>A fresh single-use ticket for reconnecting.</summary>
    public async Task<ShellConnection> TicketAsync(string sessionId, CancellationToken ct = default) =>
        ShellConnection.From(await client.RequestAsync(AccountHttpMethod.Post, Session(sessionId) + "/ticket", null, "{}"u8.ToArray(), null, ct)
            .ConfigureAwait(false));

    public Task CloseAsync(string sessionId, CancellationToken ct = default) =>
        client.SendAsync(AccountHttpMethod.Delete, Session(sessionId), null, null, null, ct);

    private static string Session(string id) => "/api/shell-sessions/" + Uri.EscapeDataString(id);
}
