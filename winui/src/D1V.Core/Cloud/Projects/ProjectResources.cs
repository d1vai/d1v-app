using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

// ProjectResourceModels.swift and ProjectInsightModels.swift, read as leniently as the Mac reads them.

internal static class Read
{
    public static string Str(JsonElement e, params string[] names)
    {
        foreach (var name in names)
            if (Lenient.Str(e, name) is { } value) return value;
        return "";
    }

    public static double Number(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return 0;
        return Number(v);
    }

    public static double Number(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.GetDouble(),
        JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0,
    };

    public static IReadOnlyList<T> List<T>(JsonElement e, Func<JsonElement, T> read) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(read).ToList() : [];

    public static IReadOnlyList<T> List<T>(JsonElement e, string name, Func<JsonElement, T> read) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? List(v, read) : [];
}

/// <summary>Which set of variables or which database a request addresses (<c>environment</c>).</summary>
public enum EnvScope { Dev, Prod }

public static class EnvScopes
{
    public static string Wire(this EnvScope scope) => scope == EnvScope.Dev ? "dev" : "prod";
}

/// <summary>One entry of <c>GET /api/projects/{id}/env-vars</c>. Its value is a secret: ToString never shows it.</summary>
public sealed record ProjectEnvVar(long Id, string Key, string Value = "", string? ValuePreview = null, string? Summary = null,
    bool IsSensitive = false, EnvScope Scope = EnvScope.Dev, string Source = "user", bool IsLocked = false)
{
    public bool IsPlatformManaged => Source == "platform";
    public bool CanEdit => !IsLocked;
    /// <summary>True when the server did not send the real value.</summary>
    public bool IsMasked => Value.Length == 0 || Value == "***";

    public override string ToString() => $"ProjectEnvVar({Key}, <redacted>)";

    public static ProjectEnvVar From(JsonElement e) => new(
        Lenient.Long(e, "id") ?? 0,
        Read.Str(e, "key"),
        Read.Str(e, "value"),
        Lenient.Str(e, "value_preview"),
        Lenient.Str(e, "description"),
        Lenient.Bool(e, "is_sensitive") ?? Lenient.Bool(e, "is_encrypted") ?? false,
        (Lenient.Str(e, "environment") ?? "dev").StartsWith("prod", StringComparison.Ordinal) ? EnvScope.Prod : EnvScope.Dev,
        Lenient.Str(e, "source") ?? "user",
        Lenient.Bool(e, "is_locked") ?? false);
}

public sealed record EnvExport(string Content, string Filename)
{
    public override string ToString() => $"EnvExport({Filename}, <redacted>)";
}

public sealed record EnvImportResult(long Created, long Updated, long Skipped);

/// <summary>Display rules for values that may be secrets.</summary>
public static partial class SecretText
{
    public const string Mask = "••••••••";

    [GeneratedRegex(@"passw|secret|token|api_?key|private_?key|credential|connection_?string|database_url|dsn", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"[a-z][a-z0-9+.\-]*://[^/\s:@]*:[^/\s@]+@|-----BEGIN [A-Z ]*PRIVATE KEY", RegexOptions.IgnoreCase)]
    private static partial Regex SecretValue();

    /// <summary>A column or variable name, or a value (a connection string with its password), that should stay hidden.</summary>
    public static bool Looks(string name, string value) => value.Length > 0 && (SecretName().IsMatch(name) || SecretValue().IsMatch(value));
}

// MARK: Database

public enum DatabaseKind { Integer, Decimal, Boolean, Json, Text }

public sealed record DatabaseColumn(string Name, string DataType = "text", bool IsNullable = true, string? Default = null, bool IsPrimaryKey = false)
{
    public DatabaseKind Kind
    {
        get
        {
            var type = DataType.ToLowerInvariant();
            if (type.StartsWith("interval", StringComparison.Ordinal) || type == "point") return DatabaseKind.Text;
            if (type.EndsWith("[]", StringComparison.Ordinal) || type == "array" || type.Contains("json")) return DatabaseKind.Json;
            if (type.Contains("int") || type.Contains("serial")) return DatabaseKind.Integer;
            if (new[] { "numeric", "decimal", "real", "double precision", "money" }.Any(type.Contains)) return DatabaseKind.Decimal;
            return type.StartsWith("bool", StringComparison.Ordinal) ? DatabaseKind.Boolean : DatabaseKind.Text;
        }
    }

    /// <summary>True when the database fills the value in (serial, <c>now()</c> …).</summary>
    public bool HasDefault => !string.IsNullOrEmpty(Default);

    public static DatabaseColumn From(JsonElement e) => e.ValueKind == JsonValueKind.String
        ? new(e.GetString()!)
        : new(Read.Str(e, "name"), Lenient.Str(e, "data_type") ?? "text", Lenient.Bool(e, "is_nullable") ?? true,
            Lenient.Str(e, "default"), Lenient.Bool(e, "is_primary_key") ?? false);
}

