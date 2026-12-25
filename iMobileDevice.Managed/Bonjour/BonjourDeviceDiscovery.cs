namespace iMobileDevice.Managed.Bonjour;

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

public sealed record RemotePairingEndpoint(string Hostname, ushort Port, string? Name);

public sealed record RsdDevice([property: System.Text.Json.Serialization.JsonPropertyName("address")] string Address,
    [property: System.Text.Json.Serialization.JsonPropertyName("port")] ushort Port, string UniqueDeviceID, string? ProductType, string? OSVersion);

public sealed partial class BonjourClient
{
    public static async Task<int> ProbeMulticastAsync(CancellationToken cancellationToken = default)
    {
        await using var transport = new UdpMdnsTransport();
        await transport.SendQueryAsync(DnsWireCodec.EncodePtrQuery(BonjourServiceTypes.Mobdev2), cancellationToken).ConfigureAwait(false);
        return transport.SuccessfulSends;
    }

    public async Task<IReadOnlyList<RemotePairingEndpoint>> FindRemotePairingAsync(bool manual = false,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var records = await BrowseAsync(manual ? BonjourServiceTypes.RemotePairingManualPairing : BonjourServiceTypes.RemotePairing,
            timeout, cancellationToken).ConfigureAwait(false);
        return records.SelectMany(record => MappedEndpoints(record).Select(ep =>
            new RemotePairingEndpoint(DisplayHost(ep), ep.Port, manual ? record.Name : null))).ToArray();
    }

