using System.Globalization;
using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

/// <summary>Request and response helpers of the community and account clients.</summary>
internal static class CloudJson
{
    public static byte[] Body(params (string Name, object Value)[] fields) => ProjectsApi.Json(w =>
    {
        foreach (var (name, value) in fields)
        {
            switch (value)
            {
                case bool b: w.WriteBoolean(name, b); break;
                case int i: w.WriteNumber(name, i); break;
                case long l: w.WriteNumber(name, l); break;
                default: w.WriteString(name, value.ToString()); break;
            }
        }
    });

    public static double? Double(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetDouble(out var d) => d,
            JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) => s,
            _ => null,
        };
    }

    public static IReadOnlyList<string> Strings(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : [];

    /// <summary>A bare array, or the array under one of <paramref name="keys"/>.</summary>
    public static IReadOnlyList<T> List<T>(JsonElement? payload, Func<JsonElement, T> read, params string[] keys)
    {
        if (payload is not { } e) return [];
        if (e.ValueKind == JsonValueKind.Array) return e.EnumerateArray().Select(read).ToList();
        foreach (var key in keys)
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array)
                return list.EnumerateArray().Select(read).ToList();
        throw new AccountApiException(AccountErrorKind.Decoding, "Response is not a list");
    }

    public static JsonElement Require(JsonElement? payload) =>
        payload ?? throw new AccountApiException(AccountErrorKind.Decoding, "Response has no data");

    public static Task<JsonElement?> Get(this AccountApiClient client, string path, CancellationToken ct, params (string, string?)[] query) =>
        client.RequestAsync(AccountHttpMethod.Get, path, query, null, null, ct);

    public static Task<JsonElement?> Post(this AccountApiClient client, string path, byte[]? body, CancellationToken ct, TimeSpan? timeout = null) =>
        client.RequestAsync(AccountHttpMethod.Post, path, null, body ?? Body(), timeout, ct);
}
