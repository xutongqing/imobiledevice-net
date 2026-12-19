namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public class TunnelDirectoryTests
{
    [Fact]
    public async Task DiscoverySkipsMismatchedDeviceAndOpensAdvertisedStorageService()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var daemon = new TunnelDaemonClient(new Uri($"http://127.0.0.1:{port}/"));
        var discovery = daemon.GetDevicesAsync(token: ct);
        using (var http = await listener.AcceptTcpClientAsync(ct))
        {
            var data = http.GetStream();
            using var reader = new StreamReader(data);
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            string json = $$"""{"wrong":[{"tunnel-address":"127.0.0.1","tunnel-port":{{port}}}],"fixture":[{"tunnel-address":"127.0.0.1","tunnel-port":{{port}}}]}""";
            await data.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}"), ct);
        }

        async Task Send(Stream stream, Map body, uint channel)
        {
            byte[] bytes = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.DataFlag, 1, body);
            byte[] header = new byte[9];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length << 8);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5), channel);
            await stream.WriteAsync(header, ct);
            await stream.WriteAsync(bytes, ct);
        }
        async Task<TcpClient> Handshake()
        {
            var rsd = await listener.AcceptTcpClientAsync(ct);
            await rsd.GetStream().ReadExactlyAsync(new byte[24], ct);
            await Send(rsd.GetStream(), new Map { ["Properties"] = new Map { ["UniqueDeviceID"] = "fixture" },
                ["Services"] = new Map { [StorageMounterBridgeClient.ServiceName] = new Map { ["Port"] = port.ToString() } } }, 3);
            return rsd;
        }
        using var wrong = await Handshake();
        using var right = await Handshake();
        await using var client = Assert.Single(await discovery);
        Assert.Equal("fixture", client.UniqueDeviceId);
        Assert.False(client.IsInProcessTunnel);
        Assert.Null(client.IsRemoteWebInspectorEnabled);
        client.AuxiliaryMetadata["com.apple.WebInspector"] = new PlistDictionary { ["EnableRemoteInspection"] = true };
        Assert.True(client.IsRemoteWebInspectorEnabled);
        await using var bridge = await StorageMounterBridgeClient.ConnectAsync(client, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var connection = peer.GetStream();
        await connection.ReadExactlyAsync(new byte[24], ct);
        var status = bridge.QueryDeveloperModeStatusAsync(ct);
        while (true)
        {
            byte[] header = new byte[9];
            await connection.ReadExactlyAsync(header, ct);
            byte[] payload = new byte[BinaryPrimitives.ReadUInt32BigEndian(header) >> 8];
            await connection.ReadExactlyAsync(payload, ct);
            if (header[3] != 0 || !XpcSerializer.TryParseWrapper(payload, out var message, out _) ||
                message.Body is not Map map || map.GetValueOrDefault("XPCRequestDictionary") is not Map request) continue;
            Assert.Equal("QueryDeveloperModeStatus", request["Command"]);
            break;
        }
        await Send(connection, new Map { ["DeveloperModeStatus"] = true }, 1);
        Assert.True(await status);
        var rejected = bridge.LookupImageAsync("Developer", ct);
        await Send(connection, new Map { ["Error"] = "Denied" }, 1);
        await Assert.ThrowsAsync<IOException>(() => rejected);
    }
}
