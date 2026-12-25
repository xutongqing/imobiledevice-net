using iMobileDevice.Tools;
namespace iMobileDevice.Managed.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed class DeveloperParityTests
{
    public interface IDeviceMethods
    {
        [DtxMethod("lookup:")] Task<string> LookupAsync(string key, CancellationToken token);
        [DtxMethod("publish:", ExpectsReply = false)] Task PublishAsync(DtxAuxArg value);
        [DtxMethod("wrong:")] Task InvalidAsync();
    }

    private static async Task WithPeerAsync(Func<DtxMessage, object?> dispatch, Func<Stream, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var sender = new TcpClient();
        await sender.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var remote = new DtxConnection(peer.GetStream(), false, dispatch);
        await test(sender.GetStream(), timeout.Token).WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task ProxiesAndProviderAllocateDistinctChannelsAndSendTypedArguments()
    {
        var requests = new ConcurrentQueue<DtxMessage>();
        await WithPeerAsync(message =>
        {
            requests.Enqueue(message);
            return message.Payload switch
            {
                "lookup:" => "value", "isPidDebuggable:" => true, "execnameForPid:" => "test",
                "sysmonProcessAttributes" => new[] { "pid", "name" }.ToList<object?>(),
                "kpepDatabase" => PlistSerializer.WriteBinary(new PlistDictionary { ["name"] = "db" }),
                _ => null
            };
        }, async (stream, ct) =>
        {
            await using var client = await DvtClient.OpenAsync(stream, ct);
            await using (var channel = await DtxService.OpenAsync(client.Connection, "custom", token: ct))
            {
                var proxy = channel.CreateProxy<IDeviceMethods>();
                await proxy.PublishAsync(DtxAuxArg.Int32(25));
                Assert.Equal("value", await proxy.LookupAsync("key", ct));
                Assert.Throws<ArgumentException>(() => { _ = proxy.InvalidAsync(); });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => proxy.LookupAsync("aborted", new CancellationToken(true)));
            }
            Assert.True(await client.IsProcessDebuggableAsync(123, ct));
            await client.SuspendProcessAsync(123, ct);
            await client.ResumeProcessAsync(123, ct);
            await client.KillProcessAsync(123, ct);
            Assert.Equal("test", await client.GetExecutableNameAsync(123, ct));
            Assert.Equal(new[] { "pid", "name" }, await client.GetSysmonAttributesAsync(false, ct));
            Assert.Equal("db", (await client.GetPerformanceDatabaseAsync(ct))!.GetString("name"));
        });
        var channels = requests.Where(m => Equals(m.Payload, "_requestChannelWithCode:identifier:")).Select(m => Convert.ToInt32(m.Auxiliary[0])).ToList();
        Assert.Equal(Enumerable.Range(1, 8), channels);
        var publish = Assert.Single(requests, m => Equals(m.Payload, "publish:"));
        Assert.False(publish.ExpectsReply);
        Assert.Equal(25, Convert.ToInt32(Assert.Single(publish.Auxiliary)));
        Assert.Equal("key", Assert.Single(Assert.Single(requests, m => Equals(m.Payload, "lookup:")).Auxiliary));
        Assert.Equal(new[] { 9, 123 }, Assert.Single(requests, m => Equals(m.Payload, "sendSignal:toPid:")).Auxiliary.Select(Convert.ToInt32));
    }

    [Fact]
    public async Task PressEncodesAnActivationActionAndPlatformElement()
    {
        var received = new TaskCompletionSource<DtxMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithPeerAsync(message => { received.TrySetResult(message); return null; }, async (stream, ct) =>
        {
            await using var audit = await AccessibilityAuditClient.OpenAsync(stream, "18.1", ct);
            await audit.PressAsync([1, 2, 3], ct);
            var request = await received.Task.WaitAsync(ct);
            Assert.Equal("deviceElement:performAction:withValue:", request.Payload);
            Assert.False(request.ExpectsReply);
            Map Fields(int i) => (Map)((Map)((Map)request.Auxiliary[i]!)["Value"]!)["Value"]!;
            Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])Fields(0)["Value"]!);
            Assert.Equal("AXAction-2010", ((Map)Fields(1)["AttributeNameValue_v1"]!)["Value"]);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NetworkUpdatesPreserveNullableMetricsAndFractionalRtt(bool metrics)
    {
        object?[] fields = [1L, 2L, 3L, 4L, null, null, null, null, null, 123L, 456L];
        if (metrics) fields = [1L, 2L, 3L, 4L, 5L, 6L, 7L, 8.125, 9.875, 123L, 456L];
        var update = Assert.IsType<NetworkConnectionUpdated>(DvtClient.DecodeNetworkEvent(new object[] { 2L, fields }));
        Assert.Equal(123, update.SerialNumber);
        Assert.Equal(456, update.Time);
        Assert.Equal(metrics ? 5L : null, update.DuplicateRx);
        Assert.Equal(metrics ? 6L : null, update.OutOfOrderRx);
        Assert.Equal(metrics ? 7L : null, update.RetransmittedTx);
        Assert.Equal(metrics ? 8.125 : null, update.MinimumRtt);
        Assert.Equal(metrics ? 9.875 : null, update.AverageRtt);
        Assert.Equal(update, JsonSerializer.Deserialize<NetworkConnectionUpdated>(JsonSerializer.Serialize(update)));
        fields[9] = null;
        Assert.Throws<InvalidDataException>(() => DvtClient.DecodeNetworkEvent(new object[] { 2L, fields }));
    }

