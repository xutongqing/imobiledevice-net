namespace iMobileDevice.Managed.Lockdown;

using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;

public sealed record LockdownServiceDescriptor(
    string ServiceName,
    ushort Port,
    bool EnableServiceSsl);

public sealed class LockdownException : Exception
{
    public LockdownException(string message, string? errorCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public string? ErrorCode { get; }
}

/// <summary>The device accepted these credentials, but the host could not persist them.</summary>
public sealed class PairRecordSaveException : IOException
{
    internal PairRecordSaveException(UsbmuxdDeviceInfo device, PairRecord record, Exception cause, string destination = "usbmuxd")
        : base($"The device accepted pairing. Retry saving the accepted record to {destination}.", cause)
    {
        Device = device;
        PairRecord = record;
    }

    public UsbmuxdDeviceInfo Device { get; }

    /// <summary>Contains private keys. Use the accepted record to retry persistence in the selected pairing store.</summary>
    public PairRecord PairRecord { get; }
}

/// <summary>
/// Pure managed client for Apple's <c>lockdownd</c> service (port 62078), supporting pairing, TLS sessions,
/// device property queries, and starting downstream device services.
/// </summary>
public sealed partial class LockdownClient : IAsyncDisposable
{
    public const ushort LockdownPort = 62078;

    private readonly UsbmuxdClient usbmuxd;
    private UsbmuxdDeviceInfo device;
    private readonly string label;
    private readonly string? networkHost;
    private readonly ushort networkPort;
    private Stream baseStream;
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private Stream transport;
    private X509Certificate2? sessionCert;
    private bool transportFaulted;
    private bool disposed;

    private LockdownClient(UsbmuxdClient usbmuxd, UsbmuxdDeviceInfo device, Stream transport, string label, string? networkHost = null, ushort networkPort = LockdownPort)
    {
        this.usbmuxd = usbmuxd;
        this.device = device;
        this.baseStream = transport;
        this.transport = transport;
        this.label = label;
        this.networkHost = networkHost;
        this.networkPort = networkPort;
    }

    public UsbmuxdDeviceInfo Device => device;
    public PairRecord? PairRecord { get; private set; }
    private string? sessionId;
    public string? SessionId { get => IsTransportFaulted || disposed ? null : sessionId; private set => sessionId = value; }
    public bool IsTransportFaulted => transportFaulted;
    public bool IsSslEnabled => !disposed && !transportFaulted && transport is SslStream;

