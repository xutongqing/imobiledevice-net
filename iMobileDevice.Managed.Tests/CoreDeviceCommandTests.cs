namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public partial class CoreDeviceCommandTests
{
    [Fact]
    public Task UsesAdvertisedStreamingAppListAndPreservesArrivalOrderAcrossChannels() =>
        WithPeer("com.apple.coredevice.appservice", ["com.apple.coredevice.feature.streamapplist"],
            async (rsd, ct) =>
            {
                var apps = Assert.IsType<List<object?>>(await new CoreDeviceClient(rsd).ListApplicationsAsync(ct));
                Assert.Equal(new object?[] { "one", "two" }, apps);
            },
            async (stream, ct) =>
            {
                var request = await ReadRequest(stream, ct);
                Assert.Equal(1UL, request.MessageId);
                var body = Assert.IsType<Map>(request.Body);
                Assert.Equal("com.apple.coredevice.feature.streamapplist", body["CoreDevice.featureIdentifier"]);
                Assert.Equal(2L, body["CoreDevice.CoreDeviceDDIProtocolVersion"]);
                var input = Assert.IsType<Map>(body["CoreDevice.input"]);
                var id = Assert.IsType<Guid>(Assert.IsType<Map>(input["streamProxy"])["sideChannel"]);
                var arguments = Assert.IsType<Map>(input["actualInput"]);
                Assert.Equal(false, arguments["requireContainerAccess"]);
                Assert.Equal(true, arguments["includeHiddenApps"]);
                var streamStatus = "CoreDevice.XPCMessageKey.sideChannelStatus";
                await Send(stream, 1, new() { [streamStatus] = new Map { ["pushing"] = new Map { ["elements"] = new object[] { "one" } } }, ["XPCSideChannel.uniqueIdentifier"] = id }, ct);
                await Send(stream, 3, new() { [streamStatus] = new Map { ["pushing"] = new Map { ["elements"] = new object[] { "two" } } }, ["XPCSideChannel.uniqueIdentifier"] = id }, ct);
                await Send(stream, 1, new() { [streamStatus] = new Map { ["finishStreaming"] = new Map() } }, ct);
            });

    [Fact]
    public Task LaunchApplicationKeepsArgumentsAndAttachedIoIdentifiers() =>
        WithPeer("com.apple.coredevice.appservice", ["com.apple.coredevice.feature.launchapplication"],
            async (rsd, ct) => Assert.Equal("launched", await new CoreDeviceClient(rsd).LaunchApplicationAsync("org.test",
                ["two words"], false, true, new Dictionary<string, string> { ["KEY"] = "A=B" }, stdioIdentifier: Guid.Empty, token: ct)),
            async (wire, ct) =>
            {
                var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                var input = Assert.IsType<Map>(request["CoreDevice.input"]);
                var options = Assert.IsType<Map>(input["options"]);
                Assert.Equal("two words", Assert.Single(Assert.IsType<List<object?>>(options["arguments"])));
                Assert.Equal("A=B", Assert.IsType<Map>(options["environmentVariables"])["KEY"]);
                Assert.Equal(false, options["terminateExisting"]);
                Assert.Equal(true, options["startStopped"]);
                var io = Assert.IsType<Map>(input["standardIOIdentifiers"]);
                Assert.Equal(3, io.Count);
                Assert.All(io.Values, value => Assert.Equal(Guid.Empty, value));
                await Send(wire, 3, new() { ["CoreDevice.output"] = "launched" }, ct);
            });

    [Theory]
    [InlineData("logs.tar.gz", true)]
    [InlineData("../logs.tar.gz", false)]
    public Task SysdiagnoseChecksDeviceArchiveNameAndSize(string name, bool safe) =>
        WithPeer("com.apple.coredevice.diagnosticsservice", ["com.apple.coredevice.feature.capturesysdiagnose"],
            async (rsd, ct) =>
            {
                var capture = new CoreDeviceClient(rsd).CaptureSysdiagnoseAsync(true, ct);
                if (safe) Assert.Equal((name, 5000000001L), await capture);
                else await Assert.ThrowsAsync<InvalidDataException>(() => capture);
            },
            async (wire, ct) =>
            {
                var input = Assert.IsType<Map>(Assert.IsType<Map>((await ReadRequest(wire, ct)).Body)["CoreDevice.input"]);
                Assert.Equal(true, input["isDryRun"]);
                Assert.Equal(true, Assert.IsType<Map>(input["options"])["collectFullLogs"]);
                await Send(wire, 1, new() { ["CoreDevice.output"] = new Map { ["preferredFilename"] = name,
                    ["fileTransfer"] = new Map { ["expectedLength"] = 5000000001UL } } }, ct);
            });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WritesFileInDomainUsingDarwinFlagsAndClosesAfterDeviceError(bool fail) =>
        WithPeer("com.apple.coredevice.fileservice.control", ["com.apple.coredevice.feature.filesystemoperation"],
            async (rsd, ct) =>
            {
                var files = new CoreDeviceFiles(rsd, CoreDeviceFileDomain.AppDataContainer, "test.bundle");
                using var input = new MemoryStream(new byte[] { 7, 8 });
                if (fail) Assert.Contains("full", (await Assert.ThrowsAsync<IOException>(() => files.WriteFileAsync("Documents/test", input, ct))).Message);
                else await files.WriteFileAsync("Documents/test", input, ct);
            },
            async (stream, ct) =>
            {
                var create = Assert.IsType<Map>((await ReadRequest(stream, ct)).Body);
                Assert.Equal("CreateSession", create["Cmd"]);
                Assert.Equal(1UL, create["Domain"]);
                Assert.Equal("test.bundle", create["Identifier"]);
                await Send(stream, 3, new() { ["NewSessionID"] = "session" }, ct);
                async Task<Map> Op(string type)
                {
                    var request = Assert.IsType<Map>((await ReadRequest(stream, ct)).Body);
                    Assert.Equal("session", request["SessionID"]);
                    Assert.Equal(type, request["OperationType"]);
                    return request;
                }
                var open = await Op("OpenFile");
                Assert.Equal(0x601L, open["Flags"]);
                Assert.Equal(420UL, open["Mode"]);
                await Send(stream, 3, new() { ["FileDescriptor"] = 9L }, ct);
                var write = await Op("WriteFile");
                Assert.Equal(new byte[] { 7, 8 }, write["FileData"]);
                Assert.Equal(0UL, write["Offset"]);
                await Send(stream, 3, fail ? new() { ["EncodedError"] = new Map(), ["LocalizedDescription"] = "full" } : new() { ["Success"] = true }, ct);
                Assert.Equal(9L, (await Op("CloseFile"))["FileDescriptor"]);
                await Send(stream, 3, new() { ["Success"] = true }, ct);
            });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PasteboardUsesNamedBoardAndUtf8Representations(bool write) =>
        WithPeer("com.apple.coredevice.pasteboardservice", [],
            async (rsd, ct) =>
            {
                var pb = new CoreDevicePasteboard(rsd);
                if (write) await pb.SetTextAsync("您好", "test", ct);
                else Assert.Equal("您好", await pb.GetTextAsync("test", ct));
            },
            async (wire, ct) =>
            {
                var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                Assert.Equal("test", request["pasteboardName"]);
                var bytes = System.Text.Encoding.UTF8.GetBytes("您好");
                if (write)
                {
                    Assert.Equal("SET", request["command"]);
                    Assert.Null(request["sourceMetadata"]);
                    var item = Assert.IsType<Map>(Assert.Single(Assert.IsType<List<object?>>(request["items"])));
                    Assert.Equal(3, Assert.IsType<List<object?>>(item["types"]).Count);
                    foreach (var representation in Assert.IsType<Map>(item["data"]).Values)
                        Assert.Equal(bytes, Assert.IsType<Map>(representation)["data"]);
                    await Send(wire, 3, new() { ["command"] = "SET_REPLY" }, ct);
                    return;
                }
                Assert.Equal("PULL", request["command"]);
                Assert.Contains("allResolved", Assert.IsType<Map>(request["dataPolicy"]).Keys);
                var data = new Map { ["public.utf8-plain-text"] = new Map { ["data"] = new byte[] { 0xff } },
                    ["public.text"] = new Map { ["data"] = bytes } };
                await Send(wire, 3, new() { ["command"] = "PULL_REPLY", ["pasteboard"] = new Map {
                    ["items"] = new object[] { new Map(), new Map { ["data"] = data } } } }, ct);
            });

    [Fact]
    public Task ButtonPressSendsDownAndUpOnTheSameChannel() =>
        WithPeer("com.apple.coredevice.hid.indigo", [],
            (rsd, ct) => new CoreDeviceHid(rsd).SendButtonAsync("home", token: ct),
            async (wire, ct) =>
            {
                foreach (ulong state in new ulong[] { 1, 2 })
                {
                    var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                    Assert.Equal("IndigoButtonEvent", request["messageType"]);
                    var payload = Assert.IsType<Map>(request["payload"]);
                    Assert.Equal(12UL, payload["usagePage"]);
                    Assert.Equal(64UL, payload["usageCode"]);
                    Assert.Equal(state, payload["state"]);
                }
            });

    [Fact]
    public Task RawHidReportsKeepTheFullServiceIdentifier() =>
        WithPeer("com.apple.coredevice.hid.universalhidservice", [],
            (rsd, ct) => new CoreDeviceHid(rsd).SendReportAsync(0x100002001UL, [1, 2], ct),
            async (wire, ct) =>
            {
                var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                Assert.Equal("Request", request["messageType"]);
                var send = Assert.IsType<Map>(Assert.IsType<Map>(request["payload"])["send"]);
                Assert.Equal(new byte[] { 1, 2 }, send["_0"]);
                Assert.Equal(0x100002001UL, send["_1"]);
            });

    [Fact]
    public Task NotificationIgnoresUnrelatedEventsAndRetainsFullWidthStates() =>
        WithPeer("com.apple.mobile.notification_proxy.remote", [],
            async (rsd, ct) =>
            {
                var states = await RemoteDeviceServices.GetNotificationStatesAsync(rsd, ["first", "second"], ct);
                Assert.Equal(ulong.MaxValue, states["first"]);
                Assert.Equal(-1L, states["second"]);
            },
            async (wire, ct) =>
            {
                foreach (var (name, id) in new[] { ("first", 1UL), ("second", 3UL) })
                {
                    var request = await ReadRequest(wire, ct);
                    Assert.Equal(id, request.MessageId);
                    Assert.Equal(name, Assert.IsType<Map>(request.Body)["Name"]);
                    await Send(wire, 1, new() { ["Command"] = "RelayNotification", ["Name"] = name }, ct);
                    await Send(wire, 3, new() { ["Command"] = "RelayNotificationState", ["Name"] = name, ["Status"] = 0L,
                        ["State"] = id == 1 ? (object)ulong.MaxValue : -1L }, ct);
                }
            });

    [Fact]
    public void UuidUsesTheWireByteOrderAndActiveBuiltInDisplayWinsOverAnUnlitPrimary()
    {
        var guid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var bytes = XpcSerializer.SerializeWrapper(XpcWrapperFlags.DataFlag, 1, new Map { ["id"] = guid });
        Assert.True(bytes.AsSpan().IndexOf(Convert.FromHexString("00112233445566778899AABBCCDDEEFF")) >= 0);
        var displays = new List<object?> { new Map { ["primary"] = true, ["active"] = false }, new Map { ["active"] = true,
            ["external"] = true, ["uniqueId"] = "external" }, new Map { ["uniqueId"] = "inside", ["backlightState"] = "on" } };
        Assert.Equal("inside", CoreDeviceClient.ActiveDisplayId(new Map { ["displays"] = displays }));
        Assert.Equal(2UL, CryptexClient.NonceSelector(null, null)["nonce-domain"]);
        Assert.Throws<ArgumentException>(() => CryptexClient.NonceSelector(2, 1));
    }

    [Fact]
    public void CrashWatcherHandlesSplitJsonAndRecognizesOnlySysdiagnoseTemporaryArchiveNames()
    {
        Assert.False(CrashReportsClient.IsCompleteReport("{\"app_name\":\"x\"}\n{\"procName\":"));
        Assert.True(CrashReportsClient.IsCompleteReport("{\"app_name\":\"x\"}\n{\"procName\":\"x\"}"));
        Assert.Equal("sysdiag.tar.gz", CrashReportsClient.SysdiagnoseArchiveName("IN_PROGRESS_sysdiag.tar.gz"));
        Assert.Null(CrashReportsClient.SysdiagnoseArchiveName("../IN_PROGRESS_bad.tmp"));
        Assert.Null(CrashReportsClient.SysdiagnoseArchiveName("complete.tar.gz"));
    }

    [Fact]
    public void VariadicCliKeepsMultiplePathsAndStillRejectsExtraArgumentsForScalarCommands()
    {
        var args = new Arguments(["developer", "core-device", "watch", "temporary", "one", "two", "--rsd", "::1", "58783"]);
        Assert.Equal(new[] { "temporary", "one", "two" }, args.Positionals);
        Assert.Equal("::1,58783", args.Value("--rsd"));
        Assert.Throws<ArgumentException>(() => new Arguments(["activation", "state", "extra"]));
        Assert.Throws<ArgumentException>(() => new Arguments(["notification", "get-state"]));
        Assert.Equal("-1", new Arguments(["notification", "set-state", "n", "-1"])[1]);
    }

    private static async Task WithPeer(string service, object[] features, Func<RemoteServiceDiscoveryClient, CancellationToken, Task> client,
        Func<Stream, CancellationToken, Task>? handle = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        using var discovery = new TcpListener(IPAddress.Loopback, 0);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        discovery.Start(); listener.Start();
        async Task Device()
        {
            using var control = await discovery.AcceptTcpClientAsync(ct);
            await Handshake(control.GetStream(), ct);
            var port = (ulong)((IPEndPoint)listener.LocalEndpoint).Port;
            await Send(control.GetStream(), 1, new() { ["Properties"] = new Map { ["OSVersion"] = "27.3" }, ["Services"] = new Map {
                [service] = new Map { ["Port"] = port, ["Properties"] = new Map { ["UsesRemoteXPC"] = true, ["Features"] = features } } } }, ct);
            if (handle == null)
            {
                await control.GetStream().CopyToAsync(Stream.Null, ct);
                return;
            }
            using var connection = await listener.AcceptTcpClientAsync(ct);
            await Handshake(connection.GetStream(), ct);
            var stream = connection.GetStream();
            await handle(stream, ct);
            // Half-close after the response and drain the peer's HTTP/2 window updates before TCP close.
            connection.Client.Shutdown(SocketShutdown.Send);
            await stream.CopyToAsync(Stream.Null, ct);
        }
        async Task Client()
        {
            await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync("127.0.0.1", (ushort)((IPEndPoint)discovery.LocalEndpoint).Port, ct);
            await client(rsd, ct);
        }
        await Task.WhenAll(Device(), Client()).WaitAsync(ct);
    }

    private static async Task Handshake(Stream stream, CancellationToken ct)
    {
        byte[] preface = new byte[24];
        await stream.ReadExactlyAsync(preface, ct);
        while (true)
        {
            var (type, id, bytes) = await ReadFrame(stream, ct);
            if (type == 0 && id == 3 && XpcSerializer.TryParseWrapper(bytes, out var msg, out _) && msg.Flags.HasFlag(XpcWrapperFlags.InitHandshake)) return;
        }
    }

    private static async Task<XpcMessage> ReadRequest(Stream stream, CancellationToken ct)
    {
        using var payload = new MemoryStream();
        while (true)
        {
            var (type, id, bytes) = await ReadFrame(stream, ct);
            if (type != 0 || id != 1) continue;
            payload.Write(bytes);
            if (XpcSerializer.TryParseWrapper(payload.ToArray(), out var msg, out _)) return msg;
        }
    }

    private static async Task<(byte, uint, byte[])> ReadFrame(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[9];
        await stream.ReadExactlyAsync(header, ct);
        var bytes = new byte[(header[0] << 16) | (header[1] << 8) | header[2]];
        await stream.ReadExactlyAsync(bytes, ct);
        return (header[3], BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5)), bytes);
    }

    private static async Task Send(Stream stream, uint channel, Map payload, CancellationToken ct)
    {
        byte[] bytes = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.DataFlag, 0, payload);
        byte[] header = new byte[9];
        header[0] = (byte)(bytes.Length >> 16); header[1] = (byte)(bytes.Length >> 8); header[2] = (byte)bytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5), channel);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
    }
}
