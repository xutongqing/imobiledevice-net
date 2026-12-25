namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using Xunit;

public partial class DeviceDiscoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectTransportSetsKeepAlive(bool enabled)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        await using var stream = (NetworkStream)await TcpTransport.ConnectAsync("127.0.0.1", port, default, enabled);
        using var peer = await listener.AcceptTcpClientAsync();
        Assert.Equal(enabled, (int)stream.Socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)! != 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WirelessReconnectionRetainsPortAndRejectsReassignedAddressBeforeLogin(bool changed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        async Task ServeAsync()
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var peer = await listener.AcceptTcpClientAsync(ct);
                bool reject = attempt == 1 && changed;
                await ExchangeAsync(peer, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
                await ExchangeAsync(peer, false, "GetValue", new() { ["Value"] = reject ? "OTHER" : "AB-CD" }, ct);
                if (reject)
                {
                    Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], ct));
                    return;
                }
                await ExchangeAsync(peer, false, "StartSession", new() { ["SessionID"] = $"session-{attempt}" }, ct);
                if (attempt == 0)
                {
                    await ExchangeAsync(peer, false, "GetValue", new() { ["Error"] = "InvalidConnection" }, ct);
                    continue;
                }
                var check = await ExchangeAsync(peer, false, "GetValue", new() { ["Value"] = "abcd" }, ct);
                Assert.Equal("UniqueDeviceID", check.GetString("Key"));
                var query = await ExchangeAsync(peer, false, "GetValue", new() { ["Value"] = "phone" }, ct);
                Assert.Equal("DeviceName", query.GetString("Key"));
                await ExchangeAsync(peer, false, "StopSession", new(), ct);
            }
        }
        async Task UseAsync()
        {
            await using var client = await LockdownClient.ConnectTcpWithRetryAsync("127.0.0.1", "abcd", Credentials,
                port, FastRetry, ct);
            if (changed)
            {
                var ex = await Assert.ThrowsAsync<LockdownException>(() => client.GetDeviceNameAsync(ct));
                Assert.Equal("DeviceMismatch", ex.ErrorCode);
                Assert.True(client.IsTransportFaulted);
                Assert.Null(client.SessionId);
            }
            else
            {
                Assert.Equal("phone", await client.GetDeviceNameAsync(ct));
                Assert.Equal("session-1", client.SessionId);
            }
        }
        await Task.WhenAll(ServeAsync(), UseAsync());
    }
}
