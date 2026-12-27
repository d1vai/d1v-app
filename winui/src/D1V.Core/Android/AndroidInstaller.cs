using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace D1V.Core.Android;

public sealed record AndroidInstallPlan(string Root, IReadOnlyList<AndroidPackage> Packages,
    IReadOnlyList<AndroidLicense> Licenses, bool CreatesDevice)
{
    public long DownloadSize => Packages.Sum(p => p.Size);

    /// <summary>Archives and what they unpack to, which together are on disk at the worst moment.</summary>
    public long RequiredSpace => (CreatesDevice ? 2_000_000_000L : 0) + Packages.Sum(p => p.Size + p.Component switch
    {
        AndroidComponent.PlatformTools => 100_000_000L,
        AndroidComponent.Emulator => 1_500_000_000L,
        AndroidComponent.SystemImage => 6_000_000_000L,
        _ => 0L,
    });
}

public enum AndroidInstallError { Offline, Catalog, Space, Checksum, Unpack, Writing }

public sealed class AndroidInstallException(AndroidInstallError error, long needed = 0, long available = 0) : Exception(error.ToString())
{
    public AndroidInstallError Error { get; } = error;
    public long Needed { get; } = needed;
    public long Available { get; } = available;
}

public enum AndroidInstallStep { Idle, Preparing, Ready, Downloading, Unpacking, CreatingDevice, Failed, Done }

/// <summary>Where the install is. <see cref="Received"/> and <see cref="Total"/> are over the whole plan.</summary>
public sealed record AndroidInstallPhase(AndroidInstallStep Step, AndroidInstallPlan? Plan = null, AndroidComponent? Component = null,
    long Received = 0, long Total = 0, AndroidInstallException? Failure = null)
{
    public bool Busy => Step is AndroidInstallStep.Preparing or AndroidInstallStep.Ready or AndroidInstallStep.Downloading
        or AndroidInstallStep.Unpacking or AndroidInstallStep.CreatingDevice;
}

/// <summary>
/// Installs what the PC lacks to show an Android device, straight from Google's repository over
/// HTTPS, so that neither Java nor sdkmanager is needed (AndroidInstaller.swift). Nothing is
/// downloaded until <see cref="Install"/> is given the ids of the licences the user accepted.
/// <see cref="Changed"/> is raised on any thread.
/// </summary>
public sealed class AndroidInstaller
{
    public static readonly Uri RepositoryCatalog = new("https://dl.google.com/android/repository/repository2-3.xml");
    public static readonly Uri ImageCatalog = new("https://dl.google.com/android/repository/sys-img/google_apis/sys-img2-3.xml");

    private readonly Func<AndroidSdk> _sdk;
    private readonly HttpClient _http;
    private readonly Func<string, long?> _space;
    private readonly object _gate = new();
    private AndroidInstallPhase _phase = new(AndroidInstallStep.Idle);
    private CancellationTokenSource? _cancel;
    private Task _task = Task.CompletedTask;
    private int _run;

    /// <param name="sdk">The SDK to complete: the one found, or where a new one goes.</param>
    /// <param name="handler">Tests answer for Google; it must not follow redirects itself.</param>
    public AndroidInstaller(Func<AndroidSdk> sdk, HttpMessageHandler? handler = null, Func<string, long?>? availableSpace = null)
    {
        _sdk = sdk;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _space = availableSpace ?? AvailableSpace;
    }

    public AndroidInstallPhase Phase { get { lock (_gate) return _phase; } }

    /// <summary>The last run, also after it was cancelled.</summary>
    public Task Task { get { lock (_gate) return _task; } }

    public event Action? Changed;

    /// <summary>Looks up what is missing and what it takes; downloads the catalogs only.</summary>
    public void Prepare()
    {
        lock (_gate)
        {
            if (_phase.Busy && _phase.Step != AndroidInstallStep.Ready) return;
            Start(new(AndroidInstallStep.Preparing), async (_, cancellation) =>
            {
                var plan = await PlanAsync(_sdk(), cancellation).ConfigureAwait(false);
                return plan.Packages.Count == 0 && !plan.CreatesDevice
                    ? new(AndroidInstallStep.Done) : new(AndroidInstallStep.Ready, plan);
            });
        }
        Changed?.Invoke();
    }

