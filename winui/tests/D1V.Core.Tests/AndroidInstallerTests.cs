using System.Net;
using D1V.Core.Android;

namespace D1V.Core.Tests;

public sealed class AndroidInstallerTests : IDisposable
{
    private readonly FakeSdk _sdk = new();
    private readonly FakeRepository _repository = new();

    public void Dispose() => _sdk.Dispose();

    private AndroidInstaller Installer(long space = long.MaxValue) => new(() => _sdk.Sdk, _repository.Handler, _ => space);

    private static async Task<AndroidInstallPhase> Prepared(AndroidInstaller installer)
    {
        installer.Prepare();
        await installer.Task;
        return installer.Phase;
    }

    private static async Task<AndroidInstallPhase> Installed(AndroidInstaller installer)
    {
        var plan = (await Prepared(installer)).Plan!;
        installer.Install(plan.Licenses.Select(l => l.Id).ToArray());
        await installer.Task;
        return installer.Phase;
    }

    [Fact]
    public async Task InstallsEverythingFromGoogleAndCreatesADevice()
    {
        var installer = Installer();
        var ready = await Prepared(installer);
        Assert.Equal(AndroidInstallStep.Ready, ready.Step);
        Assert.Equal(3, ready.Plan!.Packages.Count);
        Assert.Equal("android-sdk-license", Assert.Single(ready.Plan.Licenses).Id);
        var done = await Installed(installer);
        Assert.Equal(AndroidInstallStep.Done, done.Step);
        Assert.Empty(_sdk.Sdk.Missing());
        Assert.Contains(AndroidInstaller.LicenseHash(FakeRepository.License), File.ReadAllText(Path.Combine(_sdk.Root, "licenses", "android-sdk-license")));
        Assert.All(_repository.Handler.Requests, r => Assert.Equal(("https", "dl.google.com"), (r.RequestUri!.Scheme, r.RequestUri.Host)));
    }

    [Fact]
    public async Task NothingIsDownloadedOrRecordedWithoutAcceptingTheLicense()
    {
        var installer = Installer();
        await Prepared(installer);
        var requests = _repository.Handler.Requests.Count;
        installer.Install([]);
        installer.Install(["some-other-license"]);
        await installer.Task;
        Assert.Equal(AndroidInstallStep.Ready, installer.Phase.Step);
        Assert.Equal(requests, _repository.Handler.Requests.Count);
        Assert.False(Directory.Exists(_sdk.Root));
        installer.Cancel();
        Assert.Equal(AndroidInstallStep.Idle, installer.Phase.Step);
    }

    [Fact]
    public async Task ADownloadWithTheWrongChecksumIsRemovedAndNotUnpacked()
    {
        var bad = _repository.Files["/android/repository/platform-tools.zip"].ToArray();
        bad[^1] ^= 1;
        _repository.Files["/android/repository/platform-tools.zip"] = bad;
        var failed = await Installed(Installer());
        Assert.Equal(AndroidInstallError.Checksum, failed.Failure!.Error);
        Assert.False(File.Exists(_sdk.Sdk.Adb));
        Assert.Equal(0, new FileInfo(Path.Combine(_sdk.Root, ".d1v-downloads", "platform-tools.zip.part")).Length);
    }

    [Fact]
    public async Task APartialDownloadIsResumed()
    {
        var whole = _repository.Files["/android/repository/platform-tools.zip"];
        var part = Path.Combine(_sdk.Root, ".d1v-downloads", "platform-tools.zip.part");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllBytes(part, whole[..10]);
        Assert.Equal(AndroidInstallStep.Done, (await Installed(Installer())).Step);
        var request = _repository.Handler.Requests.Single(r => r.RequestUri!.AbsolutePath.EndsWith("platform-tools.zip"));
        Assert.Equal(10, request.Headers.Range!.Ranges.Single().From);
    }

