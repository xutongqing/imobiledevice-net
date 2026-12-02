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
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException) { }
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
            string ip = Convert.ToHexString(ep.Address.GetAddressBytes());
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
    public async IAsyncEnumerable<(string Hostname, LockdownClient Client)> FindMobdev2Async(string? pairRecords = null,
        bool onlyPaired = false, TimeSpan? timeout = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var records = await LoadRecordsAsync(pairRecords, cancellationToken).ConfigureAwait(false);
        foreach (var service in await BrowseMobdev2Async(timeout, cancellationToken).ConfigureAwait(false))
        {
            int at = service.Instance.IndexOf('@');
            if (at < 0) continue;
            var exact = records.FirstOrDefault(r => string.Equals(r.WiFiMacAddress, service.Instance[..at], StringComparison.OrdinalIgnoreCase));
            var candidates = (exact == null ? records : [exact]).Where(r => MatchesTags(r.HostId, service.TxtRecords)).ToList();
            foreach (var ep in MappedEndpoints(service))
            {
                LockdownClient? client = null;
                foreach (var record in candidates.Cast<PairRecord?>().Concat(onlyPaired ? [] : new PairRecord?[] { null }))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
                    try
                    {
                        client = await LockdownClient.ConnectTcpAsync(ep.FormattedAddress, ep.Port, record, deadline.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or LockdownException or AuthenticationException or OperationCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                if (client == null) continue;
                yield return (DisplayHost(ep), client);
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

    private static async Task<List<PairRecord>> LoadRecordsAsync(string? path, CancellationToken token)
    {
        var result = new List<PairRecord>();
        var system = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Apple", "Lockdown")
            : OperatingSystem.IsMacOS() ? "/var/db/lockdown" : "/var/lib/lockdown";
        foreach (var folder in path == null ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pymobiledevice3"), system } : new[] { path })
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
        if (path != null) return result;
        var mux = new UsbmuxdClient();
        try
        {
            foreach (var device in await mux.ListDevicesAsync(token).ConfigureAwait(false))
                if (await mux.ReadPairRecordAsync(device.SerialNumber, token).ConfigureAwait(false) is { } record)
                    result.Add(record);
        }
        catch (UsbmuxdException) { }
        return result;
    }
}
