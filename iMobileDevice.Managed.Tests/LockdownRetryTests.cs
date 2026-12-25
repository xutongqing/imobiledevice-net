namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;

public partial class DeviceDiscoveryTests
{
    private static readonly LockdownRetryOptions FastRetry = new() { RetryDelay = TimeSpan.Zero };

    [Fact]
    public async Task RetriesByUdidAfterRemovalAndRefusedPort()
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            await ListAsync(listener, new() { Route(3, "AB-CD", "Network"), Route(7, "OTHER", "USB") }, ct);
            await ListAsync(listener, new() { Route(4, "AB-CD", "USB") }, ct);
            using (var gone = await listener.AcceptTcpClientAsync(ct))
                Assert.Equal(4L, (await ExchangeAsync(gone, true, "Connect", Result(3), ct)).GetInt64("DeviceID"));
            await ListAsync(listener, new() { Route(4, "OTHER", "USB"), Route(8, "AB-CD", "USB") }, ct);
            using var fresh = await listener.AcceptTcpClientAsync(ct);
            Assert.Equal(8L, (await ExchangeAsync(fresh, true, "Connect", Result(0), ct)).GetInt64("DeviceID"));
        }, async (mux, ct) =>
        {
            await using var device = await LockdownClient.ConnectWithRetryAsync("abcd", mux, options: FastRetry,
                handshake: false, cancellationToken: ct);
            Assert.Equal(8, device.Device.DeviceId);
        });
    }

    [Fact]
    public async Task MissingDeviceRetryIsBounded()
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            await ListAsync(listener, new(), ct);
            await ListAsync(listener, new(), ct);
        }, async (mux, ct) =>
        {
            var ex = await Assert.ThrowsAsync<LockdownException>(() => LockdownClient.ConnectWithRetryAsync("target",
                mux, options: FastRetry with { MaxAttempts = 2 }, cancellationToken: ct));
            Assert.Equal("DeviceNotFound", ex.ErrorCode);
        });
    }

    [Fact]
    public async Task TrustFailuresAndCallerCancellationAreNeverRetried()
    {
        int attempts = 0;
        Task<LockdownClient> Reject(CancellationToken _)
        {
            attempts++;
            throw new LockdownException("trust denied", "InvalidHostID");
        }
        await Assert.ThrowsAsync<LockdownException>(() => FastRetry.RunAsync(Reject, default));
        Assert.Equal(1, attempts);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FastRetry.RunAsync(_ =>
        {
            attempts++;
            stop.Cancel();
            throw new EndOfStreamException();
        }, stop.Token));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task AbruptTlsDisconnectIsRetriedButLocalIoAndTrustErrorsAreNot()
    {
        int attempts = 0;
        var eof = new IOException("Unexpected TLS EOF");
        var error = await Assert.ThrowsAsync<LockdownHandshakeIOException>(() => FastRetry.RunAsync(_ =>
        {
            attempts++;
            throw new LockdownHandshakeIOException(eof);
        }, default));
        Assert.Same(eof, error.InnerException);
        Assert.Equal(FastRetry.MaxAttempts, attempts);
        Assert.False(LockdownRetryOptions.IsTransient(new IOException("Pairing file unavailable")));
        Assert.False(LockdownRetryOptions.IsTransient(new System.Security.Authentication.AuthenticationException()));
    }

    [Fact]
    public async Task DeadlineIsNotCallerCancellation()
    {
        int attempts = 0;
        var policy = FastRetry with { MaxAttempts = 2, AttemptTimeout = TimeSpan.FromMilliseconds(30) };
        await Assert.ThrowsAsync<TimeoutException>(() => policy.RunAsync(async ct =>
        {
            attempts++;
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }, default));
        Assert.Equal(2, attempts);
    }
}
