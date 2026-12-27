using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace D1V.Core.Android;

/// <param name="Path">The SDK's name for it, <c>;</c> separated; also where it goes below the SDK root.</param>
/// <param name="Sha1">The checksum Google publishes in its catalog.</param>
public sealed record AndroidPackage(AndroidComponent Component, string Path, string Name, Uri Url, long Size, string Sha1, string License);

public sealed record AndroidLicense(string Id, string Text);

/// <summary>
/// The parts of one of Google's repository2/sys-img2 files that an install needs: stable packages
/// with an archive for 64-bit Windows.
/// </summary>
public sealed partial class AndroidCatalog
{
    private sealed record Archive(string Url, string Sha1, long Size, string? System, string? Arch);

    private sealed record Entry(string Path, string Name, string License, bool Usable, IReadOnlyList<int> Revision, IReadOnlyList<Archive> Archives);

    private readonly Uri _base;
    private readonly Dictionary<string, string> _licenses = new(StringComparer.Ordinal);
    private readonly List<Entry> _packages = [];

    private AndroidCatalog(Uri basis) => _base = basis;

    public static AndroidCatalog? Parse(Stream data, Uri basis)
    {
        XElement root;
        try
        {
            using var reader = XmlReader.Create(data, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            root = XDocument.Load(reader).Root!;
        }
        catch (XmlException) { return null; }
        var catalog = new AndroidCatalog(basis);
        foreach (var license in Children(root, "license"))
            if (license.Attribute("id")?.Value is { } id) catalog._licenses[id] = license.Value.Trim();
        foreach (var package in Children(root, "remotePackage"))
        {
            var codename = Child(Child(package, "type-details"), "codename")?.Value.Trim();
            var obsolete = package.Attribute("obsolete")?.Value == "true" || Child(package, "obsolete") is not null;
            var channel = Child(package, "channelRef")?.Attribute("ref")?.Value ?? "channel-0";
            var revision = Child(package, "revision");
            var archives = new List<Archive>();
            foreach (var archive in Children(Child(package, "archives"), "archive"))
            {
                // Only `complete`: patches have a size and address of their own.
                var complete = Child(archive, "complete");
                var checksum = Child(complete, "checksum");
                if (checksum?.Attribute("type")?.Value is not (null or "sha1")) continue;
                long.TryParse(Child(complete, "size")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size);
                archives.Add(new(Child(complete, "url")?.Value.Trim() ?? "", checksum.Value.Trim(), size,
                    Child(archive, "host-os")?.Value.Trim(), Child(archive, "host-arch")?.Value.Trim()));
            }
            catalog._packages.Add(new(package.Attribute("path")?.Value ?? "", Child(package, "display-name")?.Value.Trim() ?? "",
                Child(package, "uses-license")?.Attribute("ref")?.Value ?? "",
                channel == "channel-0" && !obsolete && string.IsNullOrEmpty(codename),
                new[] { "major", "minor", "micro" }.Select(p => int.TryParse(Child(revision, p)?.Value, out var n) ? n : 0).ToArray(), archives));
        }
        return catalog._packages.Count == 0 ? null : catalog;
    }

    public AndroidLicense? License(string id) => SafeName(id) && _licenses.TryGetValue(id, out var text) && text.Length > 0 ? new(id, text) : null;

    public AndroidPackage? Tool(AndroidComponent component, string path) =>
        Newest(component, _packages.Where(p => p.Path == path).Select(p => (p, 0)));

    /// <summary>The newest Google APIs image of a released, whole-numbered Android.</summary>
    public AndroidPackage? NewestImage() => Newest(AndroidComponent.SystemImage, _packages.SelectMany(package =>
    {
        var match = ImagePath().Match(package.Path);
        return match.Success && int.TryParse(match.Groups[1].Value, out var level) ? new[] { (package, level) } : [];
    }));

    private AndroidPackage? Newest(AndroidComponent component, IEnumerable<(Entry Entry, int Rank)> found)
    {
        var best = found
            .Where(f => f.Entry.Usable)
            .Select(f => (f.Entry, f.Rank, Archive: f.Entry.Archives.FirstOrDefault(a => (a.System ?? "windows") == "windows" && (a.Arch ?? "x64") == "x64")))
            .Where(f => f.Archive is not null)
            .OrderBy(f => f.Rank).ThenBy(f => f.Entry.Revision[0]).ThenBy(f => f.Entry.Revision[1]).ThenBy(f => f.Entry.Revision[2])
            .LastOrDefault();
        if (best.Archive is not { } archive || archive.Size <= 0 || archive.Sha1.Length != 40 || !archive.Sha1.All(char.IsAsciiHexDigit)) return null;
        var path = best.Entry.Path;
        if (!path.Split(';').All(SafeName) || !Uri.TryCreate(_base, archive.Url, out var url)
            || !url.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal)) return null;
        return new(component, path, best.Entry.Name, url, archive.Size, archive.Sha1, best.Entry.License);
    }

    /// <summary>A name that is safe as one folder or file.</summary>
    internal static bool SafeName(string name) => Name().IsMatch(name) && !name.StartsWith('.') && !name.EndsWith('.');

    [GeneratedRegex("^[A-Za-z0-9._-]+\\z")]
    private static partial Regex Name();

    [GeneratedRegex("^system-images;android-([0-9]+);google_apis;x86_64\\z")]
    private static partial Regex ImagePath();

    private static IEnumerable<XElement> Children(XElement? parent, string name) =>
        parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    private static XElement? Child(XElement? parent, string name) => Children(parent, name).FirstOrDefault();
}
