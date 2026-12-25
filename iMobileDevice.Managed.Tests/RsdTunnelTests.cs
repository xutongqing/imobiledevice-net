namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemotePairing;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Tunnel;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public partial class CoreDeviceCommandTests
{
    [Fact]
    public void RemotePairingSelectionUsesStoredUdidAndRejectsAmbiguousPeers()
    {
        var device = new PairedRemoteEndpoint("localhost", 123, "peer") { SavedUdid = "ab-cd" };
        var other = new PairedRemoteEndpoint("localhost", 124, "abcd") { SavedUdid = "OTHER" };
        Assert.Equal(device, RemotePairingTransport.Select([other, device], "ABCD"));
        Assert.Throws<IOException>(() => RemotePairingTransport.Select([other], "abcd"));
        Assert.Throws<InvalidDataException>(() => RemotePairingTransport.Select([device, device with { Identifier = "second" }], "abcd"));
    }

    [Fact]
    public async Task TunnelRouteFailureDisposesItsTransportAndIdentityMismatchStopsFallback()
    {
        using var failed = new MemoryStream();
        int calls = 0;
        Task<RsdTunnel> Route(CancellationToken token)
        {
            calls++;
            if (calls == 1)
                return RsdTunnel.AttachAsync("abcd", RsdTransport.Native, failed, _ => throw new IOException(), token);
            throw new LockdownException("different phone", "DeviceMismatch");
        }
        var error = await Assert.ThrowsAsync<LockdownException>(() =>
            RsdTunnel.TryRoutesAsync([Route, Route, Route], TimeSpan.FromSeconds(1), default));
        Assert.Equal("DeviceMismatch", error.ErrorCode);
        Assert.Equal(2, calls);
        Assert.False(failed.CanRead);
    }

    [Fact]
    public async Task CallerCancellationStopsRouteSelection()
    {
        using var cancel = new CancellationTokenSource();
        int count = 0;
        Task<RsdTunnel> Cancel(CancellationToken ct)
        {
            count++;
            cancel.Cancel();
            return Task.FromCanceled<RsdTunnel>(ct);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RsdTunnel.TryRoutesAsync([Cancel, Cancel], TimeSpan.FromSeconds(3), cancel.Token));
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PairedTransportRejectsWrongDeviceAndDuplicateReaders(bool mismatch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var wire = server.GetStream();
        var channel = client.GetStream();
        var open = CoreDeviceProxyClient.OpenPairedTransportAsync(channel, "AB-CD", ct);
        var header = new byte[10];
        await wire.ReadExactlyAsync(header, ct);
        await wire.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(8))], ct);
        var parameters = """{"clientParameters":{"address":"fd00::2","mtu":1400},"serverAddress":"fd00::1","serverRSDPort":1234}"""u8.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), (ushort)parameters.Length);
        await wire.WriteAsync(header, ct);
        await wire.WriteAsync(parameters, ct);
        var proxy = await open;
        Assert.Equal("AB-CD", proxy.RemoteIdentifier);
        if (mismatch)
            await Assert.ThrowsAsync<LockdownException>(() => RsdTunnel.OpenUserspaceAsync("other", proxy, ct));
        else
        {
            await using var tunnel = proxy.StartTcpTunnel();
            Assert.Equal("AB-CD", tunnel.RemoteIdentifier);
            Assert.Throws<InvalidOperationException>(() => proxy.StartTcpTunnel());
            Assert.True(channel.CanRead);
        }
        Assert.False(channel.CanRead);
    }

    [Fact]
    public async Task RsdFallbackValidatesIdentityChecksInAndVendsAppDocuments()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        using var owner = new MemoryStream();
        async Task Device()
        {
            using var control = await listener.AcceptTcpClientAsync(ct);
            await Handshake(control.GetStream(), ct);
            await Send(control.GetStream(), 1, new() { ["Properties"] = new Map { ["UniqueDeviceID"] = "AB-CD" },
                ["Services"] = new Map { [AppContainer.RemoteServiceName] = new Map { ["Port"] = (ulong)port } } }, ct);
            using var service = await listener.AcceptTcpClientAsync(ct);
            var wire = new PlistServiceWire(service.GetStream());
            Assert.Equal("RSDCheckin", (await wire.ReceiveAsync(ct)).AsDictionary().GetString("Request"));
            await wire.SendAsync(new PlistDictionary { ["Request"] = "RSDCheckin" }, ct);
            await wire.SendAsync(new PlistDictionary { ["Request"] = "StartService" }, ct);
            var request = (await wire.ReceiveAsync(ct)).AsDictionary();
            Assert.Equal("VendDocuments", request.GetString("Command"));
            Assert.Equal("test.bundle", request.GetString("Identifier"));
            await wire.SendAsync(new PlistDictionary { ["Status"] = "Complete" }, ct);
            await service.GetStream().CopyToAsync(Stream.Null, ct);
        }
        var server = Device();
        await using (var session = await RsdTunnel.TryRoutesAsync([
            _ => throw new LockdownException("old iOS", "InvalidService"),
            token => RsdTunnel.AttachAsync("abcd", RsdTransport.Native, owner,
                t => RemoteServiceDiscoveryClient.ConnectAsync("127.0.0.1", port, t), token)
        ], TimeSpan.FromSeconds(5), ct))
        {
            Assert.Equal(RsdTransport.Native, session.Transport);
            await using var afc = await AppContainer.OpenAsync(session.Rsd, "test.bundle", cancellationToken: ct);
        }
        await server;
        Assert.False(owner.CanRead);
    }
}
