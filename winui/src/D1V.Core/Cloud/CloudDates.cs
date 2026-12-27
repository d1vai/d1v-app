using System.Globalization;

namespace D1V.Core.Cloud;

/// <summary>The backend's timestamps (DateParsing.swift): ISO 8601 with or without zone and fraction; zone-less means UTC.</summary>
public static class CloudDates
{
    private static readonly string[] Formats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd HH:mm:ss",
    ];

    public static DateTimeOffset? Parse(string? raw)
    {
        var text = (raw ?? "").Trim();
        return text.Length > 0 && DateTimeOffset.TryParseExact(text, Formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }
}