public sealed record DatabaseTable(string Schema, string Name, string Kind, IReadOnlyList<DatabaseColumn> Columns,
    IReadOnlyList<string> PrimaryKey, long? RowCount = null)
{
    public string Id => $"{Schema}.{Name}";
    public bool IsView => Kind.Contains("view", StringComparison.OrdinalIgnoreCase);

    public static DatabaseTable From(JsonElement e)
    {
        var columns = Read.List(e, "columns", DatabaseColumn.From);
        var declared = Read.List(e, "primary_key", k => k.ValueKind == JsonValueKind.String ? k.GetString()! : "").Where(k => k.Length > 0).ToList();
        return new(Lenient.Str(e, "schema") ?? Lenient.Str(e, "schema_name") ?? "public", Read.Str(e, "name", "table_name"),
            Lenient.Str(e, "kind") ?? "BASE TABLE", columns,
            declared.Count > 0 ? declared : columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList(), Lenient.Long(e, "row_count"));
    }
}

public sealed record DatabaseBranch(string Id, string Name, bool IsPrimary)
{
    public static DatabaseBranch From(JsonElement e) => new(Read.Str(e, "id"), Read.Str(e, "name"), Lenient.Bool(e, "primary") ?? false);
}

public sealed record DatabaseUsage(double ComputeSeconds, double TransferBytes);

/// <summary>One row, its cells as the server sent them (numbers keep their precision).</summary>
public sealed record DatabaseRow(IReadOnlyDictionary<string, JsonElement> Values)
{
    public static DatabaseRow From(JsonElement e) => new(e.ValueKind == JsonValueKind.Object
        ? e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal)
        : []);

    public override string ToString() => $"DatabaseRow({Values.Count} values)";

    /// <summary>Text for a cell; null stands for SQL NULL.</summary>
    public static string? Text(JsonElement? value) => value is not { } v ? null : v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => v.GetString(),
        _ => v.GetRawText(),
    };

    public string? Text(string column) => Text(Values.TryGetValue(column, out var v) ? v : null);

    /// <summary>The JSON null.</summary>
    public static JsonElement Null => Literal("null");

    private static JsonElement Literal(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>The row as a JSON object, for copying.</summary>
    public string ToJson()
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in Values)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Parses typed text for a column. Null when it does not fit the column's type.</summary>
    public static JsonElement? Parse(string text, DatabaseColumn column)
    {
        var trimmed = text.Trim();
        switch (column.Kind)
        {
            case DatabaseKind.Integer:
                return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? Literal(l.ToString(CultureInfo.InvariantCulture)) : null;
            case DatabaseKind.Decimal:
                return decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Literal(d.ToString(CultureInfo.InvariantCulture)) : null;
            case DatabaseKind.Boolean:
                return trimmed.ToLowerInvariant() switch
                {
                    "true" or "t" or "1" or "yes" => Literal("true"),
                    "false" or "f" or "0" or "no" => Literal("false"),
                    _ => null,
                };
            case DatabaseKind.Json:
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    return document.RootElement.Clone();
                }
                catch (JsonException) { return null; }
            default:
                return Literal($"\"{JsonEncodedText.Encode(text)}\"");
        }
    }

    /// <summary>Conditions that pick out this row: the primary key when the table has one, else every scalar column.</summary>
    public IReadOnlyDictionary<string, JsonElement> Identity(DatabaseTable table)
    {
        var keyed = table.PrimaryKey.Where(k => Values.TryGetValue(k, out var v) && v.ValueKind != JsonValueKind.Null).ToList();
        if (table.PrimaryKey.Count > 0 && keyed.Count == table.PrimaryKey.Count) return keyed.ToDictionary(k => k, k => Values[k]);
        return Values.Where(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            .ToDictionary(p => p.Key, p => p.Value);
    }
}

// MARK: Domains

public sealed record DnsRecord(string Type, string Name, string Value);

public sealed record ProjectDomain(long Id, string Domain, bool IsVerified, bool IsPrimary, IReadOnlyList<DnsRecord> Verification, string? Error = null)
{
    public static ProjectDomain From(JsonElement e) => new(
        Lenient.Long(e, "id") ?? 0,
        Read.Str(e, "domain"),
        string.Equals(Lenient.Str(e, "status"), "verified", StringComparison.OrdinalIgnoreCase),
        Lenient.Bool(e, "is_primary") ?? false,
        Read.List(e, "verification", r => new DnsRecord(Read.Str(r, "type"), Read.Str(r, "domain"), Read.Str(r, "value")))
            .Where(r => r.Value.Length > 0).ToList(),
        Lenient.Str(e, "error_message"));
}

public sealed record DomainList(string? PlatformDomain, IReadOnlyList<ProjectDomain> Domains);

