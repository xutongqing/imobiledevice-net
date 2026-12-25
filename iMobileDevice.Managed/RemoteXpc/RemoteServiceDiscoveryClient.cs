namespace iMobileDevice.Managed.RemoteXpc;

using System.Globalization;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Tunnel;

public sealed record RsdServiceEntry(
    string Name,
    ushort Port,
    bool UsesRemoteXpc,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>
/// Pure managed Remote Service Discovery (RSD) client for iOS 17+ / 18 developer services over <see cref="UserspaceTcpTunnel"/>.
/// </summary>
public sealed class RemoteServiceDiscoveryClient : IAsyncDisposable
{
    private readonly Func<ushort, CancellationToken, Task<Stream>> openPort;
    private readonly RemoteXpcConnection xpc;
    internal string? PeerAddress { get; private set; }
    internal UserspaceTcpTunnel? Tunnel { get; private set; }
    private readonly Dictionary<string, RsdServiceEntry> services;
    private readonly Dictionary<string, object?> peerProperties;

    private RemoteServiceDiscoveryClient(
        Func<ushort, CancellationToken, Task<Stream>> openPort,
        RemoteXpcConnection xpc,
        Dictionary<string, RsdServiceEntry> services,
        Dictionary<string, object?> peerProperties, Dictionary<string, object?> handshake)
    {
        this.openPort = openPort;
        Handshake = handshake;
        AuxiliaryMetadata = DecodeAuxiliaryMetadata(peerProperties.GetValueOrDefault("deviceKVSData") ?? handshake.GetValueOrDefault("deviceKVSData"));
        this.xpc = xpc;
        this.services = services;
        this.peerProperties = peerProperties;
    }

    public IReadOnlyDictionary<string, RsdServiceEntry> Services => services;
    public IReadOnlyDictionary<string, object?> PeerProperties => peerProperties;

    public IReadOnlyDictionary<string, object?> Handshake { get; }

    public PlistDictionary AuxiliaryMetadata { get; private set; }
    public bool IsInProcessTunnel { get; private set; }
    public PlistDictionary GetAuxiliaryMetadata(string domain) => AuxiliaryMetadata.GetDictionary(domain) ?? new();
    public bool? IsRemoteWebInspectorEnabled
    {
        get
        {
            var meta = GetAuxiliaryMetadata("com.apple.WebInspector");
            return meta.GetBoolean("EnableRemoteInspection") ?? (meta.GetInt64("EnableRemoteInspection") is long value ? value != 0 : null);
        }
    }

    public static PlistDictionary DecodeAuxiliaryMetadata(object? data)
    {
        try
        {
            byte[]? bytes = data switch { byte[] raw => raw, string base64 => Convert.FromBase64String(base64), _ => null };
            return bytes is { Length: > 0 } ? PlistSerializer.Parse(bytes) as PlistDictionary ?? new() : new();
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or System.Xml.XmlException or
            ArgumentException or OverflowException or EndOfStreamException or NotSupportedException) { return new(); }
    }

    /// <summary>Opens an advertised RSD endpoint with metadata supplied by the pairing transport.</summary>
    public static async Task<RemoteServiceDiscoveryClient> ConnectWithMetadataAsync(string host, ushort port, PlistDictionary metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var client = await ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        client.AuxiliaryMetadata = metadata;
        return client;
    }

    public string? OsVersion => PeerProperties.TryGetValue("OSVersion", out object? v) ? v as string : null;
    public string? ProductType => PeerProperties.TryGetValue("ProductType", out object? v) ? v as string : null;
    public string? UniqueDeviceId => PeerProperties.TryGetValue("UniqueDeviceID", out object? v) ? v as string : null;

    public static async Task<RemoteServiceDiscoveryClient> ConnectAsync(UserspaceTcpTunnel tunnel, CancellationToken cancellationToken = default, Action<string>? trace = null)
    {
        ArgumentNullException.ThrowIfNull(tunnel);

        var client = await OpenAsync(tunnel.ConnectAsync, tunnel.Parameters.ServerRsdPort, cancellationToken, trace).ConfigureAwait(false);
        client.Tunnel = tunnel;
        client.IsInProcessTunnel = true;
        client.PeerAddress = tunnel.Parameters.ServerAddress.ToString();
        return client;
    }

    public static async Task<RemoteServiceDiscoveryClient> ConnectAsync(string host, ushort port, CancellationToken cancellationToken = default, Action<string>? trace = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var client = await OpenAsync((p, token) => TcpTransport.ConnectAsync(host, p, token), port, cancellationToken, trace).ConfigureAwait(false);
        client.PeerAddress = host;
        return client;
    }

    internal static async Task<RemoteServiceDiscoveryClient> ConnectTunnelAsync(TunnelEndpoint endpoint, bool bridge,
        Func<ushort, CancellationToken, Task<Stream>> open, CancellationToken token)
    {
        var client = await OpenAsync(open, endpoint.Port, token, null).ConfigureAwait(false);
        client.PeerAddress = endpoint.Address;
        client.IsInProcessTunnel = bridge;
        if (endpoint.Metadata.Count > 0) client.AuxiliaryMetadata = endpoint.Metadata;
        return client;
    }

    private static async Task<RemoteServiceDiscoveryClient> OpenAsync(Func<ushort, CancellationToken, Task<Stream>> openPort,
        ushort portNumber, CancellationToken cancellationToken, Action<string>? trace)
    {
        Stream rsdStream = await openPort(portNumber, cancellationToken).ConfigureAwait(false);
        RemoteXpcConnection xpc = await RemoteXpcConnection.ConnectAsync(rsdStream, cancellationToken, trace).ConfigureAwait(false);
        try
        {
            // RSD pushes its Handshake dictionary on the server/reply channel (Stream 3) or root channel (Stream 1)
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<Dictionary<string, object?>> fromRoot = WaitForNonEmptyDictAsync(xpc.ReceiveRootMessageAsync, linked.Token);
            Task<Dictionary<string, object?>> fromReply = WaitForNonEmptyDictAsync(xpc.ReceiveReplyMessageAsync, linked.Token);
            Task<Dictionary<string, object?>> winner = await Task.WhenAny(fromRoot, fromReply).ConfigureAwait(false);
            linked.Cancel();
            Dictionary<string, object?> root = await winner.ConfigureAwait(false);

            var props = root.TryGetValue("Properties", out object? propsObj) && propsObj is Dictionary<string, object?> pDict
                ? pDict
                : new Dictionary<string, object?>(StringComparer.Ordinal);

            var services = new Dictionary<string, RsdServiceEntry>(StringComparer.Ordinal);
            if (root.TryGetValue("Services", out object? svcObj) && svcObj is Dictionary<string, object?> sDict)
            {
                foreach (var kv in sDict)
                {
                    if (kv.Value is not Dictionary<string, object?> entry)
                    {
                        continue;
                    }

                    ushort port = ParsePort(entry.GetValueOrDefault("Port"));
                    var svcProps = entry.TryGetValue("Properties", out object? sp) && sp is Dictionary<string, object?> spDict
                        ? spDict
                        : new Dictionary<string, object?>(StringComparer.Ordinal);

                    bool usesRemoteXpc = svcProps.TryGetValue("UsesRemoteXPC", out object? urx) && urx is bool b && b;
                    services[kv.Key] = new RsdServiceEntry(kv.Key, port, usesRemoteXpc, svcProps);
                }
            }

            return new RemoteServiceDiscoveryClient(openPort, xpc, services, props, root);
        }
        catch
        {
            await xpc.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public RsdServiceEntry GetService(string serviceName)
    {
        if (!services.TryGetValue(serviceName, out var entry))
        {
            throw new KeyNotFoundException($"RSD service '{serviceName}' not found. Available services: {services.Count}.");
        }

        return entry;
    }

    internal IReadOnlyList<object?> GetFeatures(string serviceName) =>
        GetService(serviceName).Properties.GetValueOrDefault("Features") as List<object?> ?? [];

    internal void RequireFeature(string serviceName, string feature)
    {
        var features = GetFeatures(serviceName);
        if (features.Count > 0 && !features.Contains(feature)) throw new NotSupportedException($"{serviceName} does not advertise {feature}.");
    }

    public Task<Stream> ConnectToServiceAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        RsdServiceEntry entry = GetService(serviceName);
        return openPort(entry.Port, cancellationToken);
    }

    internal async Task<RemoteXpcConnection> OpenMessageServiceAsync(string name, CancellationToken token) =>
        await RemoteXpcConnection.OpenAsync(await ConnectToServiceAsync(name, token).ConfigureAwait(false), true, token).ConfigureAwait(false);

    /// <summary>Connects to a Lockdown-compatible RSD service and consumes both check-in acknowledgements.</summary>
    public Task<Stream> OpenCheckedServiceAsync(string serviceName, CancellationToken cancellationToken = default) =>
        OpenCheckedServiceAsync(serviceName, cancellationToken, null);

    internal async Task<Stream> OpenCheckedServiceAsync(string serviceName, CancellationToken cancellationToken, byte[]? escrow)
    {
        var stream = await ConnectToServiceAsync(serviceName, cancellationToken).ConfigureAwait(false);
        try
        {
            var wire = new PlistServiceWire(stream);
            var request = new PlistDictionary {
                ["Label"] = "iMobileDevice.Managed", ["ProtocolVersion"] = "2", ["Request"] = "RSDCheckin"
            };
            if (escrow is { Length: > 0 }) request["EscrowBag"] = escrow;
            var checkin = await wire.ExchangeDictionaryAsync(request, cancellationToken).ConfigureAwait(false);
            Validate(checkin, "RSDCheckin");
            Validate((await wire.ReceiveAsync(cancellationToken).ConfigureAwait(false)).AsDictionary(), "StartService");
            return stream;
        }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }

        void Validate(PlistDictionary reply, string request)
        {
            if (reply.GetString("Error") is { } error) throw new IOException($"{serviceName}: {error}");
            if (reply.GetString("Request") != request) throw new InvalidDataException($"Expected {request} from {serviceName}.");
        }
    }

    private static async Task<Dictionary<string, object?>> WaitForNonEmptyDictAsync(
        Func<CancellationToken, ValueTask<XpcMessage>> reader,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            XpcMessage msg = await reader(cancellationToken).ConfigureAwait(false);
            if (msg.Body is Dictionary<string, object?> dict && dict.Count > 0)
            {
                return dict;
            }
        }
    }

    private static ushort ParsePort(object? val) => val switch
    {
        string s when ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort p) => p,
        long l => checked((ushort)l),
        ulong ul => checked((ushort)ul),
        _ => 0,
    };

    public ValueTask DisposeAsync() => xpc.DisposeAsync();
}
