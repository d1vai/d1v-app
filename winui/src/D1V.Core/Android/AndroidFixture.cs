using System.Net;

namespace D1V.Core.Android;

/// <summary>
/// Test seam (<c>D1V_TEST_ANDROID</c>, isolated test instances only): a PC that could run the emulator
/// but has no SDK, with Google's two catalogs answered from files in <c>folder</c>. It replaces the
/// transport only; the installer's rule (nothing but https://dl.google.com) still applies, nothing but
/// the catalogs is served, no SDK outside <c>folder</c> is looked at and no emulator is started.
/// </summary>
public sealed class AndroidFixture(string folder) : IAndroidHost
{
    /// <summary>While the folder does not exist, the app looks at the real PC.</summary>
    public bool IsActive => Directory.Exists(folder);

    private AndroidSdk Sdk => new(Path.Combine(folder, "sdk"), Path.Combine(folder, "devices"));

    public bool Supported => true;
    public AndroidSdk? Locate(string? chosenFolder) => AndroidSdk.Locate([Sdk.Root], Sdk.DevicesFolder);
    public AndroidSdk InstallTarget(string? chosenFolder) => Sdk;
    public IReadOnlyList<AndroidEmulator> Running() => [];
    public Task<bool> AcceleratedAsync(AndroidSdk sdk) => Task.FromResult(false);
    public Func<bool> Start(string name, AndroidSdk sdk, bool softwareGraphics) => throw new InvalidOperationException("No emulator in tests.");
    public Task StopAsync(AndroidSdk sdk, AndroidEmulator device) => Task.CompletedTask;
    public IAndroidConnection Connect(AndroidEmulator device) => throw new InvalidOperationException("No emulator in tests.");

    public HttpMessageHandler CreateHandler() => new Catalogs(folder);

    /// <summary>A catalog whose file is missing cannot be reached; everything else is not found.</summary>
    private sealed class Catalogs(string folder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri;
            if (url != AndroidInstaller.RepositoryCatalog && url != AndroidInstaller.ImageCatalog)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            var file = Path.Combine(folder, Path.GetFileName(url.AbsolutePath));
            if (!File.Exists(file)) throw new HttpRequestException("Offline (test).");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(await File.ReadAllBytesAsync(file, cancellationToken)) };
        }
    }
}
