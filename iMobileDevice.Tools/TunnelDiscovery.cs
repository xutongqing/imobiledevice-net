namespace iMobileDevice.Tools;

using System.Net.Sockets;
using iMobileDevice.Managed;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

internal static partial class TunnelDaemon
{
    internal static (bool Usb, bool MuxUsb, bool MuxNetwork, bool Wifi, bool Mobdev) Sources(Arguments args, string? connection)
    {
        if (connection is not (null or "usb" or "network" or "wifi" or "wi-fi"))
            throw new ArgumentException("Select usb, network or wifi.");
        bool defaults = connection == null && !args.Has("--upstream");
        bool mux = args.Toggle("--usbmux", defaults || connection is "usb" or "network" || args.Value("--usbmux") != null);
        return (args.Toggle("--usb", defaults || connection == "usb"), mux && connection != "network",
            mux && connection != "usb", args.Toggle("--wifi", defaults || connection is "wifi" or "wi-fi"),
            args.Toggle("--mobdev2", defaults));
    }

    // One independently supervised session per device and source. A missed mDNS
    // response is not a disconnect: the active transport owns its lifetime.
    private static async Task DiscoverAsync(string kind, string? requested, Directory routes, Arguments args,
        CancellationToken token, bool quic, byte[]? pin)
    {
        var browser = new BonjourClient();
        var active = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        bool userspace = args.Has("--userspace");
        bool Wanted(string id) => requested == null ||
            string.Equals(UsbmuxdClient.NormalizeUdid(id), requested, StringComparison.OrdinalIgnoreCase);

        async Task Maintain(string id, Func<Task> start)
        {
            try { await start(); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"{kind}: {e.Message}");
            }
            finally { routes.TryRemove(id, out _); }
        }
        async Task Scan()
        {
            if (kind == "mobdev2")
            {
                var found = requested == null ? browser.FindMobdev2Async(onlyPaired: true, cancellationToken: token)
                    : browser.FindMobdev2ByUdidAsync(requested, cancellationToken: token);
                await foreach (var (_, client) in found)
                {
                    var id = client.Device.SerialNumber;
                    if (!Wanted(id) || active.ContainsKey(id)) { await client.DisposeAsync(); continue; }
                    active[id] = Maintain(id, async () =>
                    {
                        await using var owned = client;
                        await ServeAsync(client, id, routes, userspace, token);
                    });
                }
            }
            else if (kind == "wifi")
            {
                foreach (var device in await browser.FindPairedRemoteDevicesAsync(token: token))
                {
                    string id = device.SavedUdid ?? device.Identifier;
                    if ((!Wanted(id) && !Wanted(device.Identifier)) || active.ContainsKey(id)) continue;
                    active[id] = Maintain(id, () => WirelessTunnel.RunAsync(device,
                        (name, p) => routes[id] = Local(id, name, p), token, quic, pin, QuicPacketStream.IdleMilliseconds(args),
                        userspace ? (proxy, ct) => ServeProxyAsync(proxy, id, routes, ct) : null));
                }
            }
            else
            {
                var devices = new List<RsdDevice>();
                if (OperatingSystem.IsMacOS())
                {
                    try { devices.AddRange(await NativeRemotedTunnel.DiscoverUsbAsync(TimeSpan.FromSeconds(2), token)); }
                    catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
                    { Console.Error.WriteLine(e.Message); }
                }
                var native = devices.Select(d => d.UniqueDeviceID).ToHashSet(StringComparer.OrdinalIgnoreCase);
                devices.AddRange(await browser.FindRsdDevicesAsync(token: token));
                foreach (var device in devices)
                {
                    var id = device.UniqueDeviceID;
                    if (!Wanted(id) || active.ContainsKey(id)) continue;
                    active[id] = Maintain(id, async () =>
                    {
                        // macOS remoted owns the NCM socket. Open its paired tunnel
                        // instead of taking the system RSD connection away from it.
                        if (!quic && native.Contains(id))
                        {
                            await using var helper = await NativeRemotedTunnel.Helper.StartAsync(TimeSpan.FromSeconds(2), true, token);
                            var (peer, host, port) = await helper.OpenEndpointAsync(id, token);
                            routes[id] = new(id, host, port, "usb-rsd", null, peer.kvs,
                                (number, ct) => TcpTransport.ConnectAsync(host, number, ct));
                            var exit = helper.WaitForExitAsync(token);
                            while (true)
                            {
                                var delay = Task.Delay(5000, token);
                                if (await Task.WhenAny(delay, exit) != delay) break;
                                token.ThrowIfCancellationRequested();
                                var current = await NativeRemotedTunnel.DiscoverUsbAsync(TimeSpan.FromSeconds(2), token);
                                if (!current.Any(r => RsdTunnel.Matches(r.UniqueDeviceID, id))) break;
                            }
                            return;
                        }
                        await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(device.Address, device.Port, token);
                        Program.CheckIdentity(id, rsd.UniqueDeviceId);
                        await WirelessTunnel.RunUsbAsync(args, rsd, token,
                            userspace ? (proxy, ct) => ServeProxyAsync(proxy, id, routes, ct) : null,
                            (name, p) => routes[id] = Local(id, name, p));
                    });
                }
            }
        }
        try
        {
            while (true)
            {
                foreach (var id in active.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToArray())
                    active.Remove(id);
                try { await Scan(); }
                catch (Exception e) when (!token.IsCancellationRequested && e is SocketException or IOException or TimeoutException
                    or LockdownException or UnauthorizedAccessException or System.Net.NetworkInformation.NetworkInformationException)
                { Console.Error.WriteLine($"{kind} discovery: {e.Message}"); }
                await Task.Delay(5000, token);
            }
        }
        finally { await Task.WhenAll(active.Values); }
    }
}
