namespace iMobileDevice.Tools;

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.Json;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

internal static partial class TunnelDaemon
{
    private sealed record Worker(int DeviceId, CancellationTokenSource Lifetime, Task Running);

    internal static async Task RunAsync(Arguments args, UsbmuxdClient mux, CancellationToken token)
    {
        var pin = QuicPacketStream.ParseProtocol(args, out bool quic);
        var connection = (args.Value("--connection-type") ?? "usb").ToLowerInvariant();
        if (connection is not ("usb" or "network" or "wifi" or "wi-fi"))
            throw new ArgumentException("Select usb, network or wifi.");
        var udid = UsbmuxdClient.NormalizeUdid(args.Value("--udid"));
        bool wifi = args.Toggle("--wifi", connection is "wifi" or "wi-fi");
        bool usb = args.Toggle("--usb", connection == "usb" && !args.Has("--wifi") && !args.Has("--mobdev2"));
        bool network = connection == "network" && !args.Has("--no-usbmux");
        bool mobdev = args.Toggle("--mobdev2", false);
        bool userspace = args.Has("--userspace");
        var upstreams = args.Values("--upstream").Select(Upstream).Distinct().ToArray();
        if (!usb && !wifi && !network && !mobdev && upstreams.Length == 0)
            throw new ArgumentException("Enable a device source or specify --upstream.");
        if (!wifi && quic) throw new NotSupportedException("QUIC requires --connection-type wifi.");
        if ((wifi || mobdev) && udid == null) throw new ArgumentException("Specify --udid for automatic Wi-Fi reconnection.");
        string host = args.Value("--host") ?? "127.0.0.1";
        if (host == "localhost") host = "127.0.0.1";
        if (!IPAddress.TryParse(host, out var address)) throw new ArgumentException("Expected a local IP address for --host.");
        int port = args.Number("--port", 49151);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        bool bridge = args.Has("--websocket") || userspace || upstreams.Length > 0;
        if (bridge && !IPAddress.IsLoopback(address)) throw new ArgumentException("--websocket requires a loopback address.");
        if (args.Has("--daemonize")) { await ForwardCommand.StartBackgroundAsync(token); return; }
        string? ready = ForwardCommand.DetachIfRequested();
        var sessions = new List<Task>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new HttpListener();
        var prefix = new UriBuilder("http", address.ToString(), port).Uri.AbsoluteUri;
        server.Prefixes.Add(address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ? $"http://*:{port}/" : prefix);
        server.Start();
        await ForwardCommand.SignalReadyAsync(ready, token);
        Console.Error.WriteLine($"{connection} tunnel listing at {prefix}");
        var sources = new List<Directory>();
        var monitors = new List<Task>();
        Directory Source()
        {
            var source = new Directory();
            sources.Add(source);
            return source;
        }
        if (usb) monitors.Add(MonitorAsync(mux, udid, UsbmuxdConnectionType.Usb, Source(), lifetime.Token, userspace));
        if (network) monitors.Add(MonitorAsync(mux, udid, UsbmuxdConnectionType.Network, Source(), lifetime.Token, userspace));
        if (wifi) monitors.Add(MonitorWifiAsync(udid!, Source(), lifetime.Token, quic, pin, QuicPacketStream.IdleMilliseconds(args)));
        if (mobdev) monitors.Add(MonitorMobdevAsync(udid!, Source(), userspace, lifetime.Token));
        foreach (var upstream in upstreams)
            monitors.Add(MonitorUpstreamAsync(upstream, udid, Source(), lifetime.Token));
        var monitor = Task.WhenAny(monitors);
        try
        {
            while (true)
            {
                var accept = server.GetContextAsync().WaitAsync(lifetime.Token);
                if (await Task.WhenAny(accept, monitor) == monitor) { await await monitor; break; }
                var routes = sources.SelectMany(s => s.Values).GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.DistinctBy(r => r.Host).ToArray(), StringComparer.OrdinalIgnoreCase);
                var context = await accept;
                if (bridge && context.Request.IsWebSocketRequest && context.Request.Url?.AbsolutePath == "/connect")
                {
                    sessions.RemoveAll(t => t.IsCompleted);
                    if (sessions.Count >= 16) context.Response.StatusCode = 503;
                    else if (context.Request.Headers["Origin"] != null || context.Request.Headers["Host"] != new Uri(prefix).Authority)
                        context.Response.StatusCode = 403;
                    else if (context.Request.QueryString["udid"] is string id && routes.TryGetValue(id, out var paths) &&
                        paths.FirstOrDefault(r => context.Request.QueryString["address"] is not string requested || r.Host == requested) is { } route &&
                        ushort.TryParse(context.Request.QueryString["port"] ?? route.Port.ToString(), out var target) && target != 0)
                    {
                        sessions.Add(BridgeAsync(context, route, target, lifetime.Token));
                        continue;
                    }
                    else context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }
                try
                {
                    if (context.Request.HttpMethod != "GET") context.Response.StatusCode = 405;
                    else if (context.Request.Url?.AbsolutePath != "/") context.Response.StatusCode = 404;
                    else
                    {
                        byte[] json = JsonSerializer.SerializeToUtf8Bytes(routes.ToDictionary(p => p.Key, p => p.Value.Select(r => r.Listing)));
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = json.Length;
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        await context.Response.OutputStream.WriteAsync(json, timeout.Token);
                    }
                }
                catch (Exception e) when (e is HttpListenerException or IOException || e is OperationCanceledException && !lifetime.IsCancellationRequested) { }
                finally { context.Response.Close(); }
            }
        }
        finally
        {
            lifetime.Cancel();
            server.Stop();
            await Task.WhenAll(sessions);
            try { await Task.WhenAll(monitors); } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    internal static IPEndPoint? Resolve(string? id, string? address, string? port, IDictionary<string, object[]> listings)
    {
        if (string.IsNullOrEmpty(id) || !listings.TryGetValue(id, out var rows)) return null;
        foreach (var row in rows.OfType<Dictionary<string, object?>>())
        {
            if (row.GetValueOrDefault("tunnel-address") is not string host || !IPAddress.TryParse(host, out var ip)) continue;
            if (address != null && address != host) continue;
            if (ushort.TryParse(port ?? row.GetValueOrDefault("tunnel-port")?.ToString(), out var number) && number != 0)
                return new(ip, number);
        }
        return null;
    }

    private static async Task BridgeAsync(HttpListenerContext context, Route route, ushort port, CancellationToken token)
    {
        try
        {
            using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(TimeSpan.FromSeconds(10));
            await using var device = await route.Open(port, stop.Token);
            stop.CancelAfter(Timeout.Infinite);
            await RelayAsync(socket, device, stop.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpListenerException or IOException or SocketException or
            OperationCanceledException or ObjectDisposedException or InvalidOperationException or HttpRequestException) { }
    }

    internal static async Task RelayAsync(WebSocket socket, Stream device, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task ToDevice()
        {
            byte[] bytes = new byte[65536];
            while (true)
            {
                var message = await socket.ReceiveAsync(bytes.AsMemory(), stop.Token);
                if (message.MessageType != WebSocketMessageType.Binary) return;
                await device.WriteAsync(bytes.AsMemory(0, message.Count), stop.Token);
            }
        }
        async Task ToSocket()
        {
            byte[] bytes = new byte[65536];
            int size;
            while ((size = await device.ReadAsync(bytes, stop.Token)) > 0)
                await socket.SendAsync(bytes.AsMemory(0, size), WebSocketMessageType.Binary, true, stop.Token);
        }
        Task read = ToDevice(), write = ToSocket();
        try { await await Task.WhenAny(read, write); }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(read, write); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        }
    }

    private static async Task MonitorWifiAsync(string udid, Directory listings, CancellationToken token, bool quic, byte[]? pin, int idleMilliseconds)
    {
        var browser = new BonjourClient();
        string? lastError = null, pinned = null;
        while (true)
        {
            try
            {
                var endpoints = await browser.FindPairedRemoteDevicesAsync(token: token);
                var device = WirelessTunnel.Select(endpoints, udid);
                if (pinned != null && device.Identifier != pinned)
                    throw new InvalidDataException("The paired device identifier changed during reconnect.");
                pinned = device.Identifier;
                string serial = string.IsNullOrEmpty(device.SavedUdid) ? device.Identifier : device.SavedUdid;
                try
                {
                    await WirelessTunnel.RunAsync(device, (name, p) =>
                    {
                        listings[serial] = Local(serial, name, p);
                        lastError = null;
                    }, token, quic, pin, idleMilliseconds);
                }
                finally { listings.TryRemove(serial, out _); }
            }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException)
            {
                if (lastError != e.Message) Console.Error.WriteLine(e.Message);
                lastError = e.Message;
            }
            await Task.Delay(5000, token);
        }
    }

