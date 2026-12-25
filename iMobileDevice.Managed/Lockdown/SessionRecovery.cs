namespace iMobileDevice.Managed.Lockdown;

using iMobileDevice.Managed.Usbmuxd;

public sealed partial class LockdownClient
{
    /// <summary>Reopen an established paired Lockdown session. Open service streams are not resumed.</summary>
    public async Task ReconnectAsync(CancellationToken cancellationToken = default)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await ReconnectLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { ioLock.Release(); }
    }

    private async Task ReconnectLockedAsync(CancellationToken token)
    {
        try { await ReplaceSessionLockedAsync(token).ConfigureAwait(false); }
        catch (LockdownException ex) when (ex.ErrorCode is "InvalidHostID" or "InvalidPairRecord")
        {
            // A replacement client may be the first to observe revocation. Do not retry those credentials.
            InvalidateTrust();
            throw;
        }
    }

    private void InvalidateTrust()
    {
        SessionId = null;
        PairRecord = null;
        transportFaulted = true;
    }

    private async Task ReplaceSessionLockedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (PairRecord is not { } record || string.IsNullOrEmpty(sessionId))
            throw new InvalidOperationException("An established paired Lockdown session is required.");
        var previous = device;
        var expected = UsbmuxdClient.NormalizeUdid(previous.SerialNumber);
        bool requireTls = transport is System.Net.Security.SslStream;
        transportFaulted = true;
        // Closing the stale channel releases the previous device session before starting another.
        await baseStream.DisposeAsync().ConfigureAwait(false);
        await using var replacement = await RetryOptions.RunAsync(async ct =>
        {
            LockdownClient fresh;
            if (networkHost != null)
                fresh = await ConnectTcpCoreAsync(networkHost, networkPort, record, expected, RetryOptions.TcpKeepAlive, ct)
                    .ConfigureAwait(false);
            else
            {
                var route = await usbmuxd.SelectDeviceAsync(previous.SerialNumber, previous.ConnectionType, ct).ConfigureAwait(false)
                    ?? throw new LockdownException("The original device is no longer attached.", "DeviceNotFound");
                fresh = await ConnectAsync(usbmuxd, route, label: label, pairRecord: record, cancellationToken: ct).ConfigureAwait(false);
            }
            try
            {
                if (string.IsNullOrEmpty(fresh.SessionId) || (requireTls && !fresh.IsSslEnabled))
                    throw new LockdownException("The replacement session did not preserve authentication.", "InvalidSession");
                // Never recurse if the identity probe itself is interrupted.
                fresh.RetryOptions = RetryOptions with { ReconnectOnRead = false };
                string? actual = await fresh.GetStringValueAsync("UniqueDeviceID", cancellationToken: ct).ConfigureAwait(false);
                if (!string.Equals(UsbmuxdClient.NormalizeUdid(actual), expected, StringComparison.OrdinalIgnoreCase))
                    throw new LockdownException("The replacement session belongs to a different device.", "DeviceMismatch");
                return fresh;
            }
            catch
            {
                await fresh.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }, token).ConfigureAwait(false);

        // Transfer ownership while holding ioLock. The temporary client releases the old TLS resources.
        (baseStream, replacement.baseStream) = (replacement.baseStream, baseStream);
        (transport, replacement.transport) = (replacement.transport, transport);
        (sessionCert, replacement.sessionCert) = (replacement.sessionCert, sessionCert);
        device = replacement.device with { SerialNumber = previous.SerialNumber };
        SessionId = replacement.SessionId;
        replacement.SessionId = null;
        transportFaulted = false;
    }
}