    public async Task<IReadOnlyList<RsdDevice>> FindRsdDevicesAsync(TimeSpan? timeout = null, CancellationToken token = default)
    {
        const ushort port = 58783;
        var records = await BrowseAsync(BonjourServiceTypes.Remoted, timeout, token).ConfigureAwait(false);
        var devices = new List<RsdDevice>();
        foreach (var ep in records.SelectMany(MappedEndpoints).DistinctBy(e => e.FormattedAddress))
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(timeout ?? DefaultTimeout);
            try
            {
                await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(ep.FormattedAddress, port, probe.Token).ConfigureAwait(false);
                if (rsd.UniqueDeviceId is { } id) devices.Add(new(DisplayHost(ep), port, id, rsd.ProductType, rsd.OsVersion));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or System.Threading.Channels.ChannelClosedException) { }
        }
        return devices;
    }

    private static string DisplayHost(BonjourEndpoint ep) => ep.Address.IsIPv6LinkLocal && ep.InterfaceName != null
        ? $"{new IPAddress(ep.Address.GetAddressBytes())}%{ep.InterfaceName}" : ep.FormattedAddress;

    internal static IEnumerable<BonjourEndpoint> MappedEndpoints(BonjourServiceRecord record)
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();
        var networks = interfaces.SelectMany(nic => nic.GetIPProperties().UnicastAddresses.Select(ip =>
            (nic.Name, Address: ip.Address, Prefix: ip.PrefixLength))).OrderByDescending(x => x.Prefix).ToArray();
        var seen = new HashSet<string>();
        foreach (var ep in record.Endpoints)
        {
            string ip = ep.FormattedAddress;
            if (seen.Contains(ip)) continue;
            string? name = ep.Address.IsIPv6LinkLocal && ep.InterfaceIndex is > 0 ? ep.InterfaceName : null;
            if (name == null)
            {
                var address = ep.Address.GetAddressBytes();
                foreach (var subnet in networks)
                {
                    byte[] candidate = subnet.Address.GetAddressBytes();
                    if (candidate.Length != address.Length) continue;
                    int n = subnet.Prefix / 8, tail = subnet.Prefix % 8;
                    if (!candidate.AsSpan(0, n).SequenceEqual(address.AsSpan(0, n))) continue;
                    if (tail != 0 && (candidate[n] >> (8 - tail)) != (address[n] >> (8 - tail))) continue;
                    name = subnet.Name;
                    break;
                }
            }
            if (name == null) continue;
            seen.Add(ip);
            yield return ep with { InterfaceName = name };
        }
    }

    /// <summary>Discovers each reachable Wi-Fi device once. The caller owns each returned client.</summary>
    public IAsyncEnumerable<(string Hostname, LockdownClient Client)> FindMobdev2Async(string? pairRecords = null,
        bool onlyPaired = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        DiscoverMobdev2Async(null, pairRecords, onlyPaired, timeout, cancellationToken);

    /// <summary>Only return the requested phone, checking the UDID before sending any host credentials.</summary>
    public IAsyncEnumerable<(string Hostname, LockdownClient Client)> FindMobdev2ByUdidAsync(string udid,
        string? pairRecords = null, bool onlyPaired = true, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        return DiscoverMobdev2Async(UsbmuxdClient.NormalizeUdid(udid), pairRecords, onlyPaired, timeout, cancellationToken);
    }

    /// <summary>Discover and open one existing pairing. The caller owns the returned session.</summary>
    public async Task<LockdownClient> ConnectMobdev2Async(string udid, string? pairRecords = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        await foreach (var (_, client) in FindMobdev2ByUdidAsync(udid, pairRecords, true, timeout, cancellationToken).ConfigureAwait(false))
            return client;
        throw new LockdownException("No reachable paired Wi-Fi device matches the requested UDID.", "DeviceNotFound");
    }

    private async IAsyncEnumerable<(string Hostname, LockdownClient Client)> DiscoverMobdev2Async(string? udid, string? pairRecords,
        bool onlyPaired, TimeSpan? timeout, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var services = await BrowseMobdev2Async(timeout, cancellationToken).ConfigureAwait(false);
        if (services.Count == 0) yield break;
        var (records, routes) = await LoadRecordsAsync(pairRecords, cancellationToken).ConfigureAwait(false);
        await foreach (var match in OpenMobdev2Async(services, records, udid, onlyPaired, timeout, cancellationToken, routes).ConfigureAwait(false))
            yield return match;
    }

    // Some devices prohibit reading UniqueDeviceID before TLS over Wi-Fi. Prefer a network
    // route already identified by usbmuxd. Never substitute its USB entry or another address.
    internal static bool MatchesNetworkRoute(UsbmuxdDeviceInfo route, BonjourEndpoint endpoint, string? udid)
    {
        if (route.ConnectionType != UsbmuxdConnectionType.Network || route.NetworkAddress is not { Length: >= 2 } data ||
            (udid != null && !string.Equals(UsbmuxdClient.NormalizeUdid(route.SerialNumber), UsbmuxdClient.NormalizeUdid(udid),
                StringComparison.OrdinalIgnoreCase))) return false;
        var ip = endpoint.ToIPEndPoint().Address;
        // Darwin sockaddr_in and sockaddr_in6. The scope is a host-order interface index.
        if (data[0] == 16 && data[1] == 2 && data.Length >= 16)
            return new IPAddress(data.AsSpan(4, 4)).Equals(ip);
        if (data[0] != 28 || data[1] != 30 || data.Length < 28) return false;
        var address = new IPAddress(data.AsSpan(8, 16), BitConverter.ToUInt32(data, 24));
        return address.Equals(ip);
    }

    private static async Task<LockdownClient?> OpenNetworkRouteAsync(UsbmuxdDeviceInfo route, CancellationToken token)
    {
        var client = await LockdownClient.ConnectAsync(new UsbmuxdClient(), route, cancellationToken: token).ConfigureAwait(false);
        try
        {
            if (client.IsSslEnabled && string.Equals(UsbmuxdClient.NormalizeUdid(route.SerialNumber),
                UsbmuxdClient.NormalizeUdid(await client.GetStringValueAsync("UniqueDeviceID", cancellationToken: token).ConfigureAwait(false)),
                StringComparison.OrdinalIgnoreCase)) return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
        await client.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    internal static async IAsyncEnumerable<(string Hostname, LockdownClient Client)> OpenMobdev2Async(
        IEnumerable<BonjourServiceRecord> services, IReadOnlyList<PairRecord> records, string? udid, bool onlyPaired,
        TimeSpan? timeout, [EnumeratorCancellation] CancellationToken cancellationToken,
        IReadOnlyList<UsbmuxdDeviceInfo>? routes = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var endpoints = new HashSet<IPEndPoint>();
        foreach (var service in services)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int at = service.Instance.IndexOf('@');
            if (at < 0) continue;
            var exact = records.Where(r => string.Equals(r.WiFiMacAddress, service.Instance[..at], StringComparison.OrdinalIgnoreCase)).ToArray();
            var candidates = (exact.Length == 0 ? records : exact).Where(r => MatchesTags(r.HostId, service.TxtRecords))
                .Cast<PairRecord?>().ToList();
            if (!onlyPaired) candidates.Add(null);
            var mapped = MappedEndpoints(service).ToArray();
            var routed = mapped.Select(ep => (Endpoint: ep, Route: routes?.FirstOrDefault(r => MatchesNetworkRoute(r, ep, udid))))
                .OrderByDescending(pair => pair.Route != null);
            foreach (var (ep, route) in routed)
            {
                if (endpoints.Contains(ep.ToIPEndPoint())) continue;
                LockdownClient? client = null;
                if (route != null)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
                    try { client = await OpenNetworkRouteAsync(route, limit.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or SocketException or LockdownException or UsbmuxdException
                        or AuthenticationException or OperationCanceledException) { cancellationToken.ThrowIfCancellationRequested(); }
                }
                foreach (var record in candidates)
                {
                    if (client != null) break;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
                    try
                    {
                        // mobdev2 can advertise the sync port while Lockdown listens on 62078.
                        ushort port = ep.Port == 32498 ? LockdownClient.LockdownPort : ep.Port;
                        client = await LockdownClient.ConnectTcpCoreAsync(ep.FormattedAddress, port, record, udid, true, deadline.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (LockdownException ex) when (ex.ErrorCode == "DeviceMismatch") { break; }
                    catch (Exception ex) when (ex is IOException or SocketException or LockdownException or AuthenticationException or OperationCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                if (client == null) continue;
                endpoints.Add(ep.ToIPEndPoint());
                if (!seen.Add(UsbmuxdClient.NormalizeUdid(client.Device.SerialNumber)!))
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                yield return (DisplayHost(ep), client);
                if (udid != null) yield break;
                break;
            }
        }
    }

    private static bool MatchesTags(string hostId, IReadOnlyDictionary<string, string?> txt)
    {
        if (!txt.TryGetValue("identifier", out var id) || string.IsNullOrEmpty(id)) return true;
        byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA512, Encoding.UTF8.GetBytes(hostId), 32);
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(id)).AsSpan(0, 8);
        bool found = false;
        foreach (var (name, value) in txt)
        {
            if (!(name == "authTag" || name.StartsWith("authTag#", StringComparison.Ordinal)) || value == null) continue;
            try
            {
                var tag = Convert.FromBase64String(value);
                found = true;
                if (expected.SequenceEqual(tag)) return true;
            }
            catch (FormatException) { }
        }
        return !found;
    }

    private static async Task<(List<PairRecord> Records, IReadOnlyList<UsbmuxdDeviceInfo> Routes)> LoadRecordsAsync(
        string? path, CancellationToken token)
    {
        var result = new List<PairRecord>();
        var store = PairRecordStore.Default;
        foreach (var folder in path == null ? new[] { store.SystemDirectory, store.LocalDirectory } : new[] { path })
        {
            string[] files;
            try { files = File.Exists(folder) ? [folder] : Directory.GetFiles(folder, "*.plist"); }
            catch (Exception ex) when (path == null && ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string file in files)
            {
                try
                {
                    var plist = PlistSerializer.Parse(await File.ReadAllBytesAsync(file, token).ConfigureAwait(false)).AsDictionary();
                    if (plist.ContainsKey("HostCertificate")) result.Add(PairRecord.FromPlist(plist));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or System.Xml.XmlException or LockdownException) { }
            }
        }
        if (path != null) return (result, []);
        IReadOnlyList<UsbmuxdDeviceInfo> routes = [];
        var mux = new UsbmuxdClient();
        try
        {
            routes = await mux.ListDevicesAsync(token).ConfigureAwait(false);
            foreach (var device in routes)
                if (await mux.ReadPairRecordAsync(device.SerialNumber, token).ConfigureAwait(false) is { } record)
                    result.Add(record);
        }
        catch (Exception ex) when (ex is UsbmuxdException or SocketException or IOException) { }
        return (result, routes);
    }
}
