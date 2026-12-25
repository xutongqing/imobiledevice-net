namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Tools;
using Xunit;
using static iMobileDevice.Tools.QuicNative;

public class QuicTests
{
    [Fact]
    public void OnlyCompleteTunnelDatagramsAreDelivered()
    {
        var packet = new byte[41];
        packet[0] = 0x60;
        Assert.False(QuicPacketStream.ValidPacket(packet));
        packet[5] = 1;
        Assert.True(QuicPacketStream.ValidPacket(packet));
        packet[0] = 0x45;
        Assert.False(QuicPacketStream.ValidPacket(packet));
        Assert.False(QuicPacketStream.ValidPacket([]));
    }

    [DllImport("quiche", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint quiche_accept(byte[] id, nuint length, nint original, nuint originalLength, nint local, int localSize,
        nint peer, int peerSize, nint config);

    [QuicheFact]
    public async Task NativeQuicStreamAndDatagramsOnLoopback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var key = RSA.Create(2048);
        nint config = quiche_config_new(1);
        var hash = QuicPacketStream.Configure(config, key);
        using var client = RSA.Create(2048);
        await using var stream = new QuicPacketStream((IPEndPoint)server.LocalEndPoint!, client, hash, idleMilliseconds: 1500);
        var peer = Task.Run(() => Echo(server, config, timeout.Token));
        try
        {
            var opening = CoreDeviceProxyClient.OpenAsync(stream, timeout.Token, 1420);
            if (await Task.WhenAny(peer, opening) == peer) await peer;
            await using var proxy = await opening;
            Assert.Equal(1234, proxy.Parameters.ServerRsdPort);
            // More than one negotiated idle period: the keepalive must preserve the session.
            await Task.Delay(1800, timeout.Token);
            var packet = new byte[1420];
            packet[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), 1380);
            await proxy.WritePacketAsync(packet, timeout.Token);
            Assert.Equal(packet, await proxy.ReadPacketAsync(timeout.Token));
        }
        finally
        {
            timeout.Cancel();
            try { await peer; }
            finally { quiche_config_free(config); }
        }
    }

    private static void Echo(Socket socket, nint config, CancellationToken token)
    {
        var data = new byte[65536];
        while (!socket.Poll(10000, SelectMode.SelectRead)) if (token.IsCancellationRequested) return;
        EndPoint peer = new IPEndPoint(IPAddress.Any, 0);
        int size = socket.ReceiveFrom(data, ref peer);
        using var local = new Address(socket.LocalEndPoint!);
        using var remote = new Address(peer);
        var info = new ReceiveInfo { From = remote.Value, FromSize = remote.Length, To = local.Value, ToSize = local.Length };
        nint buffer = Marshal.AllocHGlobal(512);
        var conn = quiche_accept(data[6..(6 + data[5])], data[5], 0, 0, local.Value, local.Length, remote.Value, remote.Length, config);
        try
        {
            Assert.NotEqual(0, conn);
            while (!token.IsCancellationRequested)
            {
                if (size > 0) Assert.True(quiche_conn_recv(conn, data, (nuint)size, ref info) >= -1);
                if (quiche_conn_stream_readable(conn, 0) != 0)
                {
                    int read = (int)quiche_conn_stream_recv(conn, 0, data, 65536, out _, out _);
                    Assert.Contains("\"mtu\":1420", Encoding.UTF8.GetString(data, 10, read - 10));
                    byte[] json = """{"clientParameters":{"address":"fd00::2","mtu":1420},"serverAddress":"fd00::1","serverRSDPort":1234}"""u8.ToArray();
                    byte[] reply = [.. "CDTunnel"u8, 0, (byte)json.Length, .. json];
                    Assert.Equal(reply.Length, (int)quiche_conn_stream_send(conn, 0, reply, (nuint)reply.Length, 1, out _));
                }
                int count;
                while ((count = (int)quiche_conn_dgram_recv(conn, data, 65536)) > 0)
                    if (data[0] == 0x60) Assert.True(quiche_conn_dgram_send(conn, data, (nuint)count) >= 0);
                while ((count = (int)quiche_conn_send(conn, data, 65536, buffer)) > 0)
                    socket.SendTo(data, count, SocketFlags.None, peer);
                size = socket.Poll(5000, SelectMode.SelectRead) ? socket.ReceiveFrom(data, ref peer) : 0;
                if (quiche_conn_timeout_as_millis(conn) == 0) quiche_conn_on_timeout(conn);
            }
        }
        finally { quiche_conn_free(conn); Marshal.FreeHGlobal(buffer); }
    }
}