    [Fact]
    public void NetworkFramesRetainInterfaceCountersAndSerial()
    {
        var iface = Assert.IsType<NetworkInterfaceDetected>(DvtClient.DecodeNetworkEvent(new object[] { 0L, new object[] { 3, "en0" } }));
        Assert.Equal("en0", iface.Name);
        byte[] addr = [16, 2, 0x1f, 0x90, 127, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0];
        var connection = Assert.IsType<NetworkConnectionDetected>(DvtClient.DecodeNetworkEvent(new object[] { 1L,
            new object[] { addr, addr, 3, 101, 4096, 200, 77, 6 } }));
        Assert.Equal(8080, connection.Connection.Local.Port);
        var update = Assert.IsType<NetworkConnectionUpdated>(DvtClient.DecodeNetworkEvent(new object[] { 2UL,
            new object[] { 1, 1L << 34, 10, 99, 0, 1, 2, 4, 77, 12 } }));
        Assert.Equal(connection.SerialNumber, update.SerialNumber);
        Assert.Equal(1L << 34, update.RxBytes);
        Assert.Null(DvtClient.DecodeNetworkEvent(new object[] { 99, Array.Empty<object>() }));
    }

    [Fact]
    public void CoreDeviceInputsKeepFloatPrecisionAndDurationWordTypes()
    {
        var color = CoreDeviceClient.ColorFilter(true, "grayscale", 0.6);
        Assert.Equal((double)0.6f, color["intensity"]);
        Assert.Single(CoreDeviceClient.ColorFilter(false, null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoreDeviceClient.ColorFilter(true, "filter", double.NaN));
        Assert.Throws<ArgumentException>(() => CoreDeviceClient.ColorFilter(true, "", null));
        var motion = CoreDeviceClient.MotionOptions(0.25, TimeSpan.FromSeconds(30));
        var duration = (object[])motion["updateInterval"]!;
        Assert.Equal(1L, duration[0]);
        Assert.Equal(11_553_255_926_290_448_384UL, duration[1]);
        Assert.NotEmpty(XpcSerializer.SerializeBody(motion));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoreDeviceClient.MotionOptions(-1, TimeSpan.Zero));
        var options = CoreDeviceClient.RecordingOptions("hevc", "ignored", true);
        Assert.True((bool)options["wakeDisplay"]!);
        Assert.Null(options["displayUniqueID"]);
        Assert.NotEmpty(XpcSerializer.SerializeBody(options));
        Assert.Throws<ArgumentException>(() => CoreDeviceClient.RecordingOptions("mp3", "ignored", true));
    }

    [Fact]
    public async Task CancelledDragLiftsBothContactsOnTheSelectedScreen()
    {
        var start = new DigitizerPoint(0.1, 0.2);
        var other = new DigitizerPoint(0.5, 0.5);
        var first = CoreDeviceHid.DigitizerEvent(start, other, 0, DigitizerEdge.Top, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => CoreDeviceHid.DigitizerEvent(new(double.NaN, 0), null, 0, 0, 0));
        using var cancel = new CancellationTokenSource();
        var frames = new List<Map>();
        Task Send(Map message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            frames.Add((Map)message["payload"]!);
            if (frames.Count == 2) cancel.Cancel();
            return Task.CompletedTask;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CoreDeviceHid.PlayAsync(Send, first, start,
            new(0.9, 1), 2, TimeSpan.FromMilliseconds(2), (other, new(0.8, 0.7)), DigitizerEdge.Top, 5, cancel.Token));
        Assert.Equal(new ulong[] { 0, 1, 2 }, frames.Select(v => (ulong)v["eventType"]!));
        Assert.All(frames, f => Assert.Equal(5UL, f["target"]));
        Assert.Equal(0.65, ((Map)frames.Last()["pointTwo"]!)["x"]);
    }

    [Theory]
    [InlineData("18.7.12", null, true, true)]
    [InlineData("18.7.12", "secondary", true, false)]
    [InlineData("18.7.12", null, false, false)]
    [InlineData("27.0", null, true, false)]
    [InlineData(null, null, true, false)]
    public void ScreenshotRoutePreservesExplicitDisplaySelection(string? os, string? display, bool instruments, bool expected) =>
        Assert.Equal(expected, CoreDeviceClient.UseInstrumentsScreenshot(os, display, instruments));

