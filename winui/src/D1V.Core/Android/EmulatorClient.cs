using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace D1V.Core.Android;

/// <summary>The screen and the controls of one running emulator.</summary>
public interface IAndroidConnection : IDisposable
{
    AndroidEmulator Device { get; }
    /// <summary>Whether Android has finished starting.</summary>
    Task<bool> BootedAsync(CancellationToken cancellation);
    /// <summary>A frame whenever the screen changes. Ends when the emulator does.</summary>
    IAsyncEnumerable<AndroidFrame> FramesAsync(CancellationToken cancellation);
    /// <summary>A finger at a fraction of the picture shown.</summary>
    void Touch(double x, double y, int rotation, bool down);
    /// <summary>A finger that only moved while down; dropped while the emulator is behind.</summary>
    void Move(double x, double y, int rotation);
    /// <summary>Queues controls; they arrive in the order sent.</summary>
    void Send(params IReadOnlyList<(string Method, byte[] Body)> messages);
}

/// <summary>
/// gRPC to the emulator's control port: plain HTTP/2 to 127.0.0.1 only, never through a proxy,
/// so the token stays on this PC (EmulatorChannel.swift).
/// </summary>
public sealed class EmulatorClient : IAndroidConnection
{
    /// <summary>The largest reply taken: a frame of a tablet's screen is well below it.</summary>
    internal const int Limit = 64 << 20;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly CancellationTokenSource _closed = new();
    private readonly CancellationToken _lifetime;
    private readonly Channel<(string Method, byte[] Body)> _controls =
        Channel.CreateBounded<(string, byte[])>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private int _queued;

    public EmulatorClient(AndroidEmulator device, HttpMessageHandler? handler = null)
    {
        Device = device;
        _lifetime = _closed.Token;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            InitialHttp2StreamWindowSize = 8 << 20,
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{device.Port}/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _ = Task.Run(SendControlsAsync);
    }

    public AndroidEmulator Device { get; }

    public void Dispose()
    {
        if (_closed.IsCancellationRequested) return;
        _closed.Cancel();
        _controls.Writer.TryComplete();
        _http.Dispose();
    }

    public async Task<bool> BootedAsync(CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime);
        limit.CancelAfter(Patience);
        await foreach (var reply in CallAsync("getStatus", [], limit.Token).ConfigureAwait(false))
            return EmulatorMessages.Booted(reply);
        return false;
    }

    public async IAsyncEnumerable<AndroidFrame> FramesAsync([EnumeratorCancellation] CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime);
        await using var replies = CallAsync("streamScreenshot", EmulatorMessages.ScreenshotFormat(), stop.Token).GetAsyncEnumerator(stop.Token);
        while (true)
        {
            try
            {
                if (!await replies.MoveNextAsync().ConfigureAwait(false)) yield break;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                yield break;
            }
            // Off the UI thread also when the reply was already there.
            var reply = replies.Current;
            if (await Task.Run(() => EmulatorMessages.Frame(reply), CancellationToken.None).ConfigureAwait(false) is { } frame) yield return frame;
        }
    }

    public void Touch(double x, double y, int rotation, bool down)
    {
        var (px, py) = EmulatorMessages.Pixel(x, y, rotation, Device.Width, Device.Height);
        Send(EmulatorMessages.Touch(px, py, down));
    }

    public void Move(double x, double y, int rotation)
    {
        if (Interlocked.CompareExchange(ref _queued, 0, 0) > 2) return;
        Touch(x, y, rotation, down: true);
    }

    public void Send(params IReadOnlyList<(string Method, byte[] Body)> messages)
    {
        foreach (var message in messages)
            if (_controls.Writer.TryWrite(message)) Interlocked.Increment(ref _queued);
    }

    private async Task SendControlsAsync()
    {
        await foreach (var (method, body) in _controls.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _queued);
            if (_closed.IsCancellationRequested) return;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                limit.CancelAfter(Patience);
                await foreach (var _ in CallAsync(method, body, limit.Token).ConfigureAwait(false)) { }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                // A control that did not arrive is not worth stopping for; the screen says what happened.
            }
        }
    }

    /// <summary>One request; every reply message. Throws <see cref="HttpRequestException"/> when the call fails.</summary>
    internal async IAsyncEnumerable<ReadOnlyMemory<byte>> CallAsync(string method, byte[] message, [EnumeratorCancellation] CancellationToken cancellation)
    {
        var body = new byte[message.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(1), message.Length);
        message.CopyTo(body, 5);
        using var request = new HttpRequestMessage(HttpMethod.Post, "android.emulation.control.EmulatorController/" + method)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TryAddWithoutValidation("te", "trailers");
        if (Device.Token is { } token) request.Headers.TryAddWithoutValidation("authorization", "Bearer " + token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        Check(response.StatusCode == HttpStatusCode.OK, response.Headers);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        var header = new byte[5];
        while (await stream.ReadAtLeastAsync(header, 5, false, cancellation).ConfigureAwait(false) is var got && got > 0)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if (got != 5 || header[0] != 0 || size < 0 || size > Limit) throw new HttpRequestException("Malformed reply.");
            var reply = new byte[size];
            await stream.ReadExactlyAsync(reply, cancellation).ConfigureAwait(false);
            yield return reply;
        }
        Check(true, response.TrailingHeaders);
    }

    private static void Check(bool ok, HttpResponseHeaders headers)
    {
        var status = headers.TryGetValues("grpc-status", out var values) ? values.FirstOrDefault() : null;
        if (!ok || status is not (null or "0")) throw new HttpRequestException($"The emulator refused the call (gRPC {status ?? "?"}).");
    }
}