    private static async Task MonitorAsync(UsbmuxdClient mux, string? udid, UsbmuxdConnectionType connection,
        Directory listings, CancellationToken token, bool userspace)
    {
        var workers = new Dictionary<string, Worker>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (true)
            {
                IReadOnlyList<UsbmuxdDeviceInfo> devices;
                try { devices = await mux.ListDevicesByConnectionTypeAsync(connection, token); }
                catch (Exception e) when (e is SocketException or IOException or UsbmuxdException)
                {
                    await Task.Delay(2000, token);
                    continue;
                }
                var connected = UsbmuxdClient.MatchingDevices(devices, udid, connection)
                    .ToDictionary(d => d.SerialNumber, StringComparer.OrdinalIgnoreCase);
                foreach (var (id, worker) in workers.ToArray())
                {
                    if (connected.TryGetValue(id, out var device) && device.DeviceId == worker.DeviceId && !worker.Running.IsCompleted) continue;
                    worker.Lifetime.Cancel();
                    try { await worker.Running; } catch (OperationCanceledException) when (worker.Lifetime.IsCancellationRequested) { }
                    finally { workers.Remove(id); worker.Lifetime.Dispose(); }
                }
                foreach (var device in connected.Values)
                {
                    if (workers.ContainsKey(device.SerialNumber)) continue;
                    var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                    workers.Add(device.SerialNumber, new(device.DeviceId, source, MaintainAsync(device, source.Token)));
                }
                await Task.Delay(1000, token);
            }
        }
        finally
        {
            foreach (var worker in workers.Values) worker.Lifetime.Cancel();
            try { await Task.WhenAll(workers.Values.Select(w => w.Running)); } catch (OperationCanceledException) { }
            finally { foreach (var worker in workers.Values) worker.Lifetime.Dispose(); }
        }

        async Task MaintainAsync(UsbmuxdDeviceInfo device, CancellationToken ct)
        {
            string? lastError = null;
            while (true)
            {
                try
                {
                    await using var lockdown = await LockdownClient.ConnectAsync(mux, device, autoPair: false, cancellationToken: ct);
                    await ServeAsync(lockdown, device.SerialNumber, listings, userspace, ct);
                    lastError = null;
                }
                catch (Exception e) when (e is IOException or LockdownException or UsbmuxdException or SocketException or AuthenticationException
                    or Win32Exception or DllNotFoundException or UnauthorizedAccessException or NotSupportedException)
                {
                    if (lastError != e.Message) Console.Error.WriteLine($"{device.SerialNumber}: {e.Message}");
                    lastError = e.Message;
                }
                finally { listings.TryRemove(device.SerialNumber, out _); }
                await Task.Delay(5000, ct);
            }
        }
    }
}
