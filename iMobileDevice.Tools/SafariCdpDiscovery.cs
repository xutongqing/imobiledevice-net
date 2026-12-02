namespace iMobileDevice.Tools;

using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Services;

/// <summary>Chrome target discovery for pages published by the device's Web Inspector.</summary>
internal sealed class SafariCdpDiscovery
{
    private sealed record Target(string targetId, string type, string title, string url, bool attached = false, bool canAccessOpener = false);
    private Target[] pages = [];
    private static readonly object VersionInfo = new { protocolVersion = "1.3", product = "Safari/WebKit", revision = "", userAgent = "WebKit", jsVersion = "" };

    internal static async Task RunAsync(Arguments args, Func<CancellationToken, Task<Stream>> connect, CancellationToken token)
    {
        var host = args.Value("--host") ?? "127.0.0.1";
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
        if (!IPAddress.TryParse(host, out var ip) || !IPAddress.IsLoopback(ip)) throw new ArgumentException("Specify a loopback address for CDP discovery.");
        int port = args.Number("--port", 9222);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        var origin = new UriBuilder("http", ip.ToString(), port).Uri;
        var service = new SafariCdpDiscovery();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new HttpListener();
        server.Prefixes.Add(origin.AbsoluteUri);
        async Task Snapshot()
        {
            await using var stream = await connect(stop.Token);
            var available = await WebInspectorPages.ReadAsync(stream, TimeSpan.FromSeconds(1), stop.Token);
            Volatile.Write(ref service.pages, available.Select(p => new Target($"{p.ApplicationId}:{p.Id}",
                p.Type switch { "WIRTypeServiceWorker" => "service_worker", "WIRTypeJavaScript" => "worker", _ => "page" },
                p.Title, p.Url)).ToArray());
        }
        async Task Refresh()
        {
            while (true)
            {
                await Task.Delay(1000, stop.Token);
                await Snapshot();
            }
        }
        await Snapshot();
        server.Start();
        Console.Error.WriteLine($"Web Inspector target discovery: {origin}json/list");
        var refresh = Refresh();
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var accept = server.GetContextAsync().WaitAsync(stop.Token);
                if (await Task.WhenAny(refresh, accept) == refresh) { await refresh; break; }
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                foreach (var failed in clients.Where(task => task.IsFaulted)) await failed;
                clients.Add(service.ServeAsync(await accept, origin, stop.Token));
            }
        }
        finally
        {
            stop.Cancel();
            server.Stop();
            try { await Task.WhenAll(clients.Append(refresh)); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private async Task ServeAsync(HttpListenerContext context, Uri origin, CancellationToken token)
    {
        try
        {
            var request = context.Request;
            if (request.HttpMethod != "GET") { context.Response.StatusCode = 405; return; }
            var path = request.Url?.AbsolutePath;
            var socketUrl = new UriBuilder("ws", origin.Host, origin.Port, "/devtools/browser").Uri.AbsoluteUri;
            if (path == "/devtools/browser" && request.IsWebSocketRequest)
            {
                var caller = request.Headers["Origin"];
                if (caller != null && caller != origin.GetLeftPart(UriPartial.Authority) && !caller.StartsWith("devtools://", StringComparison.Ordinal))
                { context.Response.StatusCode = 403; return; }
                var upgraded = await context.AcceptWebSocketAsync(null);
                using var socket = upgraded.WebSocket;
                await BrowserAsync(socket, token);
                return;
            }
            object value;
            if (path is "/" or "/json" or "/json/" or "/json/list")
                value = Volatile.Read(ref pages).Select(p => new { id = p.targetId, p.type, p.title, p.url, description = "" });
            else if (path == "/json/version")
                value = new Dictionary<string, string> { ["Browser"] = "Safari/WebKit", ["Protocol-Version"] = "1.3", ["webSocketDebuggerUrl"] = socketUrl };
            else { context.Response.StatusCode = 404; return; }
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, token);
        }
        catch (Exception e) when (e is WebSocketException or HttpListenerException or IOException or InvalidDataException or JsonException or InvalidOperationException or FormatException) { }
        finally { context.Response.Close(); }
    }

    private async Task BrowserAsync(WebSocket socket, CancellationToken token)
    {
        Task Send(object message) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)), WebSocketMessageType.Text, true, token);
        async Task<JsonObject?> Receive()
        {
            var buffer = new byte[4096];
            using var input = new MemoryStream();
            while (true)
            {
                var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (received.MessageType == WebSocketMessageType.Close) return null;
                if (received.MessageType != WebSocketMessageType.Text || input.Length + received.Count > 65536) throw new InvalidDataException("Invalid CDP frame.");
                input.Write(buffer, 0, received.Count);
                if (received.EndOfMessage) return JsonNode.Parse(input.ToArray()) as JsonObject ?? throw new JsonException("Expected a CDP object.");
            }
        }
        var known = new Dictionary<string, Target>();
        bool discover = false;
        async Task Publish()
        {
            var current = Volatile.Read(ref pages).ToDictionary(t => t.targetId);
            foreach (var (id, target) in current)
            {
                if (known.TryGetValue(id, out var previous) && previous == target) continue;
                await Send(new { method = previous == null ? "Target.targetCreated" : "Target.targetInfoChanged", @params = new { targetInfo = target } });
            }
            foreach (var id in known.Keys.Except(current.Keys)) await Send(new { method = "Target.targetDestroyed", @params = new { targetId = id } });
            known = current;
        }

        while (socket.State == WebSocketState.Open)
        {
            var read = Receive();
            while (discover && !read.IsCompleted)
            {
                if (await Task.WhenAny(read, Task.Delay(1000, token)) == read) break;
                token.ThrowIfCancellationRequested();
                await Publish();
            }
            var command = await read;
            if (command == null) break;
            if (command["id"] is not JsonValue idNode || !idNode.TryGetValue<int>(out int id)) throw new JsonException("Expected a CDP command ID.");
            object result;
            switch ((string?)command["method"])
            {
                case "Browser.getVersion": result = VersionInfo; break;
                case "Target.getTargets": result = new { targetInfos = Volatile.Read(ref pages) }; break;
                case "Target.getTargetInfo":
                    var target = Volatile.Read(ref pages).FirstOrDefault(t => t.targetId == (string?)command["params"]?["targetId"]);
                    if (target == null) { await Send(new { id, error = new { code = -32602, message = "Unknown target." } }); continue; }
                    result = new { targetInfo = target }; break;
                case "Target.setDiscoverTargets":
                    discover = (bool?)command["params"]?["discover"] == true;
                    if (discover) await Publish(); else known.Clear();
                    result = new { }; break;
                default: await Send(new { id, error = new { code = -32601, message = "Unsupported discovery method." } }); continue;
            }
            await Send(new { id, result });
        }
    }
}