    [Fact]
    public async Task MacUsbDisplayHelperBuildsWithoutOpeningADevice()
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/xcrun")) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var helper = await MacUsbDisplay.PrepareAsync("test-device", limit.Token);
    }

    [Fact]
    public void LocalDisplayRejectsMissingAmbiguousOrMismatchedUsbTargets()
    {
        var device = new UsbmuxdDeviceInfo(1, "aa-bb", 1, UsbmuxdConnectionType.Usb);
        var other = new UsbmuxdDeviceInfo(2, "ccdd", 1, UsbmuxdConnectionType.Usb);
        var wireless = device with { ConnectionType = UsbmuxdConnectionType.Network };
        Assert.Same(device, MacUsbDisplay.SelectUsb([device, wireless], "AABB"));
        Assert.Throws<IOException>(() => MacUsbDisplay.SelectUsb([wireless], "aabb"));
        Assert.Throws<IOException>(() => MacUsbDisplay.SelectUsb([device, other], "aabb"));
        Assert.Throws<IOException>(() => MacUsbDisplay.SelectUsb([other], "aabb"));
        using var source = typeof(DisplayMirror).Assembly.GetManifestResourceStream("UsbDisplay.m");
        Assert.NotNull(source);
    }

    [Fact]
    public void CoreDeviceExposesActionErrorsWithoutDumpingUserInfo()
    {
        var info = new Map { ["NSDebugDescription"] = "Action is not implemented.", ["private"] = "value" };
        var response = new Map { ["CoreDevice.error"] = new Map { ["userInfo"] = info, ["code"] = 2L } };
        var error = CoreDeviceClient.ResponseError(response);
        Assert.Contains("not implemented", error.Message);
        Assert.DoesNotContain("private", error.Message);
        info["NSLocalizedDescription"] = "Unavailable";
        Assert.Contains("Unavailable", CoreDeviceClient.ResponseError(response).Message);
    }

    [Fact]
    public async Task PublicMirroringServersRejectRemoteInputAndOfferVideoOptions()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => DisplayMirror.ServeUsbWebAsync(IPAddress.Any, 8080, null, "device", default));
        await Assert.ThrowsAsync<ArgumentException>(() => DisplayMirror.ServeWebAsync(IPAddress.Any, 8080, null, null!, null, true, default));
        await Assert.ThrowsAsync<ArgumentException>(() => DisplayMirror.ServeVncAsync(IPAddress.Any, 5901, null, null!, null, true, default));
        await Assert.ThrowsAsync<ArgumentException>(() => DisplayMirror.ServeVncAsync(IPAddress.Loopback, 5901, null, null!, null, false, default, clipboard: true));
        Assert.Throws<ArgumentException>(() => CoreDeviceClient.StopMediaInput([]));
        Assert.True((bool)CoreDeviceClient.StopMediaInput(null)["stopAll"]!);
        Assert.Equal(new object[] { 8UL, 7UL }, CoreDeviceClient.StopMediaInput([8, 7, 8])["identifiers"]);
        var blob = PlistSerializer.Parse(MediaStreamOffer.Build(true, new(true, true, false, 4, "HEVC-TEST", "AVC-TEST"))).AsDictionary();
        using var source = new MemoryStream(blob.GetData("avcMediaStreamNegotiatorMediaBlob")!);
        await using var zip = new ZLibStream(source, CompressionMode.Decompress);
        using var plain = new MemoryStream();
        await zip.CopyToAsync(plain);
        Assert.Contains("HEVC-TEST", Encoding.ASCII.GetString(plain.ToArray()));
        Assert.Contains("AVC-TEST", Encoding.ASCII.GetString(plain.ToArray()));
    }

    [Fact]
    public void DenialNamesTargetRatherThanKernel()
    {
        var parsed = SandboxViolation.Parse("Sandbox: Demo App(121) deny(1) file-read-data /sample", DateTimeOffset.UnixEpoch);
        Assert.Equal("Demo App", parsed!.Process);
        Assert.Equal(121, parsed.Pid);
        Assert.Equal("file-read-data", parsed.Operation);
        Assert.Null(SandboxViolation.Parse("other log", default));
        var repeated = SandboxViolation.Parse("2 duplicate reports for Sandbox: Example(1) deny(1) syscall 5", default)!;
        Assert.Equal(2, repeated.Duplicates);
        Assert.Equal("Example", repeated.Process);
        Assert.Equal("open", KdebugEvents.SandboxArgument(repeated.Operation, repeated.Argument));
        Assert.Null(KdebugEvents.SandboxArgument("file-read", "5"));
    }
}
