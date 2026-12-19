namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public class AdditionalServiceTests
{
    private sealed class Duplex(byte[] input) : MemoryStream(input)
    {
        internal readonly MemoryStream Output = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Output.WriteAsync(buffer, cancellationToken);
    }

    private static async Task<byte[]> Frames(params PlistDictionary[] replies)
    {
        using var stream = new MemoryStream();
        foreach (var reply in replies) await new PlistServiceWire(stream).SendAsync(reply, default);
        return stream.ToArray();
    }

    [Fact]
    public async Task FileRelayRequiresAcknowledgementAndCopiesOnlyArchiveBytes()
    {
        byte[] header = await Frames(new PlistDictionary { ["Status"] = "Acknowledged" });
        await using var relay = new FileRelayClient(new Duplex([..header, 1, 2, 3]));
        using var result = new MemoryStream();
        await relay.RequestSourcesAsync(["CrashReporter"], result);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => relay.RequestSourcesAsync(["CrashReporter"], result));
        await using var denied = new FileRelayClient(new Duplex(await Frames(new PlistDictionary { ["Error"] = "Denied" })));
        await Assert.ThrowsAsync<IOException>(() => denied.RequestSourcesAsync(["CrashReporter"], result));
    }

    [Fact]
    public async Task PreboardPreservesManifestAndRejectsFailure()
    {
        var stream = await Script.RepliesAsync(new() { ["ShowDialog"] = true }, new() { ["Error"] = "Declined" });
        await using var preboard = new PreboardClient(stream);
        var data = new byte[] { 1, 2 };
        Assert.True((await preboard.CreateStashbagAsync(data)).GetBoolean("ShowDialog"));
        await Assert.ThrowsAsync<IOException>(() => preboard.CommitAsync(data));
        Assert.Equal("CreateStashbag", stream.Sent[0].GetString("Command"));
        Assert.Equal("CommitStashbag", stream.Sent[1].GetString("Command"));
        Assert.Equal(data, stream.Sent[1].GetData("Manifest"));
    }

    [Fact]
    public async Task TypedNotificationRetainsStateAndProxyDeath()
    {
        var replies = await Script.RepliesAsync(new() { ["Command"] = "RelayNotification", ["Name"] = "demo", ["State"] = -1 },
            new() { ["Command"] = "ProxyDeath" });
        await using var client = new NotificationProxyClient(replies);
        var events = new List<NotificationEvent>();
        await foreach (var item in client.WatchEventsAsync()) events.Add(item);
        Assert.Equal(ulong.MaxValue, events[0].State);
        Assert.Equal("ProxyDeath", events[1].Command);
        Assert.Null(events[1].State);
        Assert.Equal(ulong.MaxValue, NotificationEvent.FromMessage(new Map { ["State"] = ulong.MaxValue }).State);
    }

    [Theory]
    [InlineData(2026)]
    [InlineData(2040)]
    public void TimeSyncChecksOriginAndCalculatesOffsetAcrossEras(int year)
    {
        var sent = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var request = TimeSyncClient.Request(sent);
        byte[] reply = new byte[48];
        reply[0] = 0x24;
        request[40..].CopyTo(reply, 24);
        TimeSyncClient.Request(sent.AddSeconds(2.25))[40..].CopyTo(reply, 32);
        TimeSyncClient.Request(sent.AddSeconds(2.5))[40..].CopyTo(reply, 40);
        var sample = TimeSyncClient.Decode(request, reply, sent, sent.AddSeconds(.75));
        Assert.Equal(TimeSpan.FromSeconds(2), sample.Offset);
        Assert.Equal(TimeSpan.FromSeconds(.5), sample.Delay);
        reply[24]++;
        Assert.Throws<InvalidDataException>(() => TimeSyncClient.Decode(request, reply, sent, sent));
        Assert.Throws<InvalidDataException>(() => TimeSyncClient.Decode(request, reply[..47], sent, sent));
    }

    [Fact]
    public async Task DtxServiceOwnsOnlyItsSubscription()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var sender = new TcpClient();
        await sender.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var transport = new DtxConnection(sender.GetStream());
        var service = new DtxService(transport, 4);
        await service.SendDataAsync(new byte[] { 41, 42 }, timeout.Token);
        byte[] packet = new byte[50];
        await peer.GetStream().ReadExactlyAsync(packet, timeout.Token);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)));
        Assert.Equal(new byte[] { 41, 42 }, packet[48..]);
        await service.SendNotificationAsync("event", token: timeout.Token);
        byte[] header = new byte[48];
        await peer.GetStream().ReadExactlyAsync(header, timeout.Token);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32)));
        var body = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12)) - 16];
        await peer.GetStream().ReadExactlyAsync(body, timeout.Token);
        Assert.Equal("event", NsKeyedArchiver.Unarchive(body));
        await service.DisposeAsync();
        await service.Completion.WaitAsync(timeout.Token);
        Assert.Throws<ObjectDisposedException>(() => { _ = service.SendNotificationAsync("closed"); });
        await using var replacement = new DtxService(transport, 4);
        await replacement.SendKeyedMessageAsync(new Dictionary<string, object> { ["test"] = 1L }, timeout.Token);
    }

    [Fact]
    public void TunnelListingsFilterInvalidPortsAndEncodeBridgeAddresses()
    {
        var json = """{"a+b":[{"tunnel-address":"fd00::1","tunnel-port":50000,"interface":"test"},{"tunnel-address":"::1","tunnel-port":65536}]}""";
        var device = Assert.Single(TunnelDaemonClient.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(50000, device.Port);
        var daemon = new TunnelDaemonClient(new Uri("https://example.test:8443"));
        var uri = daemon.BridgeUri(device, 1234);
        Assert.Equal("wss", uri.Scheme);
        Assert.Equal(8443, uri.Port);
        Assert.Contains("udid=a%2Bb", uri.Query);
        Assert.Contains("port=1234", uri.Query);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingInstallPrependsMetadataAndPreservesContents(bool unpackaged)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string app = root.CreateSubdirectory("App.app").FullName;
            byte[] data = Encoding.UTF8.GetBytes("123456789");
            File.WriteAllBytes(Path.Combine(app, "Info.plist"), data);
            string package = Path.Combine(root.FullName, "test.ipa");
            if (!unpackaged)
            {
                using var file = ZipFile.Open(package, ZipArchiveMode.Create);
                using var entry = file.CreateEntry("Payload/App.app/Info.plist").Open();
                entry.Write(data);
            }
            var duplex = new Duplex(await Frames(new PlistDictionary { ["Status"] = "DataComplete" }));
            await using var service = new StreamingZipConduitClient(duplex);
            await service.InstallAsync(unpackaged ? app : package);
            var bytes = duplex.Output;
            bytes.Position = 0;
            var setup = (await new PlistServiceWire(bytes).ReceiveAsync(default)).AsDictionary();
            Assert.Equal(unpackaged ? "Developer" : "Customer", setup.GetDictionary("InstallOptionsDictionary")!.GetString("PackageType"));
            using var reader = new BinaryReader(bytes);
            var names = new List<string>();
            while (reader.ReadUInt32() == 0x04034b50u)
            {
                reader.ReadBytes(10);
                uint crc = reader.ReadUInt32();
                int size = reader.ReadInt32();
                Assert.Equal(size, reader.ReadInt32());
                int length = reader.ReadUInt16(), extra = reader.ReadUInt16();
                string name = Encoding.UTF8.GetString(reader.ReadBytes(length));
                names.Add(name);
                reader.ReadBytes(extra);
                byte[] contents = reader.ReadBytes(size);
                if (name.EndsWith("/Info.plist"))
                {
                    Assert.Equal(0xcbf43926u, crc);
                    Assert.Equal(data, contents);
                }
                if (name.EndsWith("ZipMetadata.plist"))
                    Assert.Equal(9L, PlistSerializer.Parse(contents).AsDictionary().GetInt64("TotalUncompressedBytes"));
            }
            Assert.Equal("META-INF/", names[0]);
            Assert.Equal("META-INF/com.apple.ZipMetadata.plist", names[1]);
            Assert.Equal("Payload/App.app/Info.plist", names.Last());
            Assert.Equal(bytes.Length, bytes.Position);
            Assert.Equal(new byte[] { 80, 75, 1, 2 }, bytes.ToArray()[^4..]);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("Versions/Current", true)]
    [InlineData("/usr/lib", false)]
    [InlineData("../../Library", false)]
    public async Task StreamedLinksStayRelativeToTheirPackage(string target, bool allowed)
    {
        string package = Path.GetTempFileName();
        try
        {
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Update))
            {
                using (var plist = zip.CreateEntry("Payload/App.app/Info.plist").Open()) plist.Write([1]);
                var link = zip.CreateEntry("Payload/App.app/Framework");
                link.ExternalAttributes = unchecked((int)0xa1ff0000);
                using var stream = link.Open();
                stream.Write(Encoding.UTF8.GetBytes(target));
            }
            var device = new Duplex(await Frames(new PlistDictionary { ["Status"] = "DataComplete" }));
            await using var client = new StreamingZipConduitClient(device);
            if (allowed)
            {
                await client.InstallAsync(package);
                Assert.Contains(target, Encoding.UTF8.GetString(device.Output.ToArray()));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => client.InstallAsync(package));
                Assert.Equal(0, device.Output.Length);
            }
        }
        finally { File.Delete(package); }
    }

    [Fact]
    public async Task AsrValidatesRangesBeforeTransmittingPayloadAndNegotiatedChecksum()
    {
        static byte[] Frame(PlistDictionary message) => [..PlistSerializer.WriteXml(message), 10];
        byte[] start = Frame(new() { ["Command"] = "Initiate", ["Checksum Chunks"] = true });
        byte[] Read(long offset) => Frame(new() { ["Command"] = "OOBData", ["OOB Offset"] = offset, ["OOB Length"] = 2 });
        byte[] image = [11, 12, 13, 14];
        using var inbound = new Duplex([..start, ..Read(1), ..Frame(new() { ["Command"] = "Payload" })]);
        await AppleSoftwareRestore.TransferAsync(inbound, new MemoryStream(image));
        byte[] tail = [12, 13, ..image, ..SHA1.HashData(image)];
        var output = inbound.Output.ToArray();
        Assert.Equal(tail, output[^tail.Length..]);
        Assert.Equal(4, PlistSerializer.Parse(output[..^tail.Length]).AsDictionary().GetDictionary("Payload")!.GetInt64("Size"));
        using var invalid = new Duplex([..start, ..Read(long.MaxValue)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => AppleSoftwareRestore.TransferAsync(invalid, new MemoryStream(image)));
    }
}
