using System.Globalization;
using System.Text;
using System.Text.Json;

namespace D1V.Core.Cloud.Chat;

/// <summary>Reading of chat payloads (the JSONValue helpers of ChatModels.swift).</summary>
public static class ChatJson
{
    /// <summary>A missing value: <see cref="JsonValueKind.Undefined"/>.</summary>
    public static readonly JsonElement None = default;

    public static bool IsNull(this JsonElement e) => e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    public static bool IsObject(this JsonElement e) => e.ValueKind == JsonValueKind.Object;

    /// <summary>The member, or <see cref="None"/> when this is not an object or has no such member.</summary>
    public static JsonElement At(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : None;

    /// <summary>The value when it is a string (no coercion).</summary>
    public static string? Text(this JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    /// <summary>Strings, numbers and booleans as text; null for everything else.</summary>
    public static string? Scalar(this JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    /// <summary>Any value as display text: strings as they are, everything else as compact JSON.</summary>
    public static string Loose(this JsonElement e) => e.IsNull() ? "" : e.Scalar() ?? e.Stable();

    public static bool? Flag(this JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public static int? Int(this JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number when e.TryGetInt32(out var i) => i,
        JsonValueKind.Number when e.TryGetDouble(out var d) && d is >= int.MinValue and <= int.MaxValue => (int)d,
        JsonValueKind.String when int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) => s,
        _ => null,
    };

    public static IEnumerable<JsonElement> Items(this JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : Enumerable.Empty<JsonElement>();

    /// <summary>JSON text with object keys sorted, so equal values always give equal text.</summary>
    public static string Stable(this JsonElement e) => Write(e, false);

    /// <summary>Indented JSON for showing a payload.</summary>
    public static string Pretty(this JsonElement e) => Write(e, true);

    public static string Quote(string value) => Write(JsonSerializer.SerializeToElement(value, ChatJsonContext.Default.String), false);

    private static string Write(JsonElement e, bool indented)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = indented,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            WriteSorted(w, e);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteSorted(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var property in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(property.Name);
                    WriteSorted(w, property.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) WriteSorted(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.Undefined:
                w.WriteNullValue();
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    /// <summary>Parses JSON text; null when it is not valid JSON.</summary>
    public static JsonElement? Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Some rows store the payload as JSON text: the decoded value when it looks like JSON.</summary>
    public static JsonElement Coerced(this JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return e;
        var trimmed = e.GetString()!.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return e;
        return Parse(trimmed) ?? e;
    }

    /// <summary>The object with <paramref name="name"/> set to a string.</summary>
    public static JsonElement With(this JsonElement e, string name, string value)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            foreach (var property in e.EnumerateObject())
                if (property.Name != name) property.WriteTo(w);
            w.WriteString(name, value);
            w.WriteEndObject();
        }
        return Parse(Encoding.UTF8.GetString(stream.ToArray()))!.Value;
    }

    public static string? NonEmpty(this string? value) => string.IsNullOrEmpty(value) ? null : value;
    public static string? Trimmed(this string? value) => value?.Trim().NonEmpty();
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class ChatJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
