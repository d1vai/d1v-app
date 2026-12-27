namespace D1V.Core.Cloud;

/// <summary>Web addresses of the cloud pages (WebLink in DeploymentModels.swift).</summary>
public static class CloudLinks
{
    /// <summary>
    /// A server-provided address, with https:// added when it has no scheme. Null unless the
    /// result is http or https: these are handed to the system to open.
    /// </summary>
    public static Uri? Web(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            && url.Host.Length > 0 && url.UserInfo.Length == 0 ? url : null;
    }

    /// <summary>The project's page on d1v.ai, optionally at a section such as <c>database</c>.</summary>
    public static Uri ProjectPage(string id, string? section = null) =>
        new("https://www.d1v.ai/project/" + Uri.EscapeDataString(id) + (section is null ? "" : "/" + section));
}
