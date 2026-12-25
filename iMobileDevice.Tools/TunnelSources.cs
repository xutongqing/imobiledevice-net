namespace iMobileDevice.Tools;

using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using iMobileDevice.Managed;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

internal static partial class TunnelDaemon
{
    // Each source owns its routes. Losing a Wi-Fi link cannot evict a USB route.
    private sealed class Directory : ConcurrentDictionary<string, Route>
    {
        internal Directory() : base(StringComparer.OrdinalIgnoreCase) { }
    }

    internal sealed record Route(string Id, string Host, ushort Port, string? Name, string? Origin,
        string? Metadata, Func<ushort, CancellationToken, Task<Stream>> Open)
    {
        public object Listing => new Dictionary<string, object?> {
            ["tunnel-address"] = Host, ["tunnel-port"] = Port, ["interface"] = Name,
            ["origin"] = Origin, ["auxiliary-metadata"] = Metadata, ["bridge"] = Origin != null
        };
    }

    private static Route Local(string id, string name, CoreDeviceTunnelParameters p) =>
        new(id, p.ServerAddress.ToString(), p.ServerRsdPort, name, null, null,
            (port, ct) => TcpTransport.ConnectAsync(p.ServerAddress.ToString(), port, ct));

    private static async Task ServeAsync(LockdownClient client, string id, Directory routes, bool userspace, CancellationToken token)
    {
        if (!userspace)
        {
            await ExternalTunnel.RunAsync(client, (name, p) => routes[id] = Local(id, name, p), token);
            return;
        }
        await using var tunnel = new UserspaceTcpTunnel(await CoreDeviceProxyClient.ConnectAsync(client, token));
        var parameters = tunnel.Parameters;
        routes[id] = new(id, parameters.ServerAddress.ToString(), parameters.ServerRsdPort,
            "userspace", "userspace", null, tunnel.ConnectAsync);
        await tunnel.Completion.WaitAsync(token);
    }

    private static async Task MonitorMobdevAsync(string id, Directory routes, bool userspace, CancellationToken token)
    {
        while (true)
        {
            try
            {
                await using var client = await new BonjourClient().ConnectMobdev2Async(id, cancellationToken: token);
                await ServeAsync(client, id, routes, userspace, token);
            }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException or LockdownException)
            {
                Console.Error.WriteLine($"mobdev2: {e.Message}");
            }
            finally { routes.TryRemove(id, out _); }
            await Task.Delay(5000, token);
        }
    }

    internal static Uri Upstream(string value)
    {
        if (!value.Contains("://")) value = "http://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0 || url.PathAndQuery != "/" || url.Fragment.Length != 0 || url.Port == 0)
            throw new ArgumentException("Expected a tunneld host[:port] or HTTP(S) root URL.");
        var authority = value.Split("://", 2)[1].TrimEnd('/');
        return authority.LastIndexOf(':') <= authority.LastIndexOf(']') ? new UriBuilder(url) { Port = 49151 }.Uri : url;
    }

    private static async Task MonitorUpstreamAsync(Uri url, string? requested, Directory routes, CancellationToken token)
    {
        var client = new TunnelDaemonClient(url, true);
        while (true)
        {
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var item in await client.ListAsync(token))
                {
                    if (requested != null && !string.Equals(requested, UsbmuxdClient.NormalizeUdid(item.Udid), StringComparison.OrdinalIgnoreCase)) continue;
                    // Do not re-export another aggregator's routes (including our own).
                    if (item.IsFederated) continue;
                    string key = item.Udid + "@" + item.Address;
                    live.Add(key);
                    routes[key] = new(item.Udid, item.Address, item.Port, item.Interface, url.Authority,
                        item.Metadata.Count == 0 ? null : Convert.ToBase64String(PlistSerializer.WriteBinary(item.Metadata)),
                        (port, ct) => client.OpenSocketAsync(item, port, ct));
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or IOException or
                JsonException or OperationCanceledException or InvalidDataException) { }
            foreach (var key in routes.Keys)
                if (!live.Contains(key)) routes.TryRemove(key, out _);
            await Task.Delay(2000, token);
        }
    }
}
