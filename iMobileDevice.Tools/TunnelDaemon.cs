namespace iMobileDevice.Tools;

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;

internal static class TunnelDaemon
{
    private sealed record Worker(int DeviceId, CancellationTokenSource Lifetime, Task Running);

    internal static async Task RunAsync(Arguments args, UsbmuxdClient mux, CancellationToken token)
    {
        if (!string.Equals(args.Value("--protocol") ?? "tcp", "tcp", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("USB CoreDeviceProxy tunnels use TCP.");
        string host = args.Value("--host") ?? "127.0.0.1";
        if (host == "localhost") host = "127.0.0.1";
        if (!IPAddress.TryParse(host, out var address)) throw new ArgumentException("Expected a local IP address for --host.");
        int port = args.Number("--port", 49151);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new HttpListener();
        var prefix = new UriBuilder("http", address.ToString(), port).Uri.AbsoluteUri;
        server.Prefixes.Add(address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ? $"http://*:{port}/" : prefix);
        server.Start();
        Console.Error.WriteLine($"USB tunnel listing at {prefix}");
        var listings = new ConcurrentDictionary<string, object[]>(StringComparer.OrdinalIgnoreCase);
        var monitor = MonitorAsync(mux, args.Value("--udid"), listings, lifetime.Token);
        try
        {
            while (true)
            {
                var accept = server.GetContextAsync().WaitAsync(lifetime.Token);
                if (await Task.WhenAny(accept, monitor) == monitor) { await monitor; break; }
                var context = await accept;
                try
                {
                    if (context.Request.HttpMethod != "GET") context.Response.StatusCode = 405;
                    else if (context.Request.Url?.AbsolutePath != "/") context.Response.StatusCode = 404;
                    else
                    {
                        byte[] json = JsonSerializer.SerializeToUtf8Bytes(listings.ToArray().ToDictionary());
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
            try { await monitor; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private static async Task MonitorAsync(UsbmuxdClient mux, string? udid, ConcurrentDictionary<string, object[]> listings, CancellationToken token)
    {
        var workers = new Dictionary<string, Worker>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (true)
            {
                IReadOnlyList<UsbmuxdDeviceInfo> devices;
                try { devices = await mux.ListDevicesByConnectionTypeAsync(UsbmuxdConnectionType.Usb, token); }
                catch (Exception e) when (e is SocketException or IOException or UsbmuxdException)
                {
                    await Task.Delay(2000, token);
                    continue;
                }
                var connected = devices.Where(d => udid == null || d.SerialNumber.Equals(udid, StringComparison.OrdinalIgnoreCase))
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
                    await ExternalTunnel.RunAsync(lockdown, (name, p) =>
                    {
                        listings[device.SerialNumber] = [new Dictionary<string, object?> {
                            ["tunnel-address"] = p.ServerAddress.ToString(), ["tunnel-port"] = p.ServerRsdPort,
                            ["interface"] = name, ["auxiliary-metadata"] = null, ["origin"] = null
                        }];
                        lastError = null;
                    }, ct);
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
