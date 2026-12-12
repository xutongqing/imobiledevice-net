namespace iMobileDevice.Managed.Dvt;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

/// <summary>
/// Pure managed iOS 17+ / 18 DVT (Developer Tools) client over <c>com.apple.instruments.dtservicehub</c>,
/// supporting screenshots, process monitoring and extensible DTX service channels.
/// </summary>
public sealed partial class DvtClient : IAsyncDisposable
{
    public const string DtServiceHubName = "com.apple.instruments.dtservicehub";
    public const string ScreenshotServiceIdentifier = "com.apple.instruments.server.services.screenshot";
    private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private readonly DtxConnection dtx;
    private UserspaceTcpTunnel? ownedTunnel;
    private RemoteServiceDiscoveryClient? ownedRsd;
    private int nextChannelCode;
    private uint? screenshotChannel;

    private DvtClient(DtxConnection dtx)
    {
        this.dtx = dtx;
    }

    /// <summary>Opens an Instruments session on the specified paired USB device (iOS 17.4+).</summary>
    public static async Task<DvtClient> ConnectUsbAsync(string udid, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        await using var lockdown = await LockdownClient.ConnectByUdidAsync(udid,
            connectionType: UsbmuxdConnectionType.Usb, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(lockdown, cancellationToken).ConfigureAwait(false);
    }

    public DtxConnection Connection => dtx;
    internal RemoteServiceDiscoveryClient? SessionRsd => ownedRsd;

    public static Task<DvtClient> ConnectAsync(LockdownClient lockdown, CancellationToken cancellationToken = default) =>
        ConnectInstrumentsAsync(lockdown, null, cancellationToken);

    /// <summary>Opens the named Instruments hub on the device. With no name the system version selects the hub.</summary>
    public static async Task<DvtClient> ConnectInstrumentsAsync(LockdownClient lockdown, string? serviceName,
        CancellationToken cancellationToken = default)
    {
        var productVersion = await lockdown.GetStringValueAsync("ProductVersion", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!int.TryParse(productVersion?.Split('.')[0], out int major))
            throw new InvalidDataException("Lockdown did not report an iOS version.");
        if (major < 17)
        {
            bool legacy = major < 14;
            string name = legacy ? "com.apple.instruments.remoteserver" : "com.apple.instruments.remoteserver.DVTSecureSocketProxy";
            var stream = await lockdown.OpenServiceAsync(serviceName ?? name, false, legacy, cancellationToken).ConfigureAwait(false);
            return await OpenAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        var proxy = await CoreDeviceProxyClient.ConnectAsync(lockdown, cancellationToken).ConfigureAwait(false);
        UserspaceTcpTunnel? tunnel = null;
        RemoteServiceDiscoveryClient? rsd = null;
        try
        {
            tunnel = new UserspaceTcpTunnel(proxy);
            rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tunnel, cancellationToken).ConfigureAwait(false);
            var client = await ConnectServiceAsync(rsd, serviceName ?? DtServiceHubName, cancellationToken).ConfigureAwait(false);
            client.ownedTunnel = tunnel;
            client.ownedRsd = rsd;
            return client;
        }
        catch
        {
            await using var closeTransport = (IAsyncDisposable?)tunnel ?? proxy;
            await using var closeRsd = rsd;
            throw;
        }
    }

    public static Task<DvtClient> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken cancellationToken = default) =>
        ConnectServiceAsync(rsd, DtServiceHubName, cancellationToken);

    public static async Task<DvtClient> ConnectServiceAsync(RemoteServiceDiscoveryClient rsd, string serviceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(rsd);

        Stream stream = await rsd.ConnectToServiceAsync(serviceName, cancellationToken).ConfigureAwait(false);
        return await OpenAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<DvtClient> OpenAsync(Stream stream, CancellationToken cancellationToken,
        Func<DtxMessage, object?>? dispatch = null)
    {
        var dtx = new DtxConnection(stream, false, dispatch);
        var client = new DvtClient(dtx);
        try
        {
            await client.PublishCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task PublishCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var capabilities = new Dictionary<string, object?>
        {
            // Advertise 0 until DTX block decompression is implemented
            ["com.apple.private.DTXBlockCompression"] = 0,
            ["com.apple.private.DTXConnection"] = 1,
        };

        await dtx.InvokeAsync(
            channelCode: 0,
            selector: "_notifyOfPublishedCapabilities:",
            args: new[] { DtxAuxArg.Archived(capabilities) },
            expectsReply: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<uint> OpenChannelAsync(string serviceIdentifier, CancellationToken cancellationToken = default)
    {
        uint code = (uint)Interlocked.Increment(ref nextChannelCode);
        await dtx.InvokeAsync(
            channelCode: 0,
            selector: "_requestChannelWithCode:identifier:",
            args: new[]
            {
                DtxAuxArg.Int32((int)code),
                DtxAuxArg.Archived(serviceIdentifier),
            },
            expectsReply: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return code;
    }

    /// <summary>
    /// Captures a live PNG screenshot from the connected iOS 17+ / 18 device.
    /// </summary>
    public async Task<byte[]> TakeScreenshotAsync(CancellationToken cancellationToken = default)
    {
        uint channel = screenshotChannel ??= await OpenChannelAsync(ScreenshotServiceIdentifier, cancellationToken).ConfigureAwait(false);
        DtxMessage reply = await dtx.InvokeAsync(
            channelCode: channel,
            selector: "takeScreenshot",
            args: null,
            expectsReply: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (reply.Payload is byte[] png && png.Length >= PngMagic.Length && png.AsSpan(0, PngMagic.Length).SequenceEqual(PngMagic))
        {
            return png;
        }

        throw new InvalidDataException($"DVT takeScreenshot did not return a valid PNG payload (got {reply.Payload?.GetType().Name ?? "null"}).");
    }

    public async ValueTask DisposeAsync()
    {
        await using var closeTunnel = ownedTunnel;
        await using var closeRsd = ownedRsd;
        await dtx.DisposeAsync().ConfigureAwait(false);
    }
}
