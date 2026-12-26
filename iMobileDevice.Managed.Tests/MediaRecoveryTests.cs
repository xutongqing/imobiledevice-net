namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public partial class CoreDeviceCommandTests
{
    private static async Task<IPEndPoint> StartSimulatedMediaAsync(Stream stream, UdpClient peer, CancellationToken ct)
    {
        var request = Assert.IsType<Map>((await ReadRequest(stream, ct)).Body);
        var input = Assert.IsType<Map>(request["CoreDevice.input"]);
        var response = new Map { ["connection"] = new Map { ["streamConfig"] = new Map
        {
            ["SourcePort"] = (ulong)((IPEndPoint)peer.Client.LocalEndPoint!).Port,
            ["RemoteSSRC"] = 2UL, ["LocalSSRC"] = 1UL
        } } };
        await Send(stream, 1, new() { ["CoreDevice.output"] = response }, ct);
        return new IPEndPoint(IPAddress.Loopback, Convert.ToInt32(input["receiverPort"]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CapturePublishesOnlyValidMedia(bool video, bool valid)
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var dir = Directory.CreateTempSubdirectory();
        var output = Path.Combine(dir.FullName, "existing.rtp");
        byte[] packet = [128, 96, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 2, 1, 1];
        try
        {
            await File.WriteAllTextAsync(output, "sentinel");
            await WithPeer("com.apple.coredevice.displayservice", ["com.apple.coredevice.feature.startmediastream"],
                async (rsd, ct) =>
                {
                    string command = video ? "start-video-stream" : "start-audio-stream";
                    string[] options = video ? ["--display-id", "1"] : [];
                    var args = new Arguments(["developer","core-device","display",command,output,"--duration","0.3",.. options]);
                    if (!valid)
                    {
                        var error = await Assert.ThrowsAsync<IOException>(() => DeviceCommands.CoreAsync(args, rsd, ct));
                        Assert.Contains("No media packets", error.Message);
                        Assert.Equal("sentinel", await File.ReadAllTextAsync(output, ct));
                    }
                    else
                    {
                        await DeviceCommands.CoreAsync(args, rsd, ct);
                        Assert.Equal(packet, (await File.ReadAllBytesAsync(output, ct))[4..]);
                    }
                    Assert.Single(dir.GetFiles());
                },
                async (stream, ct) =>
                {
                    var target = await StartSimulatedMediaAsync(stream, peer, ct);
                    if (!video)
                    {
                        await peer.SendAsync(new byte[3], target, ct);
                        await peer.SendAsync(new byte[] { 128, 200, 0, 6, 0, 0, 0, 1, 0, 0, 0, 0, 0 }, target, ct);
                    }
                    if (valid) await peer.SendAsync(packet, target, ct);
                });
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task IdleHevcSessionReportsAndReleasesItsSlotBeforeMjpegFallback()
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ready = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithPeer("com.apple.coredevice.displayservice", ["com.apple.coredevice.feature.startmediastream"],
            async (rsd, ct) =>
            {
                using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
                var server = DisplayMirror.ServeWebCoreAsync(IPAddress.Loopback, port, null, new CoreDeviceClient(rsd),
                    1, false, end.Token, false, false, null, async (output, token) =>
                    {
                        await ScreenCaptureSources.WriteFrameAsync(output, jpeg, "image/jpeg", token);
                        await Task.Delay(Timeout.Infinite, token);
                    }, null);
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                try
                {
                    var page = await http.GetStringAsync("/", ct);
                    string ticket = Regex.Match(page, "const ticket=\"([0-9A-F]{32})\"").Groups[1].Value;
                    Assert.NotEmpty(ticket);
                    using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var hevc = http.GetAsync("/stream.hevc?viewer=" + ticket, HttpCompletionOption.ResponseHeadersRead, abort.Token);
                    var target = await ready.Task.WaitAsync(ct);
                    await peer.SendAsync(new byte[] { 128,96,0,1,0,0,0,1,0,0,0,1,2,1,1 }, target, ct);
                    var feedback = await peer.ReceiveAsync(ct);
                    Assert.Equal(201, feedback.Buffer[1]);
                    async Task<HttpStatusCode> Release(string viewer)
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Post, "/release");
                        request.Headers.Add("Origin", http.BaseAddress!.GetLeftPart(UriPartial.Authority));
                        request.Headers.Add("X-Viewer", viewer);
                        using var response = await http.SendAsync(request, ct);
                        return response.StatusCode;
                    }
                    Assert.Equal(HttpStatusCode.Forbidden, await Release("invalid"));
                    abort.Cancel();
                    try { using var unused = await hevc; } catch (OperationCanceledException) { }
                    Assert.Equal(HttpStatusCode.NoContent, await Release(ticket));
                    await http.GetStringAsync("/?video=mjpeg", ct);
                    using var mjpeg = await http.GetAsync("/stream.mjpg", HttpCompletionOption.ResponseHeadersRead, ct);
                    Assert.Equal(HttpStatusCode.OK, mjpeg.StatusCode);
                    var data = await mjpeg.Content.ReadAsStreamAsync(ct);
                    var frame = new byte[("--frame\r\nContent-Type: image/jpeg\r\nContent-Length: 4\r\n\r\n"u8.Length + jpeg.Length)];
                    await data.ReadExactlyAsync(frame, ct);
                    Assert.Equal(jpeg, frame[^jpeg.Length..]);
                }
                finally
                {
                    end.Cancel();
                    try { await server; } catch (OperationCanceledException) { }
                }
            }, async (stream, ct) => ready.SetResult(await StartSimulatedMediaAsync(stream, peer, ct)));
    }
}