    /// <summary>Installs the prepared plan; does nothing unless every one of its licences was accepted.</summary>
    public void Install(IReadOnlyCollection<string> acceptedLicenses)
    {
        lock (_gate)
        {
            if (_phase is not { Step: AndroidInstallStep.Ready, Plan: { } plan }) return;
            if (!plan.Licenses.All(l => acceptedLicenses.Contains(l.Id))) return;
            var first = plan.Packages.Count > 0
                ? new AndroidInstallPhase(AndroidInstallStep.Downloading, Component: plan.Packages[0].Component, Total: plan.DownloadSize)
                : new(AndroidInstallStep.CreatingDevice);
            Start(first, async (run, cancellation) =>
            {
                await RunAsync(plan, run, cancellation).ConfigureAwait(false);
                return new(AndroidInstallStep.Done);
            });
        }
        Changed?.Invoke();
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _run++;
            _cancel?.Cancel();
            _phase = new(AndroidInstallStep.Idle);
        }
        Changed?.Invoke();
    }

    /// <summary>Only with the lock held. A run waits for the one before it to let go of the files.</summary>
    private void Start(AndroidInstallPhase first, Func<int, CancellationToken, Task<AndroidInstallPhase>> work)
    {
        var run = ++_run;
        _cancel?.Cancel();
        var cancel = _cancel = new CancellationTokenSource();
        var previous = _task;
        _phase = first;
        _task = System.Threading.Tasks.Task.Run(async () =>
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            AndroidInstallPhase result;
            try
            {
                cancel.Token.ThrowIfCancellationRequested();
                result = await work(run, cancel.Token).ConfigureAwait(false);
            }
            catch (AndroidInstallException e) { result = new(AndroidInstallStep.Failed, Failure: e); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                result = new(AndroidInstallStep.Failed, Failure: new(AndroidInstallError.Writing));
            }
            Report(run, result);
        });
    }

    private void Report(int run, AndroidInstallPhase phase)
    {
        lock (_gate)
        {
            if (run != _run) return;
            _phase = phase;
        }
        Changed?.Invoke();
    }

    public static long? AvailableSpace(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Only Google's own repository, over HTTPS.</summary>
    internal static bool Allows(Uri url) => url is { IsAbsoluteUri: true, Scheme: "https", Port: 443, UserInfo: "" }
        && url.Host == "dl.google.com" && url.AbsolutePath.StartsWith("/android/repository/", StringComparison.Ordinal);

    /// <summary>A GET that follows redirects only to places <see cref="Allows"/> permits.</summary>
    private async Task<HttpResponseMessage> GetAsync(Uri url, long from, CancellationToken cancellation)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            if (!Allows(url)) throw new AndroidInstallException(AndroidInstallError.Catalog);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } next) return response;
            response.Dispose();
            url = new Uri(url, next);
        }
        throw new AndroidInstallException(AndroidInstallError.Catalog);
    }

    internal async Task<AndroidInstallPlan> PlanAsync(AndroidSdk sdk, CancellationToken cancellation)
    {
        var missing = sdk.Missing();
        var packages = new List<AndroidPackage>();
        var licenses = new List<AndroidLicense>();
        void Add(AndroidPackage? package, AndroidCatalog catalog)
        {
            if (package is null || catalog.License(package.License) is not { } license || !Allows(package.Url))
                throw new AndroidInstallException(AndroidInstallError.Catalog);
            packages.Add(package);
            if (licenses.All(l => l.Id != license.Id)) licenses.Add(license);
        }
        if (missing.Contains(AndroidComponent.PlatformTools) || missing.Contains(AndroidComponent.Emulator))
        {
            var catalog = await CatalogAsync(RepositoryCatalog, cancellation).ConfigureAwait(false);
            if (missing.Contains(AndroidComponent.PlatformTools)) Add(catalog.Tool(AndroidComponent.PlatformTools, "platform-tools"), catalog);
            if (missing.Contains(AndroidComponent.Emulator)) Add(catalog.Tool(AndroidComponent.Emulator, "emulator"), catalog);
        }
        if (missing.Contains(AndroidComponent.SystemImage))
        {
            var catalog = await CatalogAsync(ImageCatalog, cancellation).ConfigureAwait(false);
            Add(catalog.NewestImage(), catalog);
        }
        return new(sdk.Root, packages, licenses, missing.Contains(AndroidComponent.Device));
    }

    private async Task<AndroidCatalog> CatalogAsync(Uri url, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var response = await GetAsync(url, 0, limit.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) throw new AndroidInstallException(AndroidInstallError.Catalog);
            await response.Content.LoadIntoBufferAsync(32 << 20).WaitAsync(limit.Token).ConfigureAwait(false);
            await using var data = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            return AndroidCatalog.Parse(data, url) ?? throw new AndroidInstallException(AndroidInstallError.Catalog);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            throw new AndroidInstallException(AndroidInstallError.Offline);
        }
    }

    private async Task RunAsync(AndroidInstallPlan plan, int run, CancellationToken cancellation)
    {
        var downloads = Path.Combine(plan.Root, ".d1v-downloads");
        string Part(AndroidPackage package) => Path.Combine(downloads, Path.GetFileName(package.Url.AbsolutePath) + ".part");
        var kept = plan.Packages.Sum(p => File.Exists(Part(p)) ? Math.Min(new FileInfo(Part(p)).Length, p.Size) : 0);
        var needed = Math.Max(0, plan.RequiredSpace - kept);
        if (_space(plan.Root) is { } available && available < needed)
            throw new AndroidInstallException(AndroidInstallError.Space, needed, available);
        Directory.CreateDirectory(downloads);
        // Left by an app that closed while unpacking.
        foreach (var left in Directory.GetDirectories(downloads, "unpack-*")) TryDelete(left);
        AcceptLicenses(plan.Licenses, plan.Root);

        long before = 0;
        foreach (var package in plan.Packages)
        {
            cancellation.ThrowIfCancellationRequested();
            var archive = Part(package);
            var done = before;
            var total = plan.DownloadSize;
            void Progress(long received) => Report(run, new(AndroidInstallStep.Downloading, Component: package.Component, Received: done + received, Total: total));
            Progress(0);
            await DownloadAsync(package, archive, Progress, cancellation).ConfigureAwait(false);
            before += package.Size;
            Report(run, new(AndroidInstallStep.Unpacking, Component: package.Component));
            Unpack(package, archive, plan.Root, downloads, cancellation);
        }

        cancellation.ThrowIfCancellationRequested();
        var sdk = _sdk() with { Root = plan.Root };
        if (!sdk.Missing().Contains(AndroidComponent.Device)) return;
        Report(run, new(AndroidInstallStep.CreatingDevice));
        sdk.CreateDevice();
    }

    /// <summary>
    /// One archive, streamed to disk. What is on disk already is kept and asked for no more; the
    /// whole file is then checked against the published size and checksum.
    /// </summary>
    internal async Task DownloadAsync(AndroidPackage package, string file, Action<long> progress, CancellationToken cancellation)
    {
        await using var output = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 20);
        if (output.Length > package.Size) output.SetLength(0);
        output.Seek(0, SeekOrigin.End);
        var received = output.Length;
        if (received < package.Size)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                using var response = await GetAsync(package.Url, received, idle.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    // The server sends it all, whatever Range asked for.
                    output.SetLength(0);
                    received = 0;
                }
                else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != received)
                {
                    if (response.StatusCode is not (HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable))
                        throw new AndroidInstallException(AndroidInstallError.Catalog);
                    output.SetLength(0);
                    throw new AndroidInstallException(AndroidInstallError.Checksum);
                }
                await using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                var buffer = new byte[1 << 16];
                var reported = Environment.TickCount64;
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    var count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (received + count > package.Size)
                    {
                        output.SetLength(0);
                        throw new AndroidInstallException(AndroidInstallError.Checksum);
                    }
                    try { await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false); }
                    catch (IOException) { throw new AndroidInstallException(AndroidInstallError.Writing); }
                    received += count;
                    if (Environment.TickCount64 - reported < 200 && received != package.Size) continue;
                    reported = Environment.TickCount64;
                    progress(received);
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
            {
                throw new AndroidInstallException(AndroidInstallError.Offline);
            }
        }
        // Short: the connection ended early, and what arrived is kept for the next try.
        if (received < package.Size) throw new AndroidInstallException(AndroidInstallError.Offline);
        output.Position = 0;
        var hash = Convert.ToHexString(await SHA1.HashDataAsync(output, cancellation).ConfigureAwait(false));
        if (hash.Equals(package.Sha1, StringComparison.OrdinalIgnoreCase)) return;
        output.SetLength(0);
        throw new AndroidInstallException(AndroidInstallError.Checksum);
    }

    private static bool IsComplete(string folder, AndroidComponent component) => component switch
    {
        AndroidComponent.PlatformTools => File.Exists(Path.Combine(folder, "adb.exe")),
        AndroidComponent.Emulator => File.Exists(Path.Combine(folder, "emulator.exe")),
        AndroidComponent.SystemImage => File.Exists(Path.Combine(folder, "system.img")),
        _ => false,
    };

    private static void Unpack(AndroidPackage package, string archive, string root, string downloads, CancellationToken cancellation)
    {
        var parts = package.Path.Split(';');
        if (!parts.All(AndroidCatalog.SafeName)) throw new AndroidInstallException(AndroidInstallError.Unpack);
        var destination = Path.Combine([root, .. parts]);
        var temporary = Path.Combine(downloads, "unpack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            SafeZip.Extract(archive, temporary, cancellation);
            // The image's zip is named after its ABI, the others after the folder they become.
            var top = Path.Combine(temporary, parts[^1]);
            if (!IsComplete(top, package.Component)) throw new AndroidInstallException(AndroidInstallError.Unpack);
            if (!IsComplete(destination, package.Component))
            {
                if (Directory.Exists(destination))
                    Directory.Move(destination, Path.Combine(downloads, $"replaced-{string.Join('-', parts)}-{DateTime.UtcNow.Ticks}"));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Directory.Move(top, destination);
            }
            File.Delete(archive);
        }
        catch (InvalidDataException) { throw new AndroidInstallException(AndroidInstallError.Unpack); }
        finally { TryDelete(temporary); }
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>sdkmanager hashes the text reflowed: runs of blanks are one space and the lines of a paragraph are joined.</summary>
    internal static string LicenseHash(string text)
    {
        var normalised = Regex.Replace(Regex.Replace(text.Replace("\r\n", "\n").Trim(), "[ \t]+", " "), "(?<=\\S)[ \t]*\n[ \t]*(?=\\S)", " ");
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(normalised)));
    }

    /// <summary>Records, as sdkmanager does, what the user accepted.</summary>
    private static void AcceptLicenses(IReadOnlyList<AndroidLicense> licenses, string root)
    {
        if (licenses.Count == 0) return;
        var folder = Directory.CreateDirectory(Path.Combine(root, "licenses")).FullName;
        foreach (var license in licenses)
        {
            var file = Path.Combine(folder, license.Id);
            var hash = LicenseHash(license.Text);
            var existing = File.Exists(file) ? File.ReadAllText(file) : "";
            if (!existing.Contains(hash, StringComparison.Ordinal)) File.WriteAllText(file, existing + "\n" + hash);
        }
    }
}

