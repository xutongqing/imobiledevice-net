namespace iMobileDevice.Tools;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Channels;
using iMobileDevice.Managed;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemotePairing;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

internal static partial class Program
{
    internal static async Task<int> SubscribeAsync(Arguments args, Func<Arguments, CancellationToken, Task<int>> run, CancellationToken token)
    {
        if (!args.Reconnecting) throw new ArgumentException("Not a subscription.");
        int delay = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long start = Environment.TickCount64;
            try
            {
                int code = await run(args, token);
                if (code != 0) return code;
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is SocketException or TimeoutException or OperationCanceledException
                or ChannelClosedException or WebSocketException or HttpRequestException or UsbmuxdException
                or LockdownException { ErrorCode: "DeviceNotFound" or "InvalidConnection" }
                or IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException))
            { Console.Error.WriteLine(e.Message); }
            if (Environment.TickCount64 - start > 30000) delay = 1;
            Console.Error.WriteLine($"Subscription disconnected. Retrying in {delay}s.");
            args.AppendOutput = true;
            await Task.Delay(TimeSpan.FromSeconds(delay), token);
            delay = Math.Min(15, delay * 2);
        }
    }

    internal static (string Host, ushort Port) ParseHost(string value, ushort defaultPort)
    {
        // IPAddress.TryParse accepts a bracketed IPv6 literal with a trailing
        // port on some runtimes, discarding the port and translating scope names.
        if (!value.StartsWith('[') && IPAddress.TryParse(value, out _)) return (value, defaultPort);
        if (value.IndexOfAny(['/', '?', '#', '@', ' ', '\\']) >= 0 || value.EndsWith(':') ||
            !Uri.TryCreate("tcp://" + value, UriKind.Absolute, out var uri) || uri.Port == 0 || uri.Host.Length == 0)
            throw new ArgumentException("Expected HOST or HOST:PORT (bracket IPv6 addresses with a port).");
        return (uri.DnsSafeHost, uri.IsDefaultPort ? defaultPort : checked((ushort)uri.Port));
    }

    internal static async Task<LockdownClient> MobdevAsync(Arguments args, UsbmuxdClient mux, PairRecordStore store, CancellationToken token)
    {
        string? id = args.Value("--udid");
        if (args.Value("--mobdev2-host") is { } endpoint)
        {
            var (host, port) = ParseHost(endpoint, 62078);
            if (id == null)
            {
                await using var probe = await LockdownClient.ConnectTcpAsync(host, port, cancellationToken: token);
                id = probe.Device.SerialNumber;
                if (id == host) throw new InvalidDataException("The host did not advertise a UDID. Specify --udid.");
                CheckIdentity(null, id);
            }
            // On macOS the pairing may be accessible only through usbmuxd. Read
            // the one selected record, but keep the actual session on this host.
            PairRecord? record;
            try { record = await store.FindAsync(id, mux, token); }
            catch (Exception e) when (e is SocketException or UsbmuxdException or IOException)
            {
                record = await store.FindAsync(id, null, token);
            }
            if (record == null) throw new LockdownException("No saved pairing for the selected phone.", "InvalidHostID");
            return await LockdownClient.ConnectTcpWithRetryAsync(host, id, record, port, cancellationToken: token);
        }
        var browser = new BonjourClient();
        if (id != null) return await browser.ConnectMobdev2Async(id, cancellationToken: token);
        LockdownClient? chosen = null;
        try
        {
            await foreach (var (_, device) in browser.FindMobdev2Async(onlyPaired: true, cancellationToken: token))
            {
                if (chosen == null) { chosen = device; continue; }
                await device.DisposeAsync();
                throw new ArgumentException("Multiple paired phones. Select one with --udid.");
            }
            return chosen ?? throw new IOException("No paired mobdev2 phone.");
        }
        catch { if (chosen != null) await chosen.DisposeAsync(); throw; }
    }

    private static async Task<PairedRemoteEndpoint> DirectRemoteAsync(string endpoint, CancellationToken token)
    {
        var (host, port) = ParseHost(endpoint, 49152);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using var probe = await TcpTransport.ConnectAsync(host, port, deadline.Token);
        var peer = (await RemotePairingHandshake.ReadAsync(probe, deadline.Token))["peerDeviceInfo"];
        string? key = (string?)peer?["identifier"] ?? (string?)peer?["udid"];
        if (string.IsNullOrWhiteSpace(key) || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new InvalidDataException("Invalid RemotePairing identity.");
        return new(host, port, key) { SavedUdid = RemotePairingRecords.SavedUdid(key) };
    }

    internal static void ConfirmWirelessIdentity(Arguments args, PairedRemoteEndpoint device, string? actual)
    {
        string? requested = args.Value("--udid");
        string? saved = string.IsNullOrWhiteSpace(device.SavedUdid) ? null : device.SavedUdid;
        if (saved != null) CheckIdentity(saved, actual);
        if (saved == null || !RsdTunnel.Matches(requested, device.Identifier))
            CheckIdentity(requested, actual);
        args.PinVerifiedDevice(actual!);
    }

    private static async Task<int> SelectedTransportAsync(Arguments args, CancellationToken token)
    {
        var mux = new UsbmuxdClient();
        string? id = args.Value("--udid");
        if (args.Has("--mobdev2") || args.Has("--mobdev2-host"))
        {
            await using var phone = await MobdevAsync(args, mux, PairRecordStore.Default, token);
            CheckIdentity(id, phone.Device.SerialNumber);
            if (DeviceSelection.RequiresUniqueTarget(args)) DeviceSelection.ForDataChange(args, [phone.Device]);
            args.Pin(phone.Device.SerialNumber);
            if (args.Has("--reconnect") || args.Has("--enable-post-restart"))
                throw new ArgumentException("Post-restart waiting requires usbmux.");
            return await DispatchLockdownAsync(args, phone, mux, token);
        }
        if (args.Has("--native"))
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("--native requires macOS.");
            await using var helper = await NativeRemotedTunnel.Helper.StartAsync(TimeSpan.FromSeconds(3), true, token);
            var (peer, address, port) = await helper.OpenEndpointAsync(id, token);
            await using var rsd = await RemoteServiceDiscoveryClient.ConnectWithMetadataAsync(address, port,
                RemoteServiceDiscoveryClient.DecodeAuxiliaryMetadata(peer.kvs), token);
            CheckIdentity(peer.udid, rsd.UniqueDeviceId);
            await RemoteAsync(args, rsd, token);
        }
        else if (args.Has("--remotepairing") || args.Has("--remotepairing-host"))
        {
            var device = args.Value("--remotepairing-host") is { } endpoint ? await DirectRemoteAsync(endpoint, token)
                : WirelessTunnel.Select(await new BonjourClient().FindPairedRemoteDevicesAsync(token: token), id);
            await WirelessTunnel.RunAsync(device, (_, _) => { }, token, useProxy: async (proxy, ct) =>
            {
                await using var tcp = new UserspaceTcpTunnel(proxy);
                await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tcp, ct);
                ConfirmWirelessIdentity(args, device, rsd.UniqueDeviceId);
                await RemoteAsync(args, rsd, ct);
            });
        }
        else
        {
            if (id == null)
            {
                try { id = DeviceSelection.ForDataChange(args, await mux.ListDevicesAsync(token)).SerialNumber; }
                catch (Exception e) when (!DeviceSelection.RequiresUniqueTarget(args) &&
                    e is IOException or SocketException or UsbmuxdException)
                {
                    var wireless = WirelessTunnel.Select(await new BonjourClient().FindPairedRemoteDevicesAsync(token: token), null);
                    id = wireless.SavedUdid ?? throw new InvalidDataException("Select a paired phone with --udid.");
                }
            }
            Task<RsdTunnel> Open(CancellationToken ct) => RsdTunnel.OpenPreferredAsync(id, new()
            {
                Usbmuxd = mux, AllowNative = false, RemotePairing = RemotePairingTransport.ConnectAsync
            }, ct);
            bool screen = args.Command == "developer core-device display serve-web";
            async Task<RsdTunnel> ReopenUsb(CancellationToken ct)
            {
                await using var phone = await ScreenCaptureSources.ConnectUsbAsync(id, ct);
                return await RsdTunnel.OpenUserspaceAsync(phone, ct);
            }
            bool usb = screen && await mux.SelectDeviceAsync(id, UsbmuxdConnectionType.Usb, token) != null;
            await using var tunnel = usb ? await ReopenUsb(token) : await Open(token);
            if (screen && new CoreDeviceClient(tunnel.Rsd).UsesFrameDisplay)
                await DisplayCommands.RunAsync(args, new CoreDeviceClient(tunnel.Rsd), token, reopen: usb ? ReopenUsb : Open);
            else await RemoteAsync(args, tunnel.Rsd, token);
        }
        return 0;
    }

    private static string? Preference => Environment.GetEnvironmentVariable("IMOBILEDEVICE_DEFAULT_FALLBACK")
        ?? Environment.GetEnvironmentVariable("PYMOBILEDEVICE3_DEFAULT_FALLBACK");

    private static bool CanDiscoverRemote(Arguments args) => args.CommonTransport &&
        !args.Has("--usbmux-address") && !args.Has("--usbmux") && !DeviceSelection.RequiresUniqueTarget(args)
        && (args.Command.StartsWith("developer dvt ") && args.Command != "developer dvt xcuitest" ||
            args.Command.StartsWith("developer core-device ") || args.Command is "remote rsd-info" or "remote service");

    private static async Task RunWithoutMuxAsync(Arguments args, CancellationToken token)
    {
        string? target = args.Value("--udid");
        // Collect identities before establishing a session. Never
        // resolve an ambiguous selection by trying a different transport.
        if (target == null)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? id)
            {
                if (UsbmuxdClient.NormalizeUdid(id) is { Length: > 0 } value) ids.Add(value);
            }
            try
            {
                foreach (var item in await new TunnelDaemonClient().ListAsync(token)) Add(item.Udid);
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or OperationCanceledException) { }
            try
            {
                foreach (var item in await new BonjourClient().FindPairedRemoteDevicesAsync(token: token)) Add(item.SavedUdid);
            }
            catch (Exception e) when (e is IOException or SocketException) { }
            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    foreach (var peer in await NativeRemotedTunnel.DiscoverAsync(token: token)) Add(peer.Udid);
                }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { }
            }
            if (ids.Count == 0) throw new IOException("No paired device was found.");
            if (ids.Count != 1) throw new ArgumentException("Multiple remote devices. Specify --udid.");
            target = ids.Single();
        }
        await using var tunnel = await PreferredAsync(target, null, token);
        await RemoteAsync(args, tunnel.Rsd, token);
    }

    internal static string[] RouteOrder(string? preferred, bool mac, Version? version)
    {
        List<string> order = [];
        switch (preferred?.Trim().ToLowerInvariant())
        {
            case "native" when mac: order.Add("native"); break;
            case "tunneld": order.Add("tunneld"); break;
        }
        if (version == null || version >= new Version(17, 4)) order.Add("userspace");
        order.Add("remotepairing");
        if (mac) order.Add("native");
        order.Add("tunneld");
        return order.Distinct().ToArray();
    }

    // Only opening the transport can be retried. Dispatch the operation exactly once.
    private static Task<RsdTunnel> PreferredAsync(LockdownClient phone, CancellationToken token) =>
        PreferredAsync(phone.Device.SerialNumber, phone, token);

    private static async Task<RsdTunnel> PreferredAsync(string id, LockdownClient? phone, CancellationToken token)
    {
        Version? version = null;
        if (phone != null)
            Version.TryParse(await phone.GetStringValueAsync("ProductVersion", cancellationToken: token), out version);
        var routes = new Dictionary<string, Func<CancellationToken, Task<RsdTunnel>>>
        {
            ["native"] = ct => NativeRemotedTunnel.OpenAsync(id, token: ct),
            ["remotepairing"] = async ct => await RsdTunnel.OpenUserspaceAsync(id,
                await RemotePairingTransport.ConnectAsync(id, ct), ct),
            ["tunneld"] = ct => RsdTunnel.AttachAsync(id, RsdTransport.TunnelDaemon, null,
                t => new TunnelDaemonClient().GetDeviceAsync(id, t), ct)
        };
        if (phone != null) routes["userspace"] = ct => RsdTunnel.OpenUserspaceAsync(phone, ct);
        var order = RouteOrder(Preference, OperatingSystem.IsMacOS(), version);
        return await RsdTunnel.TryRoutesAsync(order.Where(routes.ContainsKey).Select(k => routes[k]),
            TimeSpan.FromSeconds(25), token);
    }
}
