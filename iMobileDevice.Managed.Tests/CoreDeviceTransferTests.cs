namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public partial class CoreDeviceCommandTests
{
    private static async Task<uint> ReadFileOpenAsync(Stream wire, CancellationToken ct)
    {
        while (true)
        {
            var (type, id, bytes) = await ReadFrame(wire, ct);
            if (type != 0 || (id & 1) != 0) continue;
            Assert.True(XpcSerializer.TryParseWrapper(bytes, out var message, out _));
            Assert.True(message.Flags.HasFlag(XpcWrapperFlags.FileTxStreamResponse));
            return id;
        }
    }

    private static async Task SendFileChunkAsync(Stream wire, uint channel, byte[] body, bool end, CancellationToken ct)
    {
        var header = new byte[9];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length << 8);
        if (end) header[4] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5), channel);
        await wire.WriteAsync(header, ct);
        await wire.WriteAsync(body, ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RecordingCopiesOnlyFileBytesRegardlessOfPreambleTiming(bool early) =>
        WithPeer("com.apple.coredevice.screencaptureservice", ["com.apple.coredevice.feature.screenrecording"],
            async (rsd, ct) =>
            {
                using var destination = new MemoryStream();
                var recording = await new CoreDeviceClient(rsd).StopScreenRecordingAsync(Guid.NewGuid(), destination, ct);
                Assert.Equal("hevc", recording.Codec);
                Assert.Equal(8L, recording.BytesWritten);
                Assert.Equal("ftypisom"u8.ToArray(), destination.ToArray());
                Assert.True(destination.CanWrite);
            },
            async (wire, ct) =>
            {
                var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                Assert.Equal("com.apple.coredevice.action.stopscreenrecording", request["CoreDevice.actionIdentifier"]);
                var header = XpcSerializer.SerializeWrapper(XpcWrapperFlags.FileTxStreamRequest, 1, null);
                if (early) await SendFileChunkAsync(wire, 2, header, false, ct);
                await Send(wire, 1, new() { ["CoreDevice.output"] = new Map
                {
                    ["fileTransfer"] = new Map { ["expectedLength"] = 8UL }, ["duration"] = 2.0, ["codec"] = "hevc"
                } }, ct);
                Assert.Equal(2u, await ReadFileOpenAsync(wire, ct));
                if (!early) await SendFileChunkAsync(wire, 2, header, false, ct);
                await SendFileChunkAsync(wire, 2, "ftyp"u8.ToArray(), false, ct);
                await SendFileChunkAsync(wire, 2, "isom"u8.ToArray(), true, ct);
            });

    [Fact]
    public Task XpcSysdiagnoseUsesSameConnectionAndCopiesMultipleChunks() =>
        WithPeer("com.apple.coredevice.diagnosticsservice", ["com.apple.coredevice.feature.capturesysdiagnose"],
            async (rsd, ct) =>
            {
                using var data = new MemoryStream();
                var details = await new CoreDeviceClient(rsd).CaptureSysdiagnoseToAsync(data, token: ct);
                Assert.Equal(("a.tar.gz", 6L), details);
                Assert.True(data.CanWrite);
                Assert.Equal("abcdef"u8.ToArray(), data.ToArray());
            },
            async (wire, ct) =>
            {
                var input = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                Assert.Equal("com.apple.coredevice.feature.capturesysdiagnose", input["CoreDevice.featureIdentifier"]);
                await Send(wire, 1, new() { ["CoreDevice.output"] = new Map { ["preferredFilename"] = "a.tar.gz",
                    ["fileTransfer"] = new Map { ["expectedLength"] = 6UL } } }, ct);
                Assert.Equal(2u, await ReadFileOpenAsync(wire, ct));
                await SendFileChunkAsync(wire, 2, "abc"u8.ToArray(), false, ct);
                await SendFileChunkAsync(wire, 2, "def"u8.ToArray(), true, ct);
            });

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public Task XpcFileRejectsOverlongAndTruncatedData(int expected) =>
        WithPeer("test.files", [], async (rsd, ct) =>
        {
            await using var channel = await rsd.OpenMessageServiceAsync("test.files", ct);
            var copy = channel.ReceiveFileAsync(Stream.Null, expected, 1, ct);
            if (expected == 2) await Assert.ThrowsAsync<InvalidDataException>(() => copy);
            else await Assert.ThrowsAsync<EndOfStreamException>(() => copy);
        }, async (wire, ct) =>
        {
            Assert.Equal(4u, await ReadFileOpenAsync(wire, ct));
            await SendFileChunkAsync(wire, 4, [1, 2, 3], true, ct);
        });

    [Fact]
    public Task AbandoningOneTransferDoesNotBlockOtherStreamsOrParseLateBytesAsRpc() =>
        WithPeer("test.files", [], async (rsd, ct) =>
        {
            await using var channel = await rsd.OpenMessageServiceAsync("test.files", ct);
            await foreach (var part in channel.ReadFileChunksAsync(100, token: ct))
            {
                Assert.Equal(new byte[] { 7 }, part.ToArray());
                break;
            }
            using var output = new MemoryStream();
            await channel.ReceiveFileAsync(output, 2, 1, ct);
            Assert.Equal(new byte[] { 8, 9 }, output.ToArray());
            Assert.True((bool)(await channel.ReadServiceMessageAsync(ct))["ok"]!);
        }, async (wire, ct) =>
        {
            Assert.Equal(2u, await ReadFileOpenAsync(wire, ct));
            await SendFileChunkAsync(wire, 2, [7], false, ct);
            while (true)
            {
                var (type, channel, data) = await ReadFrame(wire, ct);
                if (type != 3) continue;
                Assert.Equal(2u, channel);
                Assert.Equal(8, BinaryPrimitives.ReadInt32BigEndian(data));
                break;
            }
            Assert.Equal(4u, await ReadFileOpenAsync(wire, ct));
            await SendFileChunkAsync(wire, 2, new byte[30], true, ct);
            await Send(wire, 1, new() { ["ok"] = true }, ct);
            await SendFileChunkAsync(wire, 4, [8, 9], true, ct);
        });

    [Fact]
    public Task DirectoryOperationsShareTheSessionAndCloseReturnedHandle() =>
        WithPeer("com.apple.coredevice.fileservice.control", ["com.apple.coredevice.feature.filesystemoperation"],
            async (rsd, ct) =>
            {
                var files = new CoreDeviceFiles(rsd, CoreDeviceFileDomain.Temporary);
                await using var directory = await files.OpenDirectoryAsync("sub", ct);
                var page = await directory.ReadAsync(ct);
                Assert.Equal("test", Assert.Single(Assert.IsType<List<object?>>(page["FileList"])));
            },
            async (wire, ct) =>
            {
                Assert.Equal("CreateSession", Assert.IsType<Map>((await ReadRequest(wire, ct)).Body)["Cmd"]);
                await Send(wire, 3, new() { ["NewSessionID"] = "common" }, ct);
                foreach (string operation in new[] { "OpenDirectory", "ReadDirectory", "CloseDirectory" })
                {
                    var req = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                    Assert.Equal("common", req["SessionID"]);
                    Assert.Equal(operation, req["OperationType"]);
                    if (operation == "OpenDirectory") Assert.Equal("sub", req["Path"]);
                    else Assert.Equal(5UL, req["DirectoryHandle"]);
                    await Send(wire, 3, operation switch
                    {
                        "OpenDirectory" => new() { ["DirectoryHandle"] = 5UL },
                        "ReadDirectory" => new() { ["FileList"] = new[] { "test" } },
                        _ => new() { ["Success"] = true }
                    }, ct);
                }
            });

    [Fact]
    public Task ExtendedAttributePreservesBinaryValueAndDeviceErrors() =>
        WithPeer("com.apple.coredevice.fileservice.control", [], async (rsd, ct) =>
        {
            var files = new CoreDeviceFiles(rsd, CoreDeviceFileDomain.Temporary);
            var error = await Assert.ThrowsAsync<IOException>(() => files.SetExtendedAttributeAsync("file", "example", [0, 255], ct));
            Assert.Contains("denied", error.Message);
        }, async (wire, ct) =>
        {
            await ReadRequest(wire, ct);
            await Send(wire, 1, new() { ["NewSessionID"] = "session" }, ct);
            var req = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
            Assert.Equal("SetExtendedAttribute", req["OperationType"]);
            Assert.Equal("example", req["Name"]);
            Assert.Equal(new byte[] { 0, 255 }, req["Value"]);
            await Send(wire, 3, new() { ["EncodedError"] = new Map(), ["LocalizedDescription"] = "denied" }, ct);
        });

    [Fact]
    public Task StreamingApplicationFiltersReachDevice() =>
        WithPeer("com.apple.coredevice.appservice", ["com.apple.coredevice.feature.streamapplist"],
            async (rsd, ct) =>
            {
                var options = new ApplicationListOptions(IncludeAppClips: false, IncludeContainerPaths: true);
                await foreach (var item in new CoreDeviceClient(rsd).StreamApplicationsAsync(options, ct)) Assert.Fail("Unexpected app");
            }, async (wire, ct) =>
            {
                var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                var input = Assert.IsType<Map>(request["CoreDevice.input"]);
                var args = Assert.IsType<Map>(input["actualInput"]);
                Assert.Equal(false, args["includeAppClips"]);
                Assert.Equal(true, args["includeContainerPaths"]);
                await Send(wire, 1, new() { ["CoreDevice.XPCMessageKey.sideChannelStatus"] = new Map { ["finishStreaming"] = new Map() } }, ct);
            });

    [Fact]
    public Task ProcessMonitorUsesSignedProcessIdentifier() =>
        WithPeer("com.apple.coredevice.appservice", ["com.apple.coredevice.feature.monitorprocesstermination"],
            async (rsd, ct) => Assert.Equal("exited", await new CoreDeviceClient(rsd).MonitorProcessTerminationAsync(123, ct)),
            async (wire, ct) =>
            {
                var request = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                var input = Assert.IsType<Map>(request["CoreDevice.input"]);
                Assert.Equal(123L, Assert.IsType<Map>(input["processToken"])["processIdentifier"]);
                await Send(wire, 1, new() { ["CoreDevice.output"] = "exited" }, ct);
            });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AppIconHasExactlyOneSelector(bool path) =>
        WithPeer("com.apple.coredevice.iconservice", ["com.apple.coredevice.feature.fetchappicons"],
            async (rsd, ct) =>
            {
                var client = new CoreDeviceClient(rsd);
                var icon = path ? await client.GetAppIconByPathAsync("/Applications/Test.app", token: ct)
                    : await client.GetAppIconAsync("org.test", token: ct);
                Assert.Equal(new byte[] { 137, 80, 78, 71 }, icon);
            }, async (wire, ct) =>
            {
                var body = Assert.IsType<Map>((await ReadRequest(wire, ct)).Body);
                var input = Assert.IsType<Map>(body["CoreDevice.input"]);
                Assert.Equal(path ? "/Applications/Test.app" : null, input["appPath"]);
                Assert.Equal(path ? null : "org.test", input["bundleIdentifier"]);
                await Send(wire, 1, new() { ["CoreDevice.output"] = new Map { ["appIconInfo"] = new Map {
                    ["pngData"] = new byte[] { 137, 80, 78, 71 } } } }, ct);
            });
}
