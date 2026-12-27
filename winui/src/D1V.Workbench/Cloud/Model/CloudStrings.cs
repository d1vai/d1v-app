using System.Globalization;
using System.Xml.Linq;
using D1V.Core.Localization;

namespace D1V.Workbench.Cloud;

/// <summary>
/// Strings of the cloud pages: every <c>Strings/&lt;language&gt;/Cloud*.resw</c>, one file per
/// area (embedded, read without MRT like ViewStrings). A key is unique across the files.
/// The wording is the macOS app's where it has one.
/// </summary>
public static class CloudStrings
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Tables = new(StringComparer.Ordinal);

    public static string T(string key)
    {
        var language = L.Language == L.SimplifiedChinese ? "zh-Hans" : "en-US";
        if (Table(language).TryGetValue(key, out var value) && value.Length > 0) return value;
        if (language != "en-US" && Table("en-US").TryGetValue(key, out var english)) return english;
        return key;
    }

    public static string TF(string key, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(key), args);

    public static IReadOnlyDictionary<string, string> Table(string language)
    {
        lock (Gate)
        {
            if (Tables.TryGetValue(language, out var table)) return table;
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var assembly = typeof(CloudStrings).Assembly;
            var prefix = $"D1V.Workbench.Strings.{language}.Cloud";
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                foreach (var data in XDocument.Load(stream).Root?.Elements("data") ?? [])
                    if (data.Attribute("name")?.Value is { } key) result[key] = data.Element("value")?.Value ?? "";
            }
            Tables[language] = result;
            return result;
        }
    }
}
