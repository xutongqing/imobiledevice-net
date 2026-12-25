namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Tools;
using Xunit;

public sealed class ScreenMirrorTests
{
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static async Task StillAsync(Func<byte[], Task> publish, CancellationToken token)
    {
        await publish(Png());
        await Task.Delay(Timeout.Infinite, token);
    }

    [Fact]
    public void FrameTypesAndSizeValidation()
    {
        var png = new MirrorFrame(Png(), 23, TimeSpan.FromSeconds(1));
        Assert.Equal(("image/png", 1, 1, 23L), (png.ContentType, png.Width, png.Height, png.Sequence));
        byte[] jpeg = [255,216, 255,224,0,3,1, 255,194,0,11,8,10,128,4,218,1,1,17,0, 255,217];
        var jpg = new MirrorFrame(jpeg, 1, default);
        Assert.Equal(("image/jpeg", 1242, 2688), (jpg.ContentType, jpg.Width, jpg.Height));
        jpeg[4] = 255;
        Assert.Throws<InvalidDataException>(() => new MirrorFrame(jpeg, 0, default));
        var huge = Png();
        huge[16] = 1;
        Assert.Throws<InvalidDataException>(() => new MirrorFrame(huge, 0, default));
        Assert.Throws<InvalidDataException>(() => new MirrorFrame(Png()[..^1], 0, default));
        Assert.Throws<InvalidDataException>(() => new MirrorFrame([], 0, default));
    }

    [Fact]
    public async Task SubscribersSkipStaleFramesWithoutSplittingTheStream()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var mirror = await ScreenMirror.StartAsync(async (publish, ct) =>
        {
            await publish(Png());
            await next.Task.WaitAsync(ct);
            for (int i = 0; i < 6; ++i) await publish(Png());
            sent.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, MirrorBackend.Instruments, timeout.Token);
        await using var a = mirror.ReadFramesAsync(timeout.Token).GetAsyncEnumerator();
        await using var b = mirror.ReadFramesAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await a.MoveNextAsync());
        Assert.True(await b.MoveNextAsync());
        Assert.Same(a.Current, b.Current);
        Assert.Equal(1, a.Current.Sequence);
        int events = 0;
        mirror.FrameReceived += (_, _) => events++;
        next.SetResult();
        await sent.Task.WaitAsync(timeout.Token);
        Assert.True(await a.MoveNextAsync());
        Assert.True(await b.MoveNextAsync());
        Assert.Same(a.Current, b.Current);
        Assert.Equal(7, b.Current.Sequence);
        Assert.Equal(6, events);
        var pending = b.MoveNextAsync().AsTask();
        await mirror.DisposeAsync();
        Assert.False(await pending);
        Assert.Null(mirror.LatestFrame);
        Assert.True(mirror.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CancelledStartupAndCaptureErrorsDisposeTheProducer()
    {
        using var cts = new CancellationTokenSource();
        bool disposed = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScreenMirror.StartAsync(async (_, token) =>
        {
            try
            {
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, token);
            }
            finally { disposed = true; }
        }, MirrorBackend.Instruments, cts.Token));
        Assert.True(disposed);
        await Assert.ThrowsAsync<InvalidDataException>(() => ScreenMirror.StartAsync(
            (publish, _) => publish([1, 2]), MirrorBackend.Instruments, default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => ScreenMirror.StartAsync(
            (_, _) => Task.CompletedTask, MirrorBackend.Instruments, default));
    }

