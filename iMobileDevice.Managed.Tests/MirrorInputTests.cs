namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;

public partial class CoreDeviceCommandTests
{
    [Fact]
    public async Task ControlRequiresLoopbackAndMatchingOriginAndViewer()
    {
        var url = new Uri("http://127.0.0.1:8080");
        string ticket = new('A', 32);
        Assert.False(DisplayMirror.AcceptInput(url, null, ticket, ticket));
        Assert.False(DisplayMirror.AcceptInput(url, "http://127.0.0.1:8081", ticket, ticket));
        Assert.False(DisplayMirror.AcceptInput(url, "http://127.0.0.1:8080", null, null));
        Assert.False(DisplayMirror.AcceptInput(url, "http://127.0.0.1:8080", ticket, "invalid"));
        Assert.True(DisplayMirror.AcceptInput(url, "http://127.0.0.1:8080", ticket, ticket));
        foreach (string cmd in new[] { "serve-web", "serve-vnc" })
        {
            string[] prefix = ["developer", "core-device", "display", cmd];
            Assert.False(new Arguments(prefix).Has("--control"));
            var options = new Arguments([.. prefix, "--bind", "0.0.0.0", "--control"]);
            await Assert.ThrowsAsync<ArgumentException>(() => DisplayCommands.RunAsync(options, null!, default));
        }
    }

    [Fact]
    public Task WebAndVncInputShareTheActiveChannelAndDisconnectReleasesContact() =>
        WithPeer("com.apple.coredevice.hid.universalhidservice", [], async (rsd, ct) =>
        {
            await using var input = new MirrorInput(token => new CoreDeviceHid(rsd).OpenSessionAsync(257, token: token));
            await input.VncPointerAsync([0, 0, 1, 0, 0], 11, 21, ct);
            await input.VncKeyAsync([0, 0, 0, 0, 0, 0, 65], ct);
            await input.VncPointerAsync([1, 0, 10, 0, 10], 11, 21, ct);
            await input.WebAsync(new MemoryStream("""{"x":3,"y":4,"down":true}"""u8.ToArray()), ct);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                input.WebAsync(new MemoryStream("""{"x":-1,"y":2,"down":true}"""u8.ToArray()), ct));
        }, async (stream, ct) =>
        {
            Assert.Equal(new byte[] { 0xc2, 255, 255, 0, 128 }, (await HidReport(stream, 257, ct))[3..8]);
            Assert.Equal(new byte[] { 0xc2, 3, 0, 4, 0 }, (await HidReport(stream, 257, ct))[3..8]);
            Assert.Equal(new byte[] { 2, 3, 0, 4, 0 }, (await HidReport(stream, 257, ct))[3..8]);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BrowserViewerIsEmbeddedAndRefusesInputWithoutStream(bool control) =>
        WithPeer("com.apple.coredevice.displayservice", ["com.apple.coredevice.feature.startmediastream"], async (rsd, ct) =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var server = DisplayMirror.ServeWebAsync(IPAddress.Loopback, port, null, new CoreDeviceClient(rsd), null, control, deadline.Token);
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                var html = await http.GetStringAsync("/", deadline.Token);
                Assert.DoesNotContain("__TICKET__", html);
                Assert.DoesNotContain("const ticket=\"\";", html);
                Assert.Contains("await release()", html);
                using var response = await http.PostAsync("/input", new StringContent("{}"), deadline.Token);
                Assert.Equal(control ? HttpStatusCode.Forbidden : HttpStatusCode.MethodNotAllowed, response.StatusCode);
            }
            finally
            {
                deadline.Cancel();
                try { await server; } catch (OperationCanceledException) { }
            }
        });

    [Fact]
    public Task MirrorChecksAdvertisedFeatureBeforeStartingListener() =>
        WithPeer("com.apple.coredevice.displayservice", ["com.apple.coredevice.feature.getmediasupportinfo"], async (rsd, ct) =>
        {
            var device = new CoreDeviceClient(rsd);
            await Assert.ThrowsAsync<NotSupportedException>(() => DisplayMirror.ServeWebAsync(IPAddress.Loopback, 8080, null, device, null, false, ct));
            await Assert.ThrowsAsync<NotSupportedException>(() => DisplayMirror.ServeVncAsync(IPAddress.Loopback, 5901, null, device, null, false, ct));
        });
}
