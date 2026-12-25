namespace iMobileDevice.Managed.Tests;

using System.Net.Sockets;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;

public partial class DeviceDiscoveryTests
{
    private static readonly PairRecord Credentials = new()
    {
        HostId = "test-host", SystemBuid = "test-system", HostCertificate = [], HostPrivateKey = [],
        RootCertificate = [], RootPrivateKey = [], DeviceCertificate = []
    };
    private static readonly UsbmuxdDeviceInfo Original = new(1, "AB-CD", 0, UsbmuxdConnectionType.Usb);

    private static async Task LoginAsync(TcpClient peer, int id, CancellationToken ct)
    {
        Assert.Equal((long)id, (await ExchangeAsync(peer, true, "Connect", Result(0), ct)).GetInt64("DeviceID"));
        await ExchangeAsync(peer, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
        var request = await ExchangeAsync(peer, false, "StartSession", new() { ["SessionID"] = $"session-{id}" }, ct);
        Assert.Equal(Credentials.HostId, request.GetString("HostID"));
    }

    [Theory]
    [InlineData("SessionInactive", "abcd")]
    [InlineData("InvalidConnection", "other")]
    [InlineData(null, "ab-cd")]
    public async Task PairedReadReopensSameIdentityAndOnlyThenReplays(string? error, string identity)
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            using (var first = await listener.AcceptTcpClientAsync(ct))
            {
                await LoginAsync(first, 1, ct);
                if (error != null) await ExchangeAsync(first, false, "GetValue", new() { ["Error"] = error }, ct);
                else await first.GetStream().ReadExactlyAsync(new byte[4], ct);
            }
            await ListAsync(listener, new() { Route(1, "OTHER", "USB"), Route(8, "abcd", "USB") }, ct);
            using var next = await listener.AcceptTcpClientAsync(ct);
            await LoginAsync(next, 8, ct);
            var probe = await ExchangeAsync(next, false, "GetValue", new() { ["Value"] = identity }, ct);
            Assert.Equal("UniqueDeviceID", probe.GetString("Key"));
            if (identity != "other")
            {
                var replay = await ExchangeAsync(next, false, "GetValue", new() { ["Value"] = "phone" }, ct);
                Assert.Equal("DeviceName", replay.GetString("Key"));
            }
            await ExchangeAsync(next, false, "StopSession", new(), ct);
        }, async (mux, ct) =>
        {
            await using var device = await LockdownClient.ConnectAsync(mux, Original, pairRecord: Credentials, cancellationToken: ct);
            if (identity == "other")
            {
                var ex = await Assert.ThrowsAsync<LockdownException>(() => device.GetDeviceNameAsync(ct));
                Assert.Equal("DeviceMismatch", ex.ErrorCode);
                return;
            }
            Assert.Equal("phone", await device.GetDeviceNameAsync(ct));
            Assert.Equal(8, device.Device.DeviceId);
            Assert.Equal("AB-CD", device.Device.SerialNumber);
            Assert.Equal("session-8", device.SessionId);
        });
    }

    [Theory]
    [InlineData("SetValue")]
    [InlineData("StartService")]
    public async Task FailedMutationsAndServiceStartsAreNotReplayed(string operation)
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            using var peer = await listener.AcceptTcpClientAsync(ct);
            await LoginAsync(peer, 1, ct);
            await ExchangeAsync(peer, false, operation, new() { ["Error"] = "SessionInactive" }, ct);
            await ExchangeAsync(peer, false, "StopSession", new(), ct);
            Assert.False(listener.Pending());
        }, async (mux, ct) =>
        {
            await using var device = await LockdownClient.ConnectAsync(mux, Original, pairRecord: Credentials, cancellationToken: ct);
            var ex = await Assert.ThrowsAsync<LockdownException>(() => operation == "SetValue"
                ? device.SetDeviceNameAsync("example", ct) : device.StartServiceAsync("example", cancellationToken: ct));
            Assert.Equal("SessionInactive", ex.ErrorCode);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadRecoveryHonorsOptOutAndReplaysAtMostOnce(bool enabled)
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            using var first = await listener.AcceptTcpClientAsync(ct);
            await LoginAsync(first, 1, ct);
            await ExchangeAsync(first, false, "GetValue", new() { ["Error"] = "SessionInactive" }, ct);
            if (!enabled)
            {
                await ExchangeAsync(first, false, "StopSession", new(), ct);
                return;
            }
            await ListAsync(listener, new() { Route(2, "AB-CD", "USB") }, ct);
            using var second = await listener.AcceptTcpClientAsync(ct);
            await LoginAsync(second, 2, ct);
            await ExchangeAsync(second, false, "GetValue", new() { ["Value"] = "AB-CD" }, ct);
            await ExchangeAsync(second, false, "GetValue", new() { ["Error"] = "SessionInactive" }, ct);
            await ExchangeAsync(second, false, "StopSession", new(), ct);
        }, async (mux, ct) =>
        {
            await using var client = await LockdownClient.ConnectAsync(mux, Original, pairRecord: Credentials, cancellationToken: ct);
            client.RetryOptions = FastRetry with { ReconnectOnRead = enabled };
            var error = await Assert.ThrowsAsync<LockdownException>(() => client.GetDeviceNameAsync(ct));
            Assert.Equal("SessionInactive", error.ErrorCode);
            Assert.Equal(enabled ? 2 : 1, client.Device.DeviceId);
        });
    }
}