    [Fact]
    public async Task ScreenshotIsAtomicAndExistingFilesAreProtected()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var mirror = await ScreenMirror.StartAsync(StillAsync, MirrorBackend.Instruments, default);
            string path = Path.Combine(root.FullName, "手机.png");
            await mirror.ScreenshotAsync(path, ffmpeg: "unused");
            Assert.Equal(Png(), await File.ReadAllBytesAsync(path));
            await Assert.ThrowsAsync<IOException>(() => mirror.ScreenshotAsync(path));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mirror.ScreenshotAsync(path + ".png", new(true)));
            await Assert.ThrowsAsync<IOException>(() => mirror.ScreenshotAsync(path + ".jpg", ffmpeg: path + ".missing"));
            var mp4 = Path.Combine(root.FullName, "video.mp4");
            await Assert.ThrowsAsync<ArgumentException>(() => mirror.StartRecordingAsync(path));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => mirror.StartRecordingAsync(mp4, 0));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => mirror.StartRecordingAsync(mp4, duration: TimeSpan.Zero));
            await Assert.ThrowsAsync<IOException>(() => mirror.StartRecordingAsync(mp4, ffmpeg: path + ".missing"));
            Assert.Equal(Png(), File.ReadAllBytes(Assert.Single(Directory.GetFiles(root.FullName))));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void WifiIsExplicitAndCannotSelectTheLocalMacScreenSource()
    {
        var args = new Arguments("developer core-device display serve-web --connection-type wifi --udid a --fps 12".Split(' '));
        var opts = DisplayCommands.Options(args);
        Assert.Equal(MirrorTransport.WiFi, opts.Transport);
        Assert.Equal(12, opts.MaxFramesPerSecond);
        Assert.Equal(MirrorBackend.Instruments, ScreenCaptureSources.Select("a", opts).Backend);
        Assert.Throws<PlatformNotSupportedException>(() => ScreenCaptureSources.Select("a", opts with { Backend = MirrorBackend.Native }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScreenCaptureSources.Select("a", opts with { MaxFramesPerSecond = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScreenCaptureSources.Select("a", opts with { Transport = (MirrorTransport)10 }));
        Assert.Throws<ArgumentException>(() => DisplayCommands.Options(new Arguments(
            "developer core-device display serve-web --connection-type auto".Split(' '))));
        Assert.Equal(new byte[] { 2,4,5,180 }, UserspaceTcpTunnel.SynOptions(1460, false));
        Assert.Equal(new byte[] { 2,4,5,180,1,3,3,4 }, UserspaceTcpTunnel.SynOptions(1460, true));
    }

    [Fact]
    public async Task InstrumentsRespondsToOverlappingRequestsInCaptureOrder()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var connection = new TcpClient();
        await connection.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();

        async Task<uint> RequestAsync()
        {
            var header = new byte[32];
            await stream.ReadExactlyAsync(header, ct);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            Assert.InRange(length, 1, 65536);
            await stream.ReadExactlyAsync(new byte[length], ct);
            return BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        }

        async Task ReplyAsync(uint id, byte[]? image = null)
        {
            byte[] payload = image == null ? [] : NsKeyedArchiver.Archive(image);
            var packet = new byte[48 + payload.Length];
            void Field(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(offset), value);
            Field(0, 0x1f3d5b79); Field(4, 32); Field(8, 1u << 16);
            Field(12, (uint)(16 + payload.Length)); Field(16, id); Field(20, 1);
            Field(24, image == null ? 0u : 1u); Field(32, 3); Field(40, (uint)payload.Length);
            payload.CopyTo(packet, 48);
            await stream.WriteAsync(packet, ct);
        }

        await using var client = await DvtClient.OpenAsync(connection.GetStream(), ct);
        await RequestAsync(); // capabilities
        var seen = new List<int>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var capture = ScreenCaptureSources.CaptureAsync(client, 30, bytes =>
        {
            seen.Add(bytes[19]);
            if (seen.Count == 3) stop.Cancel();
            return Task.CompletedTask;
        }, stop.Token);
        await ReplyAsync(await RequestAsync()); // open the screenshot channel once
        await ReplyAsync(await RequestAsync(), Png());
        uint first = await RequestAsync(), second = await RequestAsync();
        var image = Png();
        image[19] = 3;
        await ReplyAsync(second, image);
        image[19] = 2;
        await ReplyAsync(first, image);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        Assert.Equal(new[] { 1, 2, 3 }, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthenticatedWebPreviewHoldsOneReaderAndReleasesOnCancellation(bool https)
    {
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();

        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = end.Token;
        int captures = 0;
        var server = DisplayMirror.ServeFramesAsync(IPAddress.Loopback, port, "local", async (publish, token) =>
        {
            Interlocked.Increment(ref captures);
            await StillAsync(publish, token);
        }, ct, null, settings: new DisplayViewerOptions { Https = https });
        try
        {
            var handler = new HttpClientHandler { UseProxy = false };
            if (https) handler.ServerCertificateCustomValidationCallback = (req, cert, chain, errors) =>
                req.RequestUri!.IsLoopback && cert?.Subject == "CN=localhost";
            using var http = new HttpClient(handler)
                { BaseAddress = new Uri($"{(https ? "https" : "http")}://127.0.0.1:{port}/") };
            using var denied = await http.GetAsync("stream.mjpg", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal(0, captures);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("view:local")));
            string page = await http.GetStringAsync("", ct);
            Assert.Contains("snapshot", page);
            Assert.Contains("MediaRecorder", page);
            Assert.DoesNotContain("__CONTROL__", page);
            Assert.DoesNotContain("__COMPENSATE__", page);
            Assert.DoesNotContain("__HEVC__", page);
            Assert.Contains("VideoDecoder.isConfigSupported", page);
            using var disabledHevc = await http.GetAsync("stream.hevc", ct);
            Assert.Equal(HttpStatusCode.NotFound, disabledHevc.StatusCode);
            Assert.Equal(0, captures);
            using var response = await http.GetAsync("stream.mjpg", HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("multipart/x-mixed-replace", response.Content.Headers.ContentType?.MediaType);
            using var expected = new MemoryStream();
            await ScreenCaptureSources.WriteFrameAsync(expected, Png(), "image/png", ct);
            var bytes = new byte[expected.Length];
            await (await response.Content.ReadAsStreamAsync(ct)).ReadExactlyAsync(bytes, ct);
            Assert.Equal(expected.ToArray(), bytes);
            using var blocked = await http.GetAsync("stream.mjpg", HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
            Assert.Equal(1, captures);
        }
        finally
        {
            end.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);
        }
    }
}
