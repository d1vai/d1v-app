using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using D1V.Core.Android;
using D1V.Core.Workbench;

namespace D1V.Core.Tests;

/// <summary>A temporary PC folder with an Android SDK and devices built by hand.</summary>
internal sealed class FakeSdk : IDisposable
{
    public string Folder { get; } = Directory.CreateTempSubdirectory("d1v-android-").FullName;
    public string Root => Path.Combine(Folder, "sdk");
    public string Devices => Path.Combine(Folder, "avd");
    public AndroidSdk Sdk => new(Root, Devices);

    public string Write(string relative, string text = "x")
    {
        var path = Path.Combine(Folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void Tools()
    {
        Write("sdk/platform-tools/adb.exe");
        Write("sdk/emulator/emulator.exe");
    }

    public void Image(string version = "android-35", string kind = "google_apis") => Write($"sdk/system-images/{version}/{kind}/x86_64/system.img");

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); }
        catch (IOException) { }
    }
}

/// <summary>Answers requests from a function, and remembers them.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<byte[]> Bodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add(request);
            Bodies.Add(body);
        }
        return answer(request);
    }

    public static HttpResponseMessage Bytes(byte[] data, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new ByteArrayContent(data) };
}

/// <summary>Google's repository, made of zips and catalogs built in memory.</summary>
internal sealed class FakeRepository
{
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }
    public FakeHttp Handler { get; }

    public const string License = "Terms and Conditions\n\nYou agree   to\nthese terms.";

    public FakeRepository()
    {
        Handler = new FakeHttp(request => Override?.Invoke(request) ?? Serve(request));
        var tools = Zip(("platform-tools/adb.exe", "adb"));
        var emulator = Zip(("emulator/emulator.exe", "emulator"), ("emulator/lib/a.dll", "a"));
        var image = Zip(("x86_64/system.img", "system"));
        Files["/android/repository/platform-tools.zip"] = tools;
        Files["/android/repository/emulator.zip"] = emulator;
        Files["/android/repository/sys-img/google_apis/x86_64.zip"] = image;
        Files["/android/repository/repository2-3.xml"] = Catalog(
            Package("platform-tools", 35, "platform-tools.zip", tools, "windows"),
            Package("emulator", 36, "emulator.zip", emulator, "windows"));
        Files["/android/repository/sys-img/google_apis/sys-img2-3.xml"] = Catalog(
            Package("system-images;android-35;google_apis;x86_64", 9, "x86_64.zip", image, null));
    }

    private HttpResponseMessage Serve(HttpRequestMessage request)
    {
        if (!Files.TryGetValue(request.RequestUri!.AbsolutePath, out var data)) return new(HttpStatusCode.NotFound);
        if (request.Headers.Range?.Ranges.First().From is not { } from) return FakeHttp.Bytes(data);
        var response = FakeHttp.Bytes(data[(int)from..], HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange = new(from, data.Length - 1, data.Length);
        return response;
    }

    public static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        return data.ToArray();
    }

    public static string Package(string path, int major, string url, byte[] file, string? host, string channel = "channel-0", string codename = "", string? sha1 = null) => $"""
        <remotePackage path="{path}">
          <type-details><codename>{codename}</codename></type-details>
          <revision><major>{major}</major></revision>
          <display-name>{path}</display-name>
          <uses-license ref="android-sdk-license"/>
          <channelRef ref="{channel}"/>
          <archives><archive>
            <complete><size>{file.Length}</size><checksum type="sha1">{sha1 ?? Convert.ToHexStringLower(SHA1.HashData(file))}</checksum><url>{url}</url></complete>
            {(host is null ? "" : $"<host-os>{host}</host-os>")}
          </archive></archives>
        </remotePackage>
        """;

    public static byte[] Catalog(params string[] packages) => Encoding.UTF8.GetBytes(
        $"""<sdk:sdk-repository xmlns:sdk="http://schemas.android.com/sdk/android/repo/repository2/03"><license id="android-sdk-license" type="text">{License}</license>{string.Concat(packages)}</sdk:sdk-repository>""");
}

internal sealed class MemorySettings : ISettingsStore
{
    public Dictionary<string, string> Values { get; } = [];
    public string? Get(string key) => Values.GetValueOrDefault(key);
    public void Set(string key, string? value)
    {
        if (value is null) Values.Remove(key);
        else Values[key] = value;
    }
}