/// <summary>Checks a host name typed by the user before it is sent to the server.</summary>
public static class DomainName
{
    public static string Normalize(string raw)
    {
        var text = raw.Trim().ToLowerInvariant();
        if (text.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0) text = text[(scheme + 3)..];
        if (text.IndexOf('/') is var slash and >= 0) text = text[..slash];
        return text.TrimEnd('.');
    }

    public static bool IsValid(string raw)
    {
        var host = Normalize(raw);
        var labels = host.Split('.');
        return host.Length <= 253 && labels.Length >= 2 && labels.All(l => l.Length is > 0 and <= 63 && !l.StartsWith('-') && !l.EndsWith('-')
            && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}

// MARK: Analytics

public enum AnalyticsRange { Day, Week, Month, Quarter }

public sealed record AnalyticsPoint(string Label, double Value)
{
    public static AnalyticsPoint From(JsonElement e) => new(Read.Str(e, "x", "t"), Read.Number(e, "y"));
}

public sealed record AnalyticsSnapshot(IReadOnlyList<AnalyticsPoint> Pageviews, IReadOnlyList<AnalyticsPoint> Visits,
    IReadOnlyList<AnalyticsPoint> Pages, IReadOnlyList<AnalyticsPoint> Referrers, IReadOnlyList<AnalyticsPoint> Countries, long? Online)
{
    public long TotalPageviews => (long)Pageviews.Sum(p => p.Value);
    public long TotalVisits => (long)Visits.Sum(p => p.Value);
}

// MARK: Storage

public sealed record StorageFile(string Id, string Name, long? Size, string MimeType)
{
    public static StorageFile From(JsonElement e) => new(Read.Str(e, "id"),
        Lenient.Str(e, "originalName") ?? Lenient.Str(e, "original_name") ?? Lenient.Str(e, "name") ?? Read.Str(e, "id"),
        Lenient.Long(e, "size"), Read.Str(e, "mimeType", "mime_type"));
}

public sealed record StorageState(bool IsReady, bool Writable, double? StoredBytes, IReadOnlyList<StorageFile> Files);

// MARK: Payments

public sealed record PayProduct(string Id, string Name, bool Active, double? Amount, string Currency, string? Interval)
{
    public static PayProduct From(JsonElement e)
    {
        var prices = Read.List(e, "prices", p => p.Clone());
        JsonElement? price = prices.Where(p => Lenient.Bool(p, "active") ?? true).Concat(prices).Select(p => (JsonElement?)p).FirstOrDefault();
        return new(Read.Str(e, "id"), Read.Str(e, "name"), Lenient.Bool(e, "active") ?? Lenient.Bool(e, "is_active") ?? true,
            price is { } a ? Read.Number(a, "amount") : null,
            (price is { } c ? Lenient.Str(c, "currency") : null)?.ToUpperInvariant() ?? "USD",
            price is { } i ? Lenient.Str(i, "interval") : null);
    }
}

public sealed record PayTransaction(string Id, double Amount, string Currency, string Status, string? CustomerEmail, string? Product, string? CreatedAt)
{
    public static PayTransaction From(JsonElement e) => new(Read.Str(e, "id"), Read.Number(e, "amount"),
        (Lenient.Str(e, "currency") ?? "USD").ToUpperInvariant(), Lenient.Str(e, "status") ?? "pending",
        Lenient.Str(e, "customerEmail") ?? Lenient.Str(e, "customer_email"),
        (Lenient.Obj(e, "product") is { } p ? Lenient.Str(p, "name") : null) ?? Lenient.Str(e, "product_name"),
        Lenient.Str(e, "createdAt") ?? Lenient.Str(e, "created_at"));
}

public sealed record PayOverview(double? Revenue, long? ActiveUsers, IReadOnlyList<PayProduct> Products, IReadOnlyList<PayTransaction> Transactions);

// MARK: Repository

public sealed record RepoBranch(string Name, bool IsProtected)
{
    public static RepoBranch From(JsonElement e) => e.ValueKind == JsonValueKind.String
        ? new(e.GetString()!, false)
        : new(Read.Str(e, "name"), Lenient.Bool(e, "protected") ?? false);
}

public sealed record RepoCommit(string Sha, string Message, string? Author, string? Date)
{
    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
    public string Title => Message.Split('\n', '\r')[0];

    public static RepoCommit From(JsonElement e)
    {
        var author = Lenient.Obj(e, "author");
        return new(Read.Str(e, "sha"), Read.Str(e, "message"),
            author is { } a ? Lenient.Str(a, "name") : null, author is { } d ? Lenient.Str(d, "date") : null);
    }
}

public sealed record CommitFile(string Filename, string Status, long Additions, long Deletions, string? Patch)
{
    public static CommitFile From(JsonElement e) => new(Read.Str(e, "filename"), Lenient.Str(e, "status") ?? "modified",
        Lenient.Long(e, "additions") ?? 0, Lenient.Long(e, "deletions") ?? 0, Lenient.Str(e, "patch"));
}
