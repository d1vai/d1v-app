using D1V.Core.Android;

namespace D1V.Core.Tests;

public sealed class AndroidFixtureTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("d1v-android-fixture").FullName;
    private readonly FakeRepository _repository = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void WriteCatalogs()
    {
        foreach (var (path, data) in _repository.Files.Where(f => f.Key.EndsWith(".xml", StringComparison.Ordinal)))
            File.WriteAllBytes(Path.Combine(_folder, Path.GetFileName(path)), data);
    }

    private async Task<AndroidInstaller> Prepared(AndroidFixture fixture)
    {
        var installer = new AndroidInstaller(() => fixture.InstallTarget(null), fixture.CreateHandler(), _ => long.MaxValue);
        installer.Prepare();
        await installer.Task;
        return installer;
    }

    [Fact]
    public async Task OffersTheLicenseFromTheFolderAndWritesNothingBeforeItIsAccepted()
    {
        WriteCatalogs();
        var installer = await Prepared(new AndroidFixture(_folder));
        Assert.Equal(AndroidInstallStep.Ready, installer.Phase.Step);
        Assert.Single(installer.Phase.Plan!.Licenses);
        installer.Cancel();
        Assert.False(Directory.Exists(Path.Combine(_folder, "sdk")));
    }

    [Fact]
    public async Task AMissingCatalogIsOffline() =>
        Assert.Equal(AndroidInstallError.Offline, (await Prepared(new AndroidFixture(_folder))).Phase.Failure!.Error);

    [Fact]
    public async Task ServesNothingButTheCatalogs()
    {
        WriteCatalogs();
        File.WriteAllText(Path.Combine(_folder, "platform-tools.zip"), "x");
        using var http = new HttpClient(new AndroidFixture(_folder).CreateHandler());
        using var response = await http.GetAsync("https://dl.google.com/android/repository/platform-tools.zip");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void IsActiveOnlyWhileTheFolderExists() => Assert.False(new AndroidFixture(Path.Combine(_folder, "none")).IsActive);
}