    [Theory]
    [InlineData("http://dl.google.com/android/repository/platform-tools.zip")]
    [InlineData("https://dl.google.com.evil.test/android/repository/platform-tools.zip")]
    [InlineData("https://dl.google.com:444/android/repository/platform-tools.zip")]
    [InlineData("https://user@dl.google.com/android/repository/platform-tools.zip")]
    [InlineData("https://dl.google.com/other/platform-tools.zip")]
    public async Task OnlyGooglesRepositoryOverHttpsIsAsked(string url)
    {
        Assert.False(AndroidInstaller.Allows(new Uri(url)));
        _repository.Override = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("platform-tools.zip")) return null;
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri(url);
            return redirect;
        };
        var failed = await Installed(Installer());
        Assert.Equal(AndroidInstallError.Catalog, failed.Failure!.Error);
        Assert.DoesNotContain(_repository.Handler.Requests, r => r.RequestUri!.ToString() == new Uri(url).ToString());
    }

    [Fact]
    public async Task ReportsNoConnectionAndNoSpace()
    {
        var space = await Installed(Installer(space: 1000));
        Assert.Equal((AndroidInstallError.Space, 1000L), (space.Failure!.Error, space.Failure.Available));
        _repository.Override = _ => throw new HttpRequestException("offline");
        Assert.Equal(AndroidInstallError.Offline, (await Prepared(Installer())).Failure!.Error);
    }

    [Fact]
    public void CatalogTakesTheNewestStableWindowsPackageAndRejectsUnsafeNames()
    {
        var file = new byte[] { 1 };
        var basis = AndroidInstaller.ImageCatalog;
        var xml = FakeRepository.Catalog(
            FakeRepository.Package("emulator", 36, "stable.zip", file, "windows"),
            FakeRepository.Package("emulator", 37, "mac.zip", file, "macosx"),
            FakeRepository.Package("emulator", 38, "beta.zip", file, "windows", channel: "channel-1"),
            FakeRepository.Package("system-images;android-34;google_apis;x86_64", 1, "34.zip", file, null),
            FakeRepository.Package("system-images;android-35;google_apis;x86_64", 1, "35.zip", file, null),
            FakeRepository.Package("system-images;android-36;google_apis;x86_64", 1, "36.zip", file, null, codename: "Baklava"),
            FakeRepository.Package("system-images;android-37;google_apis;arm64-v8a", 1, "37.zip", file, null),
            FakeRepository.Package("..;evil", 1, "evil.zip", file, null),
            FakeRepository.Package("platform-tools", 1, "tools.zip", file, "windows", sha1: "nonsense"));
        var catalog = AndroidCatalog.Parse(new MemoryStream(xml), basis)!;
        Assert.EndsWith("/stable.zip", catalog.Tool(AndroidComponent.Emulator, "emulator")!.Url.AbsolutePath);
        Assert.EndsWith("/35.zip", catalog.NewestImage()!.Url.AbsolutePath);
        Assert.Null(catalog.Tool(AndroidComponent.PlatformTools, "platform-tools"));
        Assert.Null(catalog.Tool(AndroidComponent.PlatformTools, "..;evil"));
        Assert.Null(AndroidCatalog.Parse(new MemoryStream("<!DOCTYPE a [<!ENTITY b \"c\">]><a/>"u8.ToArray()), basis));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("a\\..\\..\\evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("a/.. /evil.txt")]
    [InlineData("a/file.txt:stream")]
    [InlineData("a/NUL.txt")]
    public void UnpackingRefusesEntriesThatCouldLeaveTheFolder(string name)
    {
        var archive = Path.Combine(_sdk.Folder, "bad.zip");
        File.WriteAllBytes(archive, FakeRepository.Zip((name, "x")));
        var destination = Directory.CreateDirectory(Path.Combine(_sdk.Folder, "out", "in")).FullName;
        Assert.Throws<InvalidDataException>(() => SafeZip.Extract(archive, destination, default));
        Assert.Empty(Directory.GetFiles(Path.Combine(_sdk.Folder, "out"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void UnpackingRefusesSymbolicLinks()
    {
        var archive = Path.Combine(_sdk.Folder, "link.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
            zip.CreateEntry("link").ExternalAttributes = unchecked((int)0xA1FF0000);
        Assert.Throws<InvalidDataException>(() => SafeZip.Extract(archive, Path.Combine(_sdk.Folder, "out"), default));
    }

    [Fact]
    public void LicenseHashIgnoresReflowing() =>
        Assert.Equal(AndroidInstaller.LicenseHash("You agree to\nthese terms.\n\nEnd"), AndroidInstaller.LicenseHash("  You agree   to these terms.\r\n\r\nEnd \n"));
}