/// <summary>Unpacks a zip without letting any entry leave the folder (zip slip), link elsewhere or grow without bound.</summary>
internal static class SafeZip
{
    private const long Limit = 30L << 30;

    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static void Extract(string archive, string destination, CancellationToken cancellation)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(archive);
        var buffer = new byte[1 << 16];
        long written = 0;
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var segments = name.TrimEnd('/').Split('/');
            // A symbolic link could point anywhere.
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || !segments.All(IsSafe))
                throw new InvalidDataException("Unsafe entry in the archive.");
            var target = Path.GetFullPath(Path.Combine([root, .. segments]));
            if (!target.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("Unsafe entry in the archive.");
            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew);
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                if ((written += count) > Limit) throw new InvalidDataException("The archive is too large.");
                output.Write(buffer, 0, count);
            }
        }
    }

    /// <summary>One path segment that Windows takes literally: it drops trailing dots and spaces, and reads ':' as a stream.</summary>
    private static bool IsSafe(string segment) => segment.Length > 0 && !segment.EndsWith('.') && !segment.EndsWith(' ')
        && segment.All(c => c >= ' ' && c is not (':' or '<' or '>' or '"' or '|' or '?' or '*'))
        && !Devices.Contains(segment.Split('.')[0].TrimEnd());
}
