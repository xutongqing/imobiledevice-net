namespace iMobileDevice.Tools;

using System.Collections.Concurrent;
using System.Text.Json;
using iMobileDevice.Managed;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Tunnel;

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
        internal string[] Via { get; init; } = [];
        internal Probe Health { get; } = new();
        internal JsonElement? Reported { get; init; }
        internal Func<ushort, int, CancellationToken, Task<Stream>>? Forward { get; init; }
        public object Listing => new Dictionary<string, object?> {
            ["tunnel-address"] = Host, ["tunnel-port"] = Port, ["interface"] = Name,
            ["origin"] = Origin, ["via"] = Via, ["device-info"] = Reported ?? Health.Info, ["auxiliary-metadata"] = Metadata, ["bridge"] = Origin != null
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
        await ServeProxyAsync(await CoreDeviceProxyClient.ConnectAsync(client, token), id, routes, token);
    }

    private static async Task ServeProxyAsync(CoreDeviceProxyClient proxy, string id, Directory routes, CancellationToken token)
    {
        await using var tunnel = new UserspaceTcpTunnel(proxy);
        var parameters = tunnel.Parameters;
        routes[id] = new(id, parameters.ServerAddress.ToString(), parameters.ServerRsdPort,
            "userspace", "userspace", null, tunnel.ConnectAsync);
        await tunnel.Completion.WaitAsync(token);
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

}
