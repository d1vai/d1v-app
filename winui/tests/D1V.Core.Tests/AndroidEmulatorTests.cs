using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using D1V.Core.Android;

namespace D1V.Core.Tests;

public sealed class AndroidEmulatorTests
{
    private static readonly AndroidEmulator Device = new("Phone", "emulator-5554", 8554, "secret", 1080, 2400);

    private static byte[] Image(int width, int height, int rotation, byte[] rgba)
    {
        var message = new ProtoWriter();
        message.Message(1, format =>
        {
            format.Message(2, turn => turn.Int(1, rotation));
            format.Int(3, width);
            format.Int(4, height);
        });
        message.Bytes(4, rgba);
        return message.ToArray();
    }

    private static byte[] Grpc(params byte[][] messages)
    {
        var data = new MemoryStream();
        foreach (var message in messages)
        {
            var header = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), message.Length);
            data.Write(header);
            data.Write(message);
        }
        return data.ToArray();
    }

    [Fact]
    public void MessagesFollowTheEmulatorsSchema()
    {
        Assert.Equal([0x0a, 0x07, 0x08, 0x05, 0x10, 0x07, 0x20, 0x80, 0x04], EmulatorMessages.Touch(5, 7, true).Body);
        Assert.Equal([0x10, 0x02, 0x22, 0x06, .. "GoBack"u8.ToArray()], EmulatorMessages.Press(AndroidKey.Back).Body);
        Assert.Equal([0x2a, 0x02, (byte)'h', (byte)'i'], Assert.Single(EmulatorMessages.Type("hi")).Body);
        Assert.Equal(["setClipboard", "sendKey"], EmulatorMessages.Type("中文").Select(m => m.Method));
        Assert.True(EmulatorMessages.Booted(new byte[] { 0x18, 0x01 }));
        Assert.False(EmulatorMessages.Booted(new byte[] { 0x0a, 0x7f }));
    }

    [Fact]
    public void FramesBecomeOpaqueBgraAndBadOnesAreDropped()
    {
        var frame = EmulatorMessages.Frame(Image(1, 1, 3, [10, 20, 30, 0]))!;
        Assert.Equal((1, 1, 3), (frame.Width, frame.Height, frame.Rotation));
        Assert.Equal([30, 20, 10, 255], frame.Pixels);
        Assert.Null(EmulatorMessages.Frame(Image(2, 2, 0, [1, 2, 3, 4])));
        Assert.Null(EmulatorMessages.Frame(Image(0, 0, 0, [])));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 1079, 0)]
    [InlineData(2, 1079, 2399)]
    [InlineData(3, 0, 2399)]
    public void TouchesAreTurnedBackToTheUprightScreen(int rotation, int x, int y) =>
        Assert.Equal((x, y), EmulatorMessages.Pixel(0, 0, rotation, 1080, 2400));

    [Fact]
    public async Task CallsGoToLoopbackOverHttp2WithTheTokenInOrder()
    {
        var sent = new SemaphoreSlim(0);
        var handler = new FakeHttp(_ =>
        {
            sent.Release();
            return FakeHttp.Bytes(Grpc([]));
        });
        using var client = new EmulatorClient(Device, handler);
        client.Touch(0.5, 0.5, 0, true);
        client.Send(EmulatorMessages.Press(AndroidKey.Home));
        Assert.True(await sent.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await sent.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["sendTouch", "sendKey"], handler.Requests.Select(r => r.RequestUri!.Segments[^1]));
        var request = handler.Requests[0];
        Assert.Equal(("http", "127.0.0.1", 8554), (request.RequestUri!.Scheme, request.RequestUri.Host, request.RequestUri.Port));
        Assert.Equal(HttpVersion.Version20, request.Version);
        Assert.Equal("Bearer secret", request.Headers.GetValues("authorization").Single());
        Assert.Equal("application/grpc", request.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task StreamsFramesAndReadsTheStatus()
    {
        var handler = new FakeHttp(r => FakeHttp.Bytes(r.RequestUri!.Segments[^1] == "getStatus"
            ? Grpc([0x18, 0x01]) : Grpc(Image(1, 1, 0, [1, 2, 3, 4]), Image(0, 0, 0, []), Image(1, 1, 1, [5, 6, 7, 8]))));
        using var client = new EmulatorClient(Device, handler);
        Assert.True(await client.BootedAsync(default));
        var rotations = new List<int>();
        await foreach (var frame in client.FramesAsync(default)) rotations.Add(frame.Rotation);
        Assert.Equal([0, 1], rotations);
    }

    [Fact]
    public async Task ARefusedCallEndsTheStreamWithoutNamingTheToken()
    {
        var handler = new FakeHttp(_ =>
        {
            var response = FakeHttp.Bytes([]);
            response.Headers.Add("grpc-status", "16");
            return response;
        });
        using var client = new EmulatorClient(Device, handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.BootedAsync(default));
        Assert.DoesNotContain("secret", error.ToString());
        await foreach (var _ in client.FramesAsync(default)) Assert.Fail("No frame expected.");
    }

    private sealed class Connection(AndroidEmulator device) : IAndroidConnection
    {
        public AndroidEmulator Device => device;
        public bool Disposed { get; private set; }
        public Task<bool> BootedAsync(CancellationToken cancellation) => Task.FromResult(true);
        public async IAsyncEnumerable<AndroidFrame> FramesAsync([EnumeratorCancellation] CancellationToken cancellation)
        {
            yield return new(1, 1, 1, [0, 0, 0, 255]);
            await Task.Delay(Timeout.Infinite, cancellation).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        public void Touch(double x, double y, int rotation, bool down) { }
        public void Move(double x, double y, int rotation) { }
        public void Send(params IReadOnlyList<(string Method, byte[] Body)> messages) { }
        public void Dispose() => Disposed = true;
    }

    private sealed class Host(AndroidSdk sdk) : IAndroidHost
    {
        public List<bool> Starts { get; } = [];
        public List<AndroidEmulator> Emulators { get; } = [];
        public bool Accelerated { get; set; } = true;
        public bool Exits { get; set; }
        public bool Supported => true;
        public AndroidSdk? Locate(string? chosenFolder) => sdk;
        public AndroidSdk InstallTarget(string? chosenFolder) => sdk;
        public IReadOnlyList<AndroidEmulator> Running() { lock (Emulators) return Emulators.ToList(); }
        public Task<bool> AcceleratedAsync(AndroidSdk target) => Task.FromResult(Accelerated);
        public Func<bool> Start(string name, AndroidSdk target, bool softwareGraphics)
        {
            Starts.Add(softwareGraphics);
            return () => Exits;
        }
        public Task StopAsync(AndroidSdk target, AndroidEmulator device) => Task.CompletedTask;
        public IAndroidConnection Connect(AndroidEmulator device) => new Connection(device);
    }

    private static FakeSdk WithDevice()
    {
        var sdk = new FakeSdk();
        sdk.Tools();
        sdk.Image();
        sdk.Sdk.CreateDevice();
        return sdk;
    }

    [Fact]
    public async Task ADeviceThatQuitsIsTriedWithSoftwareGraphicsThenReported()
    {
        using var sdk = WithDevice();
        var host = new Host(sdk.Sdk) { Exits = true };
        var feed = new AndroidFeed(host, new MemorySettings(), "s");
        await feed.RefreshAsync(default);
        Assert.False(feed.NeedsSetup);
        await feed.StartAsync();
        Assert.Equal("D1V_Phone", feed.Starting);
        await feed.RefreshAsync(default);
        await feed.RefreshAsync(default);
        Assert.Equal([false, true], host.Starts);
        Assert.Null(feed.Starting);
        Assert.Equal(AndroidStartError.Failed, feed.StartError);
    }

    [Fact]
    public async Task WithoutVirtualizationNothingIsStarted()
    {
        using var sdk = WithDevice();
        var host = new Host(sdk.Sdk) { Accelerated = false };
        var feed = new AndroidFeed(host, new MemorySettings(), "s");
        await feed.RefreshAsync(default);
        await feed.StartAsync();
        Assert.Empty(host.Starts);
        Assert.Equal(AndroidStartError.NoAcceleration, feed.StartError);
    }

    [Fact]
    public async Task ShowsARunningDeviceAndLetsGoOnDetach()
    {
        using var sdk = WithDevice();
        var host = new Host(sdk.Sdk);
        host.Emulators.Add(Device with { Name = "D1V_Phone" });
        var settings = new MemorySettings();
        var feed = new AndroidFeed(host, settings, "s");
        var shown = new TaskCompletionSource<AndroidFrame>();
        feed.FrameArrived += frame => shown.TrySetResult(frame);
        feed.Attach();
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var connection = (Connection)feed.Connection!;
        Assert.Equal(1, feed.Rotation);
        feed.Detach();
        Assert.True(connection.Disposed);
        Assert.Null(feed.Connection);
        Assert.False(feed.ChooseFolder(Path.Combine(sdk.Folder, "nothing")));
        Assert.True(feed.ChooseFolder(sdk.Root));
        Assert.Equal(sdk.Root, settings.Get(AndroidSdk.FolderKey));
        feed.Detach();
    }
}
