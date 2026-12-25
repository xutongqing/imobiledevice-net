namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.RemotePairing;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;

public partial class CoreDeviceCommandTests
{
    [Theory]
    [InlineData("002319", true)]
    [InlineData("002318", false)]
    public void PairingProofRequiresMatchingPin(string entered, bool match)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var (server, key) = WirelessPairingCrypto.StartServer("002319", salt);
        using var client = new WirelessPairingCrypto().Begin(entered, salt, key);
        using var peer = WirelessPairingCrypto.FinishServer(server, salt, client.PublicKey, key);
        Assert.Equal(match, CryptographicOperations.FixedTimeEquals(client.Proof, peer.Proof));
        if (!match)
        {
            Assert.Throws<CryptographicException>(() => client.Verify(peer.ServerProof));
            return;
        }
        client.Verify(peer.ServerProof);
        Assert.Equal(client.Derive("test", "session"), peer.Derive("test", "session"));
    }

    [Fact]
    public async Task RemotePairingPreservesLongFieldsAndRejectsTruncation()
    {
        var name = new string('名', 200);
        var data = PairingWire.PackInfo(("name", name), ("model", "test"));
        var tlv = PairingWire.Tlv((17, data), (6, [2]));
        Assert.Equal(name, new PairingIdentityInfo(PairingWire.ReadTlv(tlv)[17]).Read()["name"]);
        Assert.Throws<InvalidDataException>(() => PairingWire.ReadTlv(tlv[..^1]));
        Assert.Throws<InvalidDataException>(() => new PairingIdentityInfo(data[..^1]).Read());
        using var wire = new MemoryStream();
        await RemotePairingHandshake.WriteFrameAsync(wire, new { identity = name }, default);
        wire.Position = 0;
        Assert.Equal(name, (string?)(await RemotePairingHandshake.ReadFrameAsync(wire, default))["identity"]);
        wire.SetLength(wire.Length - 1);
        wire.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => RemotePairingHandshake.ReadFrameAsync(wire, default));
    }

    [Fact]
    public Task CryptexFileUploadHonorsWindowUpdatesAndDeclaredSize() =>
        WithPeer("test.files", [], async (rsd, ct) =>
        {
            await using var channel = await rsd.OpenMessageServiceAsync("test.files", ct);
            using var source = new MemoryStream(Enumerable.Range(0, 100000).Select(i => (byte)i).ToArray());
            await channel.SendAdvertisedFileAsync(42, source, source.Length, ct);
            Assert.True((bool)(await channel.ReadServiceMessageAsync(ct))["received"]!);
            await Assert.ThrowsAsync<EndOfStreamException>(() => channel.SendAdvertisedFileAsync(43, Stream.Null, 1, ct));
        }, async (stream, ct) =>
        {
            var (type, id, _) = await ReadFrame(stream, ct);
            Assert.Equal((byte)1, type);
            Assert.Equal(5u, id);
            var (_, channel, preamble) = await ReadFrame(stream, ct);
            Assert.Equal(id, channel);
            Assert.True(XpcSerializer.TryParseWrapper(preamble, out var message, out _));
            Assert.Equal(42UL, message.MessageId);
            Assert.True(message.Flags.HasFlag(XpcWrapperFlags.FileTxStreamRequest));
            using var bytes = new MemoryStream();
            while (true)
            {
                var (kind, streamId, chunk) = await ReadFrame(stream, ct);
                Assert.Equal((byte)0, kind);
                Assert.Equal(id, streamId);
                if (chunk.Length == 0) break;
                bytes.Write(chunk);
                foreach (uint target in new[] { 0u, id })
                {
                    byte[] update = [0,0,4,8,0,0,0,0,0,0,0,0,0];
                    BinaryPrimitives.WriteUInt32BigEndian(update.AsSpan(5), target);
                    BinaryPrimitives.WriteInt32BigEndian(update.AsSpan(9), chunk.Length);
                    await stream.WriteAsync(update, ct);
                }
            }
            Assert.Equal(Enumerable.Range(0, 100000).Select(i => (byte)i).ToArray(), bytes.ToArray());
            await Send(stream, 3, new() { ["received"] = true }, ct);
            // WINDOW_UPDATEs for the receipt can interleave with the next upload.
            // Half-closing after two arbitrary frames can cancel the sender before it reads the short source.
            var headers = await NextUploadFrame();
            Assert.Equal((byte)1, headers.Item1);
            Assert.Equal(7u, headers.Item2);
            var (nextType, nextStream, nextPreamble) = await NextUploadFrame();
            Assert.Equal((byte)0, nextType);
            Assert.Equal(7u, nextStream);
            Assert.True(XpcSerializer.TryParseWrapper(nextPreamble, out var next, out _));
            Assert.Equal(43UL, next.MessageId);
            Assert.True(next.Flags.HasFlag(XpcWrapperFlags.FileTxStreamRequest));

            async Task<(byte, uint, byte[])> NextUploadFrame()
            {
                while (true)
                {
                    var frame = await ReadFrame(stream, ct);
                    if (frame.Item1 != 8) return frame;
                }
            }
        });

    [Fact]
    public void DisplayReassemblesFragmentsAndRequiresKeyframeAfterLoss()
    {
        using var frames = new DisplayVideo.Frames();
        byte[]? Accept(ushort seq, bool last, params byte[] payload)
        {
            byte[] packet = [128, (byte)(last ? 224 : 96), 0,0, 0,0,0,1, 0,0,0,1, ..payload];
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), seq);
            return frames.Accept(packet);
        }
        Assert.Null(Accept(65534, false, 96,1, 0,2,64,1, 0,2,66,1, 0,2,68,1));
        Assert.Null(Accept(65535, false, 98,1,147,22));
        var frame = Accept(0, true, 98,1,83,23);
        Assert.Equal(new byte[] {0,0,0,1,64,1, 0,0,0,1,66,1, 0,0,0,1,68,1, 0,0,0,1,38,1,22,23}, frame);
        Assert.True(frames.LastKey);
        Assert.Equal(1u, frames.LastTimestamp);
        Assert.Null(Accept(2, true, 2,1,1));
        Assert.Null(Accept(3, true, 2,1,2));
        Assert.NotNull(Accept(4, true, 38,1,3));
        Assert.True(frames.LastKey);
        Assert.NotNull(Accept(5, true, 2,1,3));
        Assert.False(frames.LastKey);
    }

    [Fact]
    public async Task WebCodecsReceivesBoundedCompleteAccessUnitsWithRtpClocks()
    {
        using var output = new MemoryStream();
        await DisplayVideo.WriteChunkAsync(output, new byte[] { 0, 0, 1, 38 }, 0x01020304, true, default);
        await DisplayVideo.WriteChunkAsync(output, new byte[] { 0, 0, 1, 2 }, 0x0a0b0c0d, false, default);
        Assert.Equal(new byte[] { 0,0,0,4, 1,2,3,4, 1, 0,0,1,38, 0,0,0,4, 10,11,12,13, 0, 0,0,1,2 }, output.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => DisplayVideo.WriteChunkAsync(output, default, 1, true, default));
    }

    [Fact]
    public async Task FirmwareIdentityMustMatchModelAndBehavior()
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
        {
            var manifest = new PlistDictionary { ["BuildIdentities"] = new PlistArray {
                new PlistDictionary { ["Info"] = new PlistDictionary { ["DeviceClass"] = "d01ap",
                    ["RestoreBehavior"] = "Update", ["Variant"] = "Upgrade Install (IPSW)" } } } };
            using var target = zip.CreateEntry("BuildManifest.plist").Open();
            target.Write(PlistSerializer.WriteXml(manifest));
        }
        using var archive = new ZipArchive(data, ZipArchiveMode.Read);
        Assert.NotNull(await FirmwareSigning.ReadBuildIdentityAsync(archive, "D01AP", "Update", null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareSigning.ReadBuildIdentityAsync(archive, "d01ap", "Erase", null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareSigning.ReadBuildIdentityAsync(archive, "other", "Update", null, default));
    }

    [Fact]
    public void StackshotRequiresBalancedContainersAndTerminator()
    {
        byte[] buffer = new byte[68];
        void Item(int offset, uint kind, uint size, ulong flags)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), kind);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset+4), size);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(offset+8), flags);
        }
        Item(0, 0x59a25807, 0, 0);
        Item(16, 0x13, 4, 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(32), 0x903);
        Item(36, 0x14, 0, 42);
        Item(52, 0xf19158ed, 0, 0);
        Assert.Contains("task_snapshots", StackshotReader.Decode(buffer).Keys);
        Assert.Throws<InvalidDataException>(() => StackshotReader.Decode(buffer[..^1]));
        Item(36, 0x14, 0, 43);
        Assert.Throws<InvalidDataException>(() => StackshotReader.Decode(buffer));
    }
}
