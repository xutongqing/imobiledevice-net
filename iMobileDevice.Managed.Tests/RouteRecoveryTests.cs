namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public partial class CoreDeviceCommandTests
{
    [Fact]
    public void OnlyBoundWirelessAliasesCanPinPhysicalPhones()
    {
        var endpoint = new PairedRemoteEndpoint("example", 1, "REMOTE-RECORD") { SavedUdid = "PHONE-A" };
        var args = new Arguments(["syslog","live","--remotepairing","--udid","REMOTE-RECORD"]);
        args.EnableReconnect();
        Assert.Throws<InvalidDataException>(() => Tools.Program.ConfirmWirelessIdentity(args, endpoint, "PHONE-B"));
        Assert.Throws<InvalidDataException>(() => Tools.Program.ConfirmWirelessIdentity(args, endpoint with { SavedUdid = null }, "PHONE-A"));
        Tools.Program.ConfirmWirelessIdentity(args, endpoint, "PHONE-A");
        Assert.Equal("PHONE-A", args.Value("--udid"));
        Assert.Throws<InvalidDataException>(() => Tools.Program.ConfirmWirelessIdentity(args, endpoint with { SavedUdid = "PHONE-B" }, "PHONE-B"));
    }

    [Fact]
    public void WirelessWriteUsesVerifiedIdentityButEraseStillRequiresExplicitPhysicalUdid()
    {
        var endpoint = new PairedRemoteEndpoint("example", 1, "REMOTE-RECORD") { SavedUdid = "PHONE-A" };
        var write = new Arguments(["afc","push","source","dest","--remotepairing","--udid","REMOTE-RECORD"]);
        Tools.Program.ConfirmWirelessIdentity(write, endpoint, "PHONE-A");
        Assert.Equal("PHONE-A", write.Value("--udid"));
        var erase = new Arguments(["profile","erase-device","--confirm-erase","--remotepairing"]);
        Tools.Program.ConfirmWirelessIdentity(erase, endpoint, "PHONE-A");
        Assert.False(erase.Has("--udid"));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(erase, []));
    }

    [Theory]
    [InlineData("PHONE-A", "PHONE-A", null, true, true)]
    [InlineData("REMOTE-RECORD", "REMOTE-RECORD", "PHONE-A", false, true)]
    [InlineData("PHONE-A", "remoterecord", "PHONE-A", false, true)]
    [InlineData("REMOTE-RECORD", "PHONE-A", "PHONE-A", true, true)]
    [InlineData("REMOTE-RECORD", "REMOTE-RECORD", null, false, false)]
    [InlineData("REMOTE-RECORD", "REMOTE-RECORD", "PHONE-B", false, false)]
    public async Task TunnelSelectionRecoversFromHandshakeEofAndChecksLocalBinding(
        string key, string selector, string? saved, bool failFirst, bool success)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cancel.Token;
        var folder = Directory.CreateTempSubdirectory();
        static TcpListener Listen()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return listener;
        }
        static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
        using var web = Listen();
        using var first = Listen();
        using var second = Listen();
        async Task DirectoryServer()
        {
            using var http = await web.AcceptTcpClientAsync(ct);
            var stream = http.GetStream();
            using var reader = new StreamReader(stream);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }
            Map Route(TcpListener t) => new() { ["tunnel-address"] = "127.0.0.1", ["tunnel-port"] = Port(t),
                ["device-info"] = new Map { ["udid"] = "PHONE-A" } };
            var body = JsonSerializer.Serialize(new Map { [key] = new[] { Route(first), Route(second) } });
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), ct);
        }
        int hits = 0;
        async Task Serve(TcpListener listener, bool eof)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                Interlocked.Increment(ref hits);
                var stream = client.GetStream();
                await Handshake(stream, ct);
                if (eof) client.Client.Shutdown(SocketShutdown.Send);
                else await Send(stream, 1, new() { ["Properties"] = new Map { ["UniqueDeviceID"] = "PHONE-A" }, ["Services"] = new Map() }, ct);
                await stream.CopyToAsync(Stream.Null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        var servers = Task.WhenAll(DirectoryServer(), Serve(first, failFirst), Serve(second, false));
        try
        {
            if (saved != null)
                await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "remote_REMOTE-RECORD.plist"),
                    PlistSerializer.WriteXml(new PlistDictionary { ["peer_udid"] = saved }), ct);
            var daemon = new TunnelDaemonClient(new Uri($"http://127.0.0.1:{Port(web)}/")) { PairingFolder = folder.FullName };
            if (!success)
                await Assert.ThrowsAsync<IOException>(() => daemon.GetDeviceAsync(selector, ct));
            else
            {
                await using var phone = await daemon.GetDeviceAsync(selector, ct);
                Assert.Equal("PHONE-A", phone.UniqueDeviceId);
                Assert.Equal(failFirst ? 2 : 1, hits);
            }
        }
        finally
        {
            cancel.Cancel();
            folder.Delete(true);
            await servers;
        }
    }
}
