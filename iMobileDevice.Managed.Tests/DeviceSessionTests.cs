namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using Xunit;

public partial class DeviceDiscoveryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("abcd")]
    public async Task BonjourDeduplicatesDevicesAndChecksRequestedIdBeforeLogin(string? udid)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        var service = new BonjourServiceRecord(BonjourServiceTypes.Mobdev2, "aa@phone", "phone.local", port,
            [new(IPAddress.Loopback, port)], new Dictionary<string, string?>(), null);
        async Task ServeAsync()
        {
            foreach (var id in udid == null ? new[] { "aB-cd" } : new[] { "OTHER", "ABCD" })
            {
                using var peer = await listener.AcceptTcpClientAsync(ct);
                await ExchangeAsync(peer, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
                await ExchangeAsync(peer, false, "GetValue", new() { ["Value"] = id }, ct);
                if (id == "OTHER") Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], ct));
                else
                {
                    await ExchangeAsync(peer, false, "StartSession", new() { ["SessionID"] = "test" }, ct);
                    await ExchangeAsync(peer, false, "StopSession", new(), ct);
                }
            }
        }
        var server = ServeAsync();
        int seen = 0;
        await foreach (var (_, client) in BonjourClient.OpenMobdev2Async([service, service], [Credentials], udid, true, null, ct))
        {
            await using var close = client;
            Assert.Equal("ABCD", client.Device.SerialNumber.Replace("-", "").ToUpperInvariant());
            seen++;
        }
        Assert.Equal(1, seen);
        await server;
    }

    [Fact]
    public async Task OptInPairingNeverPromptsOrRetriesAgainstAnotherDevice()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var options = new WirelessPairingOptions(new RemotePairing.WirelessPairingCrypto(),
            _ => throw new InvalidOperationException("Unexpected PIN prompt."));
        var open = LockdownClient.ConnectPairedTcpAsync("127.0.0.1", "abcd", options, port, new(path, path), cancellationToken: ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        await ExchangeAsync(peer, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
        await ExchangeAsync(peer, false, "GetValue", new() { ["Value"] = "other" }, ct);
        var error = await Assert.ThrowsAsync<LockdownException>(() => open);
        Assert.Equal("DeviceMismatch", error.ErrorCode);
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], ct));
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task MissingRecordDoesNotStartPairingByDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var ex = await Assert.ThrowsAsync<LockdownException>(() =>
            LockdownClient.ConnectPairedTcpAsync("127.0.0.1", "abcd", store: new(path, path)));
        Assert.Equal("InvalidHostID", ex.ErrorCode);
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("InvalidHostID", true)]
    [InlineData("PasswordProtected", false)]
    public async Task RevocationClearsCredentialsButALockScreenDoesNot(string error, bool revoked)
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            using var peer = await listener.AcceptTcpClientAsync(ct);
            await LoginAsync(peer, 1, ct);
            await ExchangeAsync(peer, false, "GetValue", new() { ["Error"] = error }, ct);
            if (!revoked) await ExchangeAsync(peer, false, "StopSession", new(), ct);
        }, async (mux, ct) =>
        {
            await using var device = await LockdownClient.ConnectAsync(mux, Original, pairRecord: Credentials, cancellationToken: ct);
            Assert.Equal(error, (await Assert.ThrowsAsync<LockdownException>(() => device.GetDeviceNameAsync(ct))).ErrorCode);
            Assert.Equal(revoked, device.IsTransportFaulted);
            Assert.Equal(revoked, device.PairRecord == null);
            Assert.Equal(revoked, device.SessionId == null);
        });
    }

    [Fact]
    public async Task ServiceReportsOnlyActualEofAndOwnsTheConnection()
    {
        using var wire = new MemoryStream([7]);
        await using var service = new LockdownService("test", wire);
        Assert.Equal(0, await service.ReadAsync(Memory<byte>.Empty));
        Assert.False(service.Disconnected.IsCompleted);
        Assert.Equal(7, service.ReadByte());
        Assert.Equal(-1, service.ReadByte());
        Assert.True(service.Disconnected.IsCompletedSuccessfully);
        Assert.Null(service.DisconnectError);
        await service.DisposeAsync();
        Assert.False(wire.CanRead);
    }
}
