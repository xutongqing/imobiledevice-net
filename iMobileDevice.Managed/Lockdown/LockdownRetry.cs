namespace iMobileDevice.Managed.Lockdown;

using System.Net.Sockets;
using iMobileDevice.Managed.Usbmuxd;

// SslStream reports an abrupt EOF during a handshake as a plain IOException on macOS.
// Scope retries to the TLS transport so local pairing file errors still fail immediately.
internal sealed class LockdownHandshakeIOException(IOException cause) : IOException(cause.Message, cause);

/// <summary>Bounds connection attempts. An attempt includes discovery and the Lockdown handshake.</summary>
public sealed record LockdownRetryOptions
{
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Enable TCP keep-alive on direct Wi-Fi Lockdown and service sockets.</summary>
    public bool TcpKeepAlive { get; init; } = true;
    public bool ReconnectOnRead { get; init; } = true;

    internal static bool IsTransient(Exception error) => error switch
    {
        LockdownException { ErrorCode: "DeviceNotFound" or "InvalidConnection" or "SessionInactive" } => true,
        UsbmuxdException { ResultCode: UsbmuxdResultCode.BadDevice or UsbmuxdResultCode.ConnectionRefused } => true,
        SocketException socket => socket.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset
            or SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.NetworkDown or SocketError.NetworkReset
            or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NotConnected or SocketError.Shutdown
            or SocketError.AddressNotAvailable,
        EndOfStreamException or TimeoutException or LockdownHandshakeIOException => true,
        IOException { InnerException: SocketException } => true,
        _ => false
    };

    internal async Task<LockdownClient> RunAsync(Func<CancellationToken, Task<LockdownClient>> open, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxAttempts);
        if (RetryDelay < TimeSpan.Zero || RetryDelay.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(RetryDelay));
        if (AttemptTimeout.TotalMilliseconds < 1 || AttemptTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(AttemptTimeout));

        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(AttemptTimeout);
            try
            {
                var client = await open(limit.Token).ConfigureAwait(false);
                client.RetryOptions = this;
                return client;
            }
            catch (OperationCanceledException ex) when (limit.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                if (attempt == MaxAttempts)
                    throw new TimeoutException("Lockdown connection timed out.", ex);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
            {
                token.ThrowIfCancellationRequested();
            }
            await Task.Delay(RetryDelay, token).ConfigureAwait(false);
        }
    }
}

public sealed partial class LockdownClient
{
    internal LockdownRetryOptions RetryOptions { get; set; } = new();

    /// <summary>Reconnect to the selected UDID on transient failures. Never initiate a new pairing as part of a retry.</summary>
    public static Task<LockdownClient> ConnectWithRetryAsync(string udid, UsbmuxdClient? usbmuxd = null,
        UsbmuxdConnectionType? connectionType = UsbmuxdConnectionType.Usb, LockdownRetryOptions? options = null,
        bool handshake = true, string label = "iMobileDevice.Managed", CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        usbmuxd ??= new UsbmuxdClient();
        return (options ?? new()).RunAsync(ct => ConnectByUdidAsync(udid, usbmuxd, connectionType, handshake,
            autoPair: false, label: label, cancellationToken: ct), cancellationToken);
    }
}
