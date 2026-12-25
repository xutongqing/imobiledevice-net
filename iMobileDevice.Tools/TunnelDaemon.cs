namespace iMobileDevice.Tools;

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

internal static partial class TunnelDaemon
{
    private sealed record Worker(int DeviceId, CancellationTokenSource Lifetime, Task Running);

    internal static async Task RunAsync(Arguments args, UsbmuxdClient mux, CancellationToken token)
    {
        var pin = QuicPacketStream.ParseProtocol(args, out bool quic);
        var connection = args.Value("--connection-type")?.ToLowerInvariant();
        var udid = UsbmuxdClient.NormalizeUdid(args.Value("--udid"));
        var (usb, muxUsb, muxNetwork, wifi, mobdev) = Sources(args, connection);
        bool userspace = args.Has("--userspace");
        var upstreams = args.Values("--upstream").Select(Upstream).Distinct().ToArray();
        if (!wifi && !usb && quic) throw new NotSupportedException("QUIC requires USB RSD or Wi-Fi.");
        string host = args.Value("--host") ?? "127.0.0.1";
        if (host == "localhost") host = "127.0.0.1";
        if (!IPAddress.TryParse(host, out var address)) throw new ArgumentException("Expected a local IP address for --host.");
        int port = args.Number("--port", 49151);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        bool bridge = IPAddress.IsLoopback(address) || args.Has("--websocket") || userspace || upstreams.Length > 0;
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
        Console.Error.WriteLine($"Tunnel listing at {prefix}");
        var sources = new List<Directory>();
        var monitors = new List<Task>();
        Directory Source()
        {
            var source = new Directory();
            sources.Add(source);
            return source;
        }
        if (muxUsb) monitors.Add(MonitorAsync(mux, udid, UsbmuxdConnectionType.Usb, Source(), lifetime.Token, userspace));
        if (muxNetwork) monitors.Add(MonitorAsync(mux, udid, UsbmuxdConnectionType.Network, Source(), lifetime.Token, userspace));
        if (usb) monitors.Add(DiscoverAsync("usb", udid, Source(), args, lifetime.Token, quic, pin));
        if (wifi) monitors.Add(DiscoverAsync("wifi", udid, Source(), args, lifetime.Token, quic, pin));
        if (mobdev) monitors.Add(DiscoverAsync("mobdev2", udid, Source(), args, lifetime.Token, false, null));
        await using var federation = new Federation(udid, lifetime.Token);
        foreach (var upstream in upstreams) federation.Add(upstream);
        monitors.Add(Task.Delay(Timeout.Infinite, lifetime.Token));
        var monitor = Task.WhenAny(monitors);
        try
        {
            while (true)
            {
                var accept = server.GetContextAsync().WaitAsync(lifetime.Token);
                if (await Task.WhenAny(accept, monitor) == monitor) { await await monitor; break; }
                var context = await accept;
                int hops = int.TryParse(context.Request.Headers["x-tunneld-hops-remaining"], out int n) ? Math.Clamp(n, 0, 4) : 4;
                var routes = sources.SelectMany(s => s.Values).Concat(federation.Routes)
                    .Where(r => r.Via.Length <= hops).GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Via.Length).DistinctBy(r => (r.Host, r.Port, r.Name)).ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                if (bridge && context.Request.IsWebSocketRequest && context.Request.Url?.AbsolutePath == "/connect")
                {
                    sessions.RemoveAll(t => t.IsCompleted);
                    if (sessions.Count >= 16) context.Response.StatusCode = 503;
                    else if (context.Request.Headers["Origin"] != null || context.Request.Headers["Host"] != new Uri(prefix).Authority)
                        context.Response.StatusCode = 403;
                    else if (Resolve(context.Request.QueryString["udid"], context.Request.QueryString["address"],
                        context.Request.QueryString["port"], routes, context.Request.QueryString["rsd-port"], context.Request.QueryString["interface"]) is { } target)
                    {
                        sessions.Add(BridgeAsync(context, target.Route, target.Port, hops, lifetime.Token));
                        continue;
                    }
                    else context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await HandleAsync(context, routes, new Uri(prefix), federation, hops, lifetime.Token, timeout.Token);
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

    internal static (Route Route, ushort Port)? Resolve(string? id, string? address, string? port,
        IReadOnlyDictionary<string, Route[]> routes, string? rsdPort = null, string? name = null)
    {
        if (string.IsNullOrEmpty(id) || !routes.TryGetValue(id, out var paths)) return null;
        var matches = paths.Where(r => (address == null || address == r.Host) &&
            (rsdPort == null || rsdPort == r.Port.ToString()) && (name == null || name == r.Name)).ToArray();
        if (matches.Length == 0) return null;
        var route = matches.FirstOrDefault(r => r.Port.ToString() == port) ?? matches[0];
        return ushort.TryParse(port ?? route.Port.ToString(), out var number) && number != 0 ? (route, number) : null;
    }

    private static async Task BridgeAsync(HttpListenerContext context, Route route, ushort port, int hops, CancellationToken token)
    {
        try
        {
            using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(TimeSpan.FromSeconds(10));
            await using var device = route.Forward == null ? await route.Open(port, stop.Token)
                : await route.Forward(port, hops - 1, stop.Token);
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
                    .GroupBy(d => d.SerialNumber, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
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
