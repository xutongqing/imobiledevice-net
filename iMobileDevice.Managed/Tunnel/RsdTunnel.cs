namespace iMobileDevice.Managed.Tunnel;

using System.Net.Sockets;
using System.Threading.Channels;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

public enum RsdTransport { CoreDeviceProxy, RemotePairing, Native, TunnelDaemon }

/// <summary>Each factory receives the same requested UDID. No implicit device pairing or route to another phone.</summary>
public sealed record RsdTunnelOptions
{
    public bool PreferNative { get; init; }
    public bool AllowNative { get; init; } = true;
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(25);
    public UsbmuxdClient? Usbmuxd { get; init; }
    public TunnelDaemonClient? Daemon { get; init; }
    public Func<string, CancellationToken, Task<CoreDeviceProxyClient>>? RemotePairing { get; init; }
}

/// <summary>Owns RSD and its transport. Dispose service clients before disposing this session.</summary>
public sealed class RsdTunnel : IAsyncDisposable
{
    private readonly IAsyncDisposable? owner;
    private int closed;
    public RemoteServiceDiscoveryClient Rsd { get; }
    public RsdTransport Transport { get; }

    private RsdTunnel(RemoteServiceDiscoveryClient rsd, RsdTransport transport, IAsyncDisposable? owner)
        => (Rsd, Transport, this.owner) = (rsd, transport, owner);

    internal static bool Matches(string? actual, string expected) => !string.IsNullOrWhiteSpace(actual) &&
        string.Equals(actual.Trim().Replace("-", ""), UsbmuxdClient.NormalizeUdid(expected), StringComparison.OrdinalIgnoreCase);

    internal static async Task<RsdTunnel> AttachAsync(string udid, RsdTransport transport, IAsyncDisposable? owner,
        Func<CancellationToken, Task<RemoteServiceDiscoveryClient>> connect, CancellationToken token)
    {
        RemoteServiceDiscoveryClient? rsd = null;
        try
        {
            rsd = await connect(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!Matches(rsd.UniqueDeviceId, udid))
                throw new LockdownException("RSD did not confirm the requested UDID.", "DeviceMismatch");
            return new(rsd, transport, owner);
        }
        catch
        {
            try { if (rsd != null) await rsd.DisposeAsync().ConfigureAwait(false); }
            finally { if (owner != null) await owner.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    /// <summary>Open a userspace RSD session over a borrowed Lockdown session.</summary>
    public static async Task<RsdTunnel> OpenUserspaceAsync(LockdownClient lockdown, CancellationToken token = default)
    {
        var proxy = await CoreDeviceProxyClient.ConnectAsync(lockdown, token).ConfigureAwait(false);
        return await StartAsync(lockdown.Device.SerialNumber, proxy, RsdTransport.CoreDeviceProxy, token).ConfigureAwait(false);
    }

    /// <summary>Hand over an authenticated CDTunnel proxy and verify the RSD peer before returning.</summary>
    public static Task<RsdTunnel> OpenUserspaceAsync(string udid, CoreDeviceProxyClient proxy, CancellationToken token = default) =>
        StartAsync(udid, proxy, RsdTransport.RemotePairing, token);

    private static async Task<RsdTunnel> StartAsync(string udid, CoreDeviceProxyClient proxy, RsdTransport transport, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(udid);
            if (proxy.RemoteIdentifier != null && !Matches(proxy.RemoteIdentifier, udid))
                throw new LockdownException("Proxy belongs to another device.", "DeviceMismatch");
        }
        catch { await proxy.DisposeAsync().ConfigureAwait(false); throw; }
        // A caller passing an already owned proxy must not tear down its existing packet pump.
        var tunnel = proxy.StartTcpTunnel();
        return await AttachAsync(udid, transport, tunnel, ct => RemoteServiceDiscoveryClient.ConnectAsync(tunnel, ct), token)
            .ConfigureAwait(false);
    }

    /// <summary>Prefer USB CoreDeviceProxy, then paired wireless, native macOS and an optional tunneld endpoint.</summary>
    public static Task<RsdTunnel> OpenPreferredAsync(string udid, RsdTunnelOptions? options = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        if (!UsbmuxdClient.NormalizeUdid(udid)!.All(char.IsAsciiLetterOrDigit)) throw new ArgumentException("Invalid UDID.", nameof(udid));
        options ??= new();
        var routes = new List<Func<CancellationToken, Task<RsdTunnel>>>();
        bool native = OperatingSystem.IsMacOS() && options.AllowNative;
        Task<RsdTunnel> Native(CancellationToken ct) => NativeRemotedTunnel.OpenAsync(udid, token: ct);
        if (native && options.PreferNative) routes.Add(Native);
        routes.Add(async ct =>
        {
            await using var device = await LockdownClient.ConnectByUdidAsync(udid, options.Usbmuxd,
                UsbmuxdConnectionType.Usb, cancellationToken: ct).ConfigureAwait(false);
            return await OpenUserspaceAsync(device, ct).ConfigureAwait(false);
        });
        if (options.RemotePairing is { } remote)
            routes.Add(async ct => await OpenUserspaceAsync(udid, await remote(udid, ct).ConfigureAwait(false), ct).ConfigureAwait(false));
        if (native && !options.PreferNative) routes.Add(Native);
        if (options.Daemon is { } daemon)
            routes.Add(async ct =>
            {
                var devices = await daemon.GetDevicesAsync(udid, ct).ConfigureAwait(false);
                if (devices.Count == 0) throw new IOException("No matching RSD tunnel from tunneld.");
                try
                {
                    foreach (var extra in devices.Skip(1)) await extra.DisposeAsync().ConfigureAwait(false);
                }
                catch { await devices[0].DisposeAsync().ConfigureAwait(false); throw; }
                return await AttachAsync(udid, RsdTransport.TunnelDaemon, null, _ => Task.FromResult(devices[0]), ct).ConfigureAwait(false);
            });
        return TryRoutesAsync(routes, options.AttemptTimeout, token);
    }

    internal static async Task<RsdTunnel> TryRoutesAsync(IEnumerable<Func<CancellationToken, Task<RsdTunnel>>> routes,
        TimeSpan timeout, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        List<Exception> failures = [];
        foreach (var open in routes)
        {
            token.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeout);
            try { return await open(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (limit.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                failures.Add(new TimeoutException("RSD connection attempt timed out.", ex));
            }
            catch (Exception ex) when (ex is IOException or SocketException or UsbmuxdException or ChannelClosedException
                or HttpRequestException or System.ComponentModel.Win32Exception or NotSupportedException or TimeoutException
                or LockdownException { ErrorCode: "DeviceNotFound" or "InvalidService" or "ServiceProhibited" or "InvalidConnection" or "InvalidHostID" })
            {
                failures.Add(ex);
            }
        }
        token.ThrowIfCancellationRequested();
        throw new IOException("No available RSD transport for the selected device.", new AggregateException(failures));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        try { await Rsd.DisposeAsync().ConfigureAwait(false); }
        finally { if (owner != null) await owner.DisposeAsync().ConfigureAwait(false); }
    }
}
