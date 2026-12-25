namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectMobdev2ReadsOnlyTheSelectedPairingFromMux(bool identifyFirst)
    {
        using var phone = new TcpListener(IPAddress.Loopback, 0);
        phone.Start();
        var port = ((IPEndPoint)phone.LocalEndpoint).Port;
        var empty = Directory.CreateTempSubdirectory();
        try
        {
            await WithDaemonAsync(async (listener, ct) =>
            {
                async Task<TcpClient> IdentifyAsync()
                {
                    var endpoint = await phone.AcceptTcpClientAsync(ct);
                    await ExchangeAsync(endpoint, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
                    await ExchangeAsync(endpoint, false, "GetValue", new() { ["Value"] = "AB-CD" }, ct);
                    return endpoint;
                }
                if (identifyFirst) (await IdentifyAsync()).Dispose();
                using var socket = await listener.AcceptTcpClientAsync(ct);
                var request = await ExchangeAsync(socket, true, "ReadPairRecord",
                    new() { ["PairRecordData"] = PlistSerializer.WriteBinary(Credentials.ToPlist()) }, ct);
                Assert.Equal("AB-CD", request.GetString("PairRecordID"));
                using var device = await IdentifyAsync();
                await ExchangeAsync(device, false, "StartSession", new() { ["SessionID"] = "direct" }, ct);
                await ExchangeAsync(device, false, "StopSession", new(), ct);
            }, async (mux, ct) =>
            {
                string[] selection = identifyFirst ? [] : ["--udid", "AB-CD"];
                var args = new Tools.Arguments(["lockdown", "info", "--mobdev2-host", $"127.0.0.1:{port}", .. selection]);
                await using var phone = await Tools.Program.MobdevAsync(args, mux, new(empty.FullName, empty.FullName), ct);
                Assert.Equal("direct", phone.SessionId);
            });
        }
        finally { empty.Delete(true); }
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PairedTcpUsesSavedCredentialsOrPromptsOnlyOnce(bool saved)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            if (saved) await File.WriteAllBytesAsync(Path.Combine(root.FullName, "AB-CD.plist"),
                PlistSerializer.WriteBinary(Credentials.ToPlist()), ct);
            int prompts = 0;
            var options = new WirelessPairingOptions(new RemotePairing.WirelessPairingCrypto(),
                _ => { prompts++; throw new OperationCanceledException("User declined the PIN dialog."); });
            var open = LockdownClient.ConnectPairedTcpAsync("127.0.0.1", "abcd", options, port,
                new(Path.Combine(root.FullName, "system"), root.FullName), cancellationToken: ct);
            using var peer = await listener.AcceptTcpClientAsync(ct);
            await ExchangeAsync(peer, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
            await ExchangeAsync(peer, false, "GetValue", new() { ["Value"] = "AB-CD" }, ct);
            if (saved)
            {
                var login = await ExchangeAsync(peer, false, "StartSession", new() { ["SessionID"] = "known" }, ct);
                Assert.Equal(Credentials.HostId, login.GetString("HostID"));
                var client = await open;
                Assert.Equal("known", client.SessionId);
                var close = client.DisposeAsync();
                await ExchangeAsync(peer, false, "StopSession", new(), ct);
                await close;
                Assert.Equal(0, prompts);
            }
            else
            {
                await ExchangeAsync(peer, false, "CUPairingCreate", new() { ["ExtendedResponse"] =
                    new PlistDictionary { ["Payload"] = new byte[] { 6, 1, 2 } } }, ct);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
                Assert.Equal(1, prompts);
                Assert.Empty(root.GetFiles());
                Assert.False(listener.Pending());
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RevocationDuringReconnectDiscardsTheOldLogin()
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            using (var first = await listener.AcceptTcpClientAsync(ct))
            {
                await LoginAsync(first, 1, ct);
                await ExchangeAsync(first, false, "GetValue", new() { ["Error"] = "SessionInactive" }, ct);
            }
            await ListAsync(listener, new() { Route(2, "abcd", "USB") }, ct);
            using var next = await listener.AcceptTcpClientAsync(ct);
            await ExchangeAsync(next, true, "Connect", Result(0), ct);
            await ExchangeAsync(next, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
            await ExchangeAsync(next, false, "StartSession", new() { ["Error"] = "InvalidHostID" }, ct);
        }, async (mux, ct) =>
        {
            await using var phone = await LockdownClient.ConnectAsync(mux, Original, pairRecord: Credentials, cancellationToken: ct);
            var ex = await Assert.ThrowsAsync<LockdownException>(() => phone.GetDeviceNameAsync(ct));
            Assert.Equal("InvalidHostID", ex.ErrorCode);
            Assert.Null(phone.PairRecord);
            Assert.Null(phone.SessionId);
            Assert.True(phone.IsTransportFaulted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => phone.ReconnectAsync(ct));
        });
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
