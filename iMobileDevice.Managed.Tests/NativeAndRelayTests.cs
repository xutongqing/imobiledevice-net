namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using iMobileDevice.Tools;
using iMobileDevice.Managed.Tunnel;
using Xunit;

public class NativeAndRelayTests
{
    [Fact]
    public void NativeSelectionIsBoundToTheDeviceInterfaceAndAddress()
    {
        string table = "fe80::1%anri0 aa anri0 permanent R\nfe80::2%anri0 bb anri0 2s R\nfe80::3%en0 dd en0 2s R";
        Assert.Equal("fe80::2%anri0", Assert.Single(NativeRemotedTunnel.Neighbors(table, "anri0")));
        string sample = "tcp6 fd00::2.123<->fd00::1.54321,utun3\ntcp6 fd00::2.42<->fd00::8.42,utun3";
        Assert.Equal(54321, Assert.Single(NativeRemotedTunnel.Ports(sample, IPAddress.Parse("fd00::1"))));
    }

    [Fact]
    public void NativeUsbDiscoveryOnlyUsesAnEstablishedRsdPeerOnTheSelectedInterface()
    {
        const string sample = """
            tcp6 fe80::1%anri0.41000<->fe80::2%anri0.58783,anri0,Established,
            tcp6 fe80::1%anri0.41001<->fe80::3%en0.58783,anri0,Established,
            tcp6 fe80::1%anri0.41002<->fe80::4%anri0.58783,en0,Established,
            tcp6 fe80::1%anri0.41003<->fe80::5%anri0.58783,anri0,TimeWait,
            tcp6 fe80::1%anri0.58783<->fe80::6%anri0.41004,anri0,Established,
            tcp6 fe80::1%anri0.41005<->fd00::7%anri0.58783,anri0,Established,
            tcp6 fe80::1%anri0.58783<->*.*,anri0,Listen,
            """;
        Assert.Equal("fe80::2%anri0", Assert.Single(NativeRemotedTunnel.ConnectedUsbPeers(sample, "anri0")));
        Assert.Empty(NativeRemotedTunnel.ConnectedUsbPeers(sample, "anri1"));
    }

    [Fact]
    public void WebsocketOnlyRoutesToPublishedDevices()
    {
        var rows = new Dictionary<string, TunnelDaemon.Route[]> { ["abc"] =
            [new("abc", "fd00::1", 42, "test", null, null, (_, _) => throw new NotSupportedException())] };
        Assert.Null(TunnelDaemon.Resolve("other", null, "80", rows));
        Assert.Null(TunnelDaemon.Resolve("abc", "::1", "80", rows));
        Assert.Null(TunnelDaemon.Resolve("abc", null, "65536", rows));
        Assert.Equal(42, TunnelDaemon.Resolve("abc", null, null, rows)!.Value.Port);
        Assert.Equal(80, TunnelDaemon.Resolve("abc", null, "80", rows)!.Value.Port);
    }

    [Fact]
    public async Task WebsocketBridgeCopiesBothDirectionsAndCloses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient();
        await client.ConnectAsync(endpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var web = WebSocket.CreateFromStream(client.GetStream(), false, null, TimeSpan.Zero);
        using var relay = WebSocket.CreateFromStream(server.GetStream(), true, null, TimeSpan.Zero);
        using var device = new TcpClient();
        await device.ConnectAsync(endpoint, ct);
        using var link = await listener.AcceptTcpClientAsync(ct);
        Task running = TunnelDaemon.RelayAsync(relay, link.GetStream(), ct);
        await web.SendAsync(new byte[] { 1, 2 }, WebSocketMessageType.Binary, true, ct);
        byte[] content = new byte[2];
        await device.GetStream().ReadExactlyAsync(content, ct);
        Assert.Equal(new byte[] { 1, 2 }, content);
        await device.GetStream().WriteAsync(new byte[] { 7 }, ct);
        Assert.Equal(1, (await web.ReceiveAsync(content, ct)).Count);
        Assert.Equal(7, content[0]);
        await web.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct);
        await running.WaitAsync(ct);
    }
}