    /// <summary>
    /// Connects to <c>lockdownd</c> on the specified device and optionally establishes a paired TLS session.
    /// </summary>
    public static async Task<LockdownClient> ConnectAsync(
        UsbmuxdClient usbmuxd,
        UsbmuxdDeviceInfo device,
        bool handshake = true,
        bool autoPair = false,
        string label = "iMobileDevice.Managed",
        PairRecord? pairRecord = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(usbmuxd);
        ArgumentNullException.ThrowIfNull(device);

        Stream stream = await usbmuxd.ConnectAsync(device.DeviceId, LockdownPort, cancellationToken).ConfigureAwait(false);
        var client = new LockdownClient(usbmuxd, device, stream, label);

        try
        {
            if (handshake)
            {
                string type = await client.QueryTypeAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(type, "com.apple.mobile.lockdown", StringComparison.Ordinal))
                {
                    throw new LockdownException($"Unexpected lockdown service type: '{type}'.");
                }

                PairRecord? record = pairRecord ?? await PairRecordStore.Default.FindAsync(device.SerialNumber, usbmuxd, cancellationToken).ConfigureAwait(false);
                if (record == null)
                {
                    if (!autoPair)
                    {
                        throw new LockdownException($"No pair record found for device '{device.SerialNumber}'. Enable autoPair or pair the device first.", "InvalidHostID");
                    }

                    record = await client.PairAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                await client.StartSessionAsync(record, cancellationToken).ConfigureAwait(false);
            }

            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Connects to the specified UDID over a matching usbmuxd route. Throws DeviceNotFound if absent.</summary>
    public static async Task<LockdownClient> ConnectByUdidAsync(string udid, UsbmuxdClient? usbmuxd = null,
        UsbmuxdConnectionType? connectionType = null, bool handshake = true, bool autoPair = false,
        string label = "iMobileDevice.Managed", CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        usbmuxd ??= new UsbmuxdClient();
        var device = await usbmuxd.SelectDeviceAsync(udid, connectionType, cancellationToken).ConfigureAwait(false);
        if (device is null)
        {
            throw new LockdownException("No device matches the requested UDID and connection type.", "DeviceNotFound");
        }

        return await ConnectAsync(usbmuxd, device, handshake, autoPair, label, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static async Task<LockdownClient> ConnectFirstDeviceAsync(
        UsbmuxdClient? usbmuxd = null,
        bool handshake = true,
        bool autoPair = false,
        string label = "iMobileDevice.Managed",
        CancellationToken cancellationToken = default)
    {
        usbmuxd ??= new UsbmuxdClient();
        IReadOnlyList<UsbmuxdDeviceInfo> devices = await usbmuxd.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        UsbmuxdDeviceInfo? target = devices.FirstOrDefault(d => d.ConnectionType == UsbmuxdConnectionType.Usb) ?? devices.FirstOrDefault();
        if (target == null)
        {
            throw new LockdownException("No iOS device detected via usbmuxd.");
        }

        return await ConnectAsync(usbmuxd, target, handshake, autoPair, label, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Connect directly to an advertised wireless Lockdown endpoint using an existing pair record.</summary>
    public static Task<LockdownClient> ConnectTcpAsync(string host, ushort port = LockdownPort, PairRecord? record = null,
        CancellationToken cancellationToken = default) =>
        ConnectTcpCoreAsync(host, port, record, null, true, cancellationToken);

    /// <summary>Connect to a known Wi-Fi endpoint. Verify the advertised identity before starting a paired session.</summary>
    public static Task<LockdownClient> ConnectTcpWithRetryAsync(string host, string expectedUdid, PairRecord record,
        ushort port = LockdownPort, LockdownRetryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedUdid);
        ArgumentNullException.ThrowIfNull(record);
        options ??= new();
        return options.RunAsync(ct => ConnectTcpCoreAsync(host, port, record, expectedUdid, options.TcpKeepAlive, ct),
            cancellationToken);
    }

    /// <summary>Use a saved record, or explicitly opt into the device PIN prompt. Pairing is never retried.</summary>
    public static async Task<LockdownClient> ConnectPairedTcpAsync(string host, string expectedUdid,
        WirelessPairingOptions? firstPairing = null, ushort port = LockdownPort, PairRecordStore? store = null,
        LockdownRetryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedUdid);
        store ??= PairRecordStore.Default;
        var record = await store.FindAsync(expectedUdid, null, cancellationToken).ConfigureAwait(false);
        if (record != null)
            return await ConnectTcpWithRetryAsync(host, expectedUdid, record, port, options, cancellationToken).ConfigureAwait(false);
        if (firstPairing == null)
            throw new LockdownException("No saved pairing for this device. Enable first pairing to request a PIN.", "InvalidHostID");
        options ??= new();
        var client = await options.RunAsync(ct => ConnectTcpCoreAsync(host, port, null, expectedUdid,
            options.TcpKeepAlive, ct), cancellationToken).ConfigureAwait(false);
        try
        {
            var accepted = await client.PairWirelessAsync(firstPairing.Crypto, firstPairing.ReadPin,
                store.LocalDirectory, cancellationToken).ConfigureAwait(false);
            await client.StartSessionAsync(accepted, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<LockdownClient> ConnectTcpCoreAsync(string host, ushort port, PairRecord? record,
        string? expectedUdid, bool keepAlive, CancellationToken cancellationToken)
    {
        Stream stream = await TcpTransport.ConnectAsync(host, port, cancellationToken, keepAlive).ConfigureAwait(false);
        var device = new UsbmuxdDeviceInfo(0, host, 0, UsbmuxdConnectionType.Network);
        var client = new LockdownClient(new UsbmuxdClient(), device, stream, "iMobileDevice.Managed", host, port);
        try
        {
            if (await client.QueryTypeAsync(cancellationToken).ConfigureAwait(false) != "com.apple.mobile.lockdown")
                throw new LockdownException("Unexpected service on the wireless Lockdown endpoint.");
            string? udid = null;
            try { udid = await client.GetStringValueAsync("UniqueDeviceID", cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (LockdownException e) when (record == null && e.ErrorCode is "GetProhibited" or "MissingValue") { }
            if (udid != null && string.IsNullOrWhiteSpace(udid.Replace("-", "")))
                throw new LockdownException("Invalid wireless device identifier.", "DeviceMismatch");
            if (expectedUdid != null && !string.Equals(UsbmuxdClient.NormalizeUdid(udid),
                UsbmuxdClient.NormalizeUdid(expectedUdid), StringComparison.OrdinalIgnoreCase))
                throw new LockdownException("The Wi-Fi endpoint belongs to a different device.", "DeviceMismatch");
            client.device = device with { SerialNumber = udid ?? host };
            if (record != null) await client.StartSessionAsync(record, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<string> QueryTypeAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await RequestAsync(new PlistDictionary { ["Request"] = "QueryType" }, cancellationToken).ConfigureAwait(false);
        return reply.GetString("Type") ?? throw new LockdownException("QueryType response did not contain Type.");
    }

    public async Task<PlistNode?> GetValueAsync(string? domain = null, string? key = null, CancellationToken cancellationToken = default)
    {
        var req = new PlistDictionary { ["Request"] = "GetValue" };
        if (!string.IsNullOrEmpty(domain))
        {
            req["Domain"] = domain;
        }

        if (!string.IsNullOrEmpty(key))
        {
            req["Key"] = key;
        }

        PlistDictionary reply = await RequestAsync(req, cancellationToken).ConfigureAwait(false);
        return reply.TryGetValue("Value", out PlistNode? val) ? val : null;
    }

    public async Task<string?> GetStringValueAsync(string key, string? domain = null, CancellationToken cancellationToken = default)
    {
        PlistNode? node = await GetValueAsync(domain, key, cancellationToken).ConfigureAwait(false);
        return node is PlistString s ? s.Value : node?.ToString();
    }

    public async Task<PlistDictionary> GetAllValuesAsync(string? domain = null, CancellationToken cancellationToken = default)
    {
        PlistNode? node = await GetValueAsync(domain, null, cancellationToken).ConfigureAwait(false);
        return node as PlistDictionary ?? new PlistDictionary();
    }

    /// <summary>Pairs with the device. Once its acceptance is received, saving has its own 10-second deadline.</summary>
    /// <exception cref="PairRecordSaveException">Contains the accepted credentials if local persistence fails.</exception>
    public Task<PairRecord> PairAsync(
        TimeSpan? trustPromptTimeout = null,
        bool saveToUsbmuxd = true,
        CancellationToken cancellationToken = default) =>
        PairCoreAsync(null, trustPromptTimeout, saveToUsbmuxd, cancellationToken);

    /// <summary>Pair an enrolled device with the supervision identity that its administrator configured.</summary>
    public Task<PairRecord> PairSupervisedAsync(X509Certificate2 identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!identity.HasPrivateKey) throw new ArgumentException("A supervision certificate with its private key is required.", nameof(identity));
        return PairCoreAsync(identity, null, true, cancellationToken);
    }

    private async Task<PairRecord> PairCoreAsync(X509Certificate2? identity, TimeSpan? trustPromptTimeout, bool saveToUsbmuxd,
        CancellationToken cancellationToken)
    {
        byte[]? devicePubKey = (await GetValueAsync(null, "DevicePublicKey", cancellationToken).ConfigureAwait(false) as PlistData)?.Value;
        if (devicePubKey == null || devicePubKey.Length == 0)
        {
            throw new LockdownException("Could not retrieve DevicePublicKey from device.");
        }

        string? wifiMac = await GetStringValueAsync("WiFiAddress", null, cancellationToken).ConfigureAwait(false);
        string systemBuid = await usbmuxd.ReadBuidAsync(cancellationToken).ConfigureAwait(false);
        string hostId = Guid.NewGuid().ToString().ToUpperInvariant();

        PairRecord candidate = PairRecord.GenerateForDevice(devicePubKey, hostId, systemBuid, wifiMac);
        PlistDictionary pairOptions = new()
        {
            ["ExtendedPairingErrors"] = true,
        };

        if (identity != null) pairOptions["SupervisorCertificate"] = identity.RawData;
        DateTimeOffset deadline = DateTimeOffset.UtcNow + (trustPromptTimeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            var req = new PlistDictionary
            {
                ["Request"] = "Pair",
                ["PairRecord"] = candidate.ToPlist(includePrivateKeys: false),
                ["PairingOptions"] = pairOptions,
            };
            if (identity != null) req["ProtocolVersion"] = "2";

            PlistDictionary reply;
            await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                reply = await SendAndReceiveRawLockedAsync(req, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ioLock.Release();
            }

            string? error = reply.GetString("Error");
            if (identity != null && error == "MCChallengeRequired" && !pairOptions.ContainsKey("ChallengeResponse"))
            {
                byte[] challenge = reply.GetDictionary("ExtendedResponse")?.GetData("PairingChallenge")
                    ?? throw new LockdownException("The device omitted the supervision pairing challenge.");
                if (challenge.Length == 0) throw new LockdownException("The device returned an empty supervision pairing challenge.");
                pairOptions = new PlistDictionary { ["ExtendedPairingErrors"] = true,
                    ["ChallengeResponse"] = Services.SupervisionSignature.Sign(identity, challenge) };
                continue;
            }
            if (string.IsNullOrEmpty(error))
            {
                byte[]? escrowBag = reply.GetData("EscrowBag");
                PairRecord finalRecord = escrowBag != null
                    ? new PairRecord
                    {
                        HostCertificate = candidate.HostCertificate,
                        HostPrivateKey = candidate.HostPrivateKey,
                        RootCertificate = candidate.RootCertificate,
                        RootPrivateKey = candidate.RootPrivateKey,
                        DeviceCertificate = candidate.DeviceCertificate,
                        HostId = candidate.HostId,
                        SystemBuid = candidate.SystemBuid,
                        WiFiMacAddress = candidate.WiFiMacAddress,
                        EscrowBag = escrowBag,
                    }
                    : candidate;

                PairRecord = finalRecord;
                if (saveToUsbmuxd)
                {
                    // Trust is already committed on the device. Finish persisting even if the caller cancels.
                    using var saveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try
                    {
                        await usbmuxd.SavePairRecordAsync(device.SerialNumber, finalRecord, networkHost == null ? device.DeviceId : null, saveDeadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        throw new PairRecordSaveException(device, finalRecord, ex);
                    }
                }

                return finalRecord;
            }

            if (string.Equals(error, "PairingDialogResponsePending", StringComparison.Ordinal) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                continue;
            }

            throw new LockdownException($"Pairing failed: {error}", error);
        }
    }

    public async Task StartSessionAsync(PairRecord pairRecord, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pairRecord);

        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var req = new PlistDictionary
            {
                ["Request"] = "StartSession",
                ["HostID"] = pairRecord.HostId,
                ["SystemBUID"] = pairRecord.SystemBuid,
            };

            PlistDictionary reply = await RequestLockedAsync(req, cancellationToken).ConfigureAwait(false);
            string? id = reply.GetString("SessionID");
            if (string.IsNullOrWhiteSpace(id))
            {
                transportFaulted = true;
                throw new LockdownException("StartSession did not return a session identifier.", "InvalidSession");
            }

            bool enableSsl = reply.GetBoolean("EnableSessionSSL") ?? false;
            if (enableSsl)
            {
                try { await UpgradeToSslLockedAsync(pairRecord, cancellationToken).ConfigureAwait(false); }
                catch { transportFaulted = true; throw; }
            }
            PairRecord = pairRecord;
            SessionId = id;
        }
        finally
        {
            ioLock.Release();
        }
    }

    public async Task StopSessionAsync(CancellationToken cancellationToken = default)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrEmpty(SessionId))
            {
                return;
            }

            string sid = SessionId;
            await RequestLockedAsync(new PlistDictionary
            {
                ["Request"] = "StopSession",
                ["SessionID"] = sid,
            }, cancellationToken).ConfigureAwait(false);

            SessionId = null;
            await DowngradeSslLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            ioLock.Release();
        }
    }

    public async Task<LockdownServiceDescriptor> StartServiceAsync(
        string serviceName,
        bool withEscrowBag = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        var req = new PlistDictionary
        {
            ["Request"] = "StartService",
            ["Service"] = serviceName,
        };

        if (withEscrowBag && PairRecord?.EscrowBag != null)
        {
            req["EscrowBag"] = PairRecord.EscrowBag;
        }

        PlistDictionary reply = await RequestAsync(req, cancellationToken).ConfigureAwait(false);
        long? portVal = reply.GetInt64("Port");
        if (portVal == null || portVal <= 0 || portVal > ushort.MaxValue)
        {
            throw new LockdownException($"StartService('{serviceName}') returned an invalid port.");
        }

        bool enableSsl = reply.GetBoolean("EnableServiceSSL") ?? false;
        string actualService = reply.GetString("Service") ?? serviceName;
        return new LockdownServiceDescriptor(actualService, (ushort)portVal.Value, enableSsl);
    }

    /// <summary>
    /// Starts a service via <c>lockdownd</c>, opens a <c>usbmuxd</c> connection to its port,
    /// and automatically upgrades to TLS if required by the service descriptor.
    /// </summary>
    public async Task<Stream> ConnectToServiceAsync(
        string serviceName,
        bool withEscrowBag = false,
        CancellationToken cancellationToken = default)
    {
        return await OpenServiceAsync(serviceName, withEscrowBag, handshakeOnly: false, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Stream> OpenServiceAsync(string serviceName, bool withEscrowBag, bool handshakeOnly, CancellationToken cancellationToken)
    {
        if (remote != null)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var name = RemoteServiceName(serviceName, remote.Services);
            return await remote.OpenCheckedServiceAsync(name, cancellationToken, withEscrowBag ? remoteEscrow : null).ConfigureAwait(false);
        }
        LockdownServiceDescriptor descriptor = await StartServiceAsync(serviceName, withEscrowBag, cancellationToken).ConfigureAwait(false);
        Stream serviceStream = networkHost is null
            ? await usbmuxd.ConnectAsync(device.DeviceId, descriptor.Port, cancellationToken).ConfigureAwait(false)
            : await TcpTransport.ConnectAsync(networkHost, descriptor.Port, cancellationToken, RetryOptions.TcpKeepAlive).ConfigureAwait(false);

        if (descriptor.EnableServiceSsl)
        {
            if (PairRecord == null)
            {
                await serviceStream.DisposeAsync().ConfigureAwait(false);
                throw new LockdownException($"Service '{serviceName}' requires SSL, but no PairRecord is loaded.");
            }

            try
            {
                var tls = await WrapStreamWithDeviceSslAsync(serviceStream, PairRecord, cancellationToken, handshakeOnly).ConfigureAwait(false);
                if (!handshakeOnly) return tls;
                // Legacy Instruments switches to raw DTX immediately after authenticating the TLS handshake.
                await tls.DisposeAsync().ConfigureAwait(false);
                return serviceStream;
            }
            catch
            {
                await serviceStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return serviceStream;
    }

    private async Task UpgradeToSslLockedAsync(PairRecord pairRecord, CancellationToken cancellationToken)
    {
        sessionCert?.Dispose();
        sessionCert = pairRecord.CreateHostSslCertificate();

        var ssl = new SslStream(
            baseStream,
            leaveInnerStreamOpen: true,
            (_, cert, _, _) => pairRecord.VerifyRemoteDeviceCertificate(cert));

        try
        {
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = device.SerialNumber,
                ClientCertificates = new X509CertificateCollection { sessionCert },
                EnabledSslProtocols = SslProtocols.None,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };

            try { await ssl.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false); }
            catch (IOException ex) when (ex.GetType() == typeof(IOException) && ex.InnerException == null)
            {
                throw new LockdownHandshakeIOException(ex);
            }
            transport = ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            transportFaulted = true;
            throw;
        }
    }

    private async Task DowngradeSslLockedAsync()
    {
        if (transport is SslStream ssl)
        {
            transport = baseStream;
            try
            {
                await ssl.ShutdownAsync().ConfigureAwait(false);
                // Drain the peer's TLS close_notify alert so the underlying stream is cleanly back at the plaintext boundary
                using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                byte[] drainBuf = new byte[64];
                while (await ssl.ReadAsync(drainBuf, drainCts.Token).ConfigureAwait(false) > 0)
                {
                }
            }
            catch
            {
                // Ignore timeout/peer close race during TLS shutdown.
            }

            await ssl.DisposeAsync().ConfigureAwait(false);
        }

        sessionCert?.Dispose();
        sessionCert = null;
    }

    internal static async Task<SslStream> WrapStreamWithDeviceSslAsync(Stream inner, PairRecord pairRecord, CancellationToken cancellationToken, bool leaveOpen = false)
    {
        using var hostCert = pairRecord.CreateHostSslCertificate();
        var ssl = new SslStream(
            inner,
            leaveInnerStreamOpen: leaveOpen,
            (_, cert, _, _) => pairRecord.VerifyRemoteDeviceCertificate(cert));

        try
        {
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ClientCertificates = new X509CertificateCollection { hostCert },
                EnabledSslProtocols = SslProtocols.None,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };

            await ssl.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<PlistDictionary> RequestAsync(PlistDictionary request, CancellationToken cancellationToken)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bool retry = RetryOptions.ReconnectOnRead && !string.IsNullOrEmpty(sessionId) &&
                PairRecord != null && request.GetString("Request") is "QueryType" or "GetValue";
            if (!retry) return await RequestLockedAsync(request, cancellationToken).ConfigureAwait(false);

            if (!transportFaulted)
            {
                try { return await RequestLockedAsync(request, cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (LockdownRetryOptions.IsTransient(error))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            await ReconnectLockedAsync(cancellationToken).ConfigureAwait(false);
            // One replay only, even when the replacement connection also fails.
            return await RequestLockedAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ioLock.Release();
        }
    }

    private async Task<PlistDictionary> RequestLockedAsync(PlistDictionary request, CancellationToken cancellationToken)
    {
        PlistDictionary reply = await SendAndReceiveRawLockedAsync(request, cancellationToken).ConfigureAwait(false);
        string? error = reply.GetString("Error");
        if (!string.IsNullOrEmpty(error))
        {
            if (error is "InvalidHostID" or "InvalidPairRecord") InvalidateTrust();
            string? operation = request.GetString("Request");
            if (operation == "StartService" && request.GetString("Service") is { } service)
                operation = $"StartService({service})";
            throw new LockdownException($"lockdownd request '{operation}' failed: {error}", error);
        }

        return reply;
    }

    private async Task<PlistDictionary> SendAndReceiveRawLockedAsync(PlistDictionary request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (transportFaulted)
        {
            throw new LockdownException("Lockdown transport is faulted after an interrupted or cancelled frame transfer.");
        }

        request["Label"] = label;
        byte[] payload = PlistSerializer.WriteXml(request);

        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(4));

        try
        {
            await transport.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await transport.FlushAsync(cancellationToken).ConfigureAwait(false);

            byte[] lengthPrefix = new byte[4];
            await transport.ReadExactlyAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
            uint replyLen = BinaryPrimitives.ReadUInt32BigEndian(lengthPrefix);
            if (replyLen == 0 || replyLen > 32 * 1024 * 1024)
            {
                throw new LockdownException($"Invalid lockdownd response length: {replyLen}.");
            }

            byte[] replyBytes = new byte[replyLen];
            await transport.ReadExactlyAsync(replyBytes, cancellationToken).ConfigureAwait(false);
            return PlistSerializer.Parse(replyBytes).AsDictionary();
        }
        catch
        {
            transportFaulted = true;
            try
            {
                if (!ReferenceEquals(transport, baseStream))
                {
                    await transport.DisposeAsync().ConfigureAwait(false);
                }

                await baseStream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup errors on faulted transport.
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        try
        {
            if (!transportFaulted && !string.IsNullOrEmpty(SessionId))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await StopSessionAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore shutdown errors on already closed sockets.
        }

        disposed = true;
        if (!ReferenceEquals(transport, baseStream))
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        await baseStream.DisposeAsync().ConfigureAwait(false);
        sessionCert?.Dispose();
        ioLock.Dispose();
    }
}
