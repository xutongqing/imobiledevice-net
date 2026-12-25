namespace iMobileDevice.Managed.Services;

using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Chrome target discovery for pages published by the device's Web Inspector.</summary>
public sealed class SafariCdpDiscovery(Func<CancellationToken, Task<Stream>> connect)
{
    private sealed record Target(string targetId, string type, string title, string url, bool attached = false, bool canAccessOpener = false);
    private InspectablePage[] listings = [];
    private Target[] pages = [];
    private static readonly object VersionInfo = new { protocolVersion = "1.3", product = "Safari/WebKit", revision = "", userAgent = "WebKit", jsVersion = "" };

    public static async Task RunAsync(Func<CancellationToken, Task<Stream>> connect, string host = "127.0.0.1", int port = 9222,
        CancellationToken token = default, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(connect);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
        if (!IPAddress.TryParse(host, out var ip) || !IPAddress.IsLoopback(ip)) throw new ArgumentException("Specify a loopback address for CDP discovery.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        var origin = new UriBuilder("http", ip.ToString(), port).Uri;
        var service = new SafariCdpDiscovery(connect);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new HttpListener();
        server.Prefixes.Add(origin.AbsoluteUri);
        async Task Snapshot()
        {
            await using var stream = await connect(stop.Token);
            var available = await WebInspectorPages.ReadAsync(stream, TimeSpan.FromSeconds(1), stop.Token);
            service.UpdatePages(available);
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
        log?.Invoke($"Web Inspector target discovery: {origin}json/list");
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
            const string pagePath = "/devtools/page/";
            if (request.Headers["Host"] != origin.Authority) { context.Response.StatusCode = 403; return; }
            var direct = path?.StartsWith(pagePath, StringComparison.Ordinal) == true ? Uri.UnescapeDataString(path[pagePath.Length..]) : null;
            if ((path == "/devtools/browser" || direct != null) && request.IsWebSocketRequest)
            {
                var caller = request.Headers["Origin"];
                if (caller != null && caller != origin.GetLeftPart(UriPartial.Authority) && !caller.StartsWith("devtools://", StringComparison.Ordinal))
                { context.Response.StatusCode = 403; return; }
                var upgraded = await context.AcceptWebSocketAsync(null);
                using var socket = upgraded.WebSocket;
                await BrowserAsync(socket, direct, token);
                return;
            }
            object value;
            if (path is "/" or "/json" or "/json/" or "/json/list")
                value = Volatile.Read(ref pages).Select(p => new { id = p.targetId, p.type, p.title, p.url, description = "",
                    webSocketDebuggerUrl = new UriBuilder("ws", origin.Host, origin.Port, pagePath + Uri.EscapeDataString(p.targetId)).Uri.AbsoluteUri });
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

    public void UpdatePages(IEnumerable<InspectablePage> available)
    {
        var targets = available.Where(p => p.Type != "WIRTypeAutomation").ToArray();
        Volatile.Write(ref listings, targets);
        Volatile.Write(ref pages, targets.Select(p => new Target($"{p.ApplicationId}:{p.Id}",
            p.Type switch { "WIRTypeServiceWorker" => "service_worker", "WIRTypeJavaScript" => "worker", _ => "page" },
            p.Title, p.Url)).ToArray());
    }

    internal static bool Includes(JsonArray? filter, string type)
    {
        if (filter == null) return true;
        foreach (var rule in filter.OfType<JsonObject>())
            if (rule["type"] == null || (string?)rule["type"] == type) return (bool?)rule["exclude"] != true;
        return false;
    }

    public async Task BrowserAsync(WebSocket socket, string? direct, CancellationToken token)
    {
        using var sendLock = new SemaphoreSlim(1);
        async Task Send(object message)
        {
            await sendLock.WaitAsync(token);
            try { await socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)), WebSocketMessageType.Text, true, token); }
            finally { sendLock.Release(); }
        }
        var sessions = new Dictionary<string,(Stream Transport, WebInspectorSession Page, WebKitCdp Cdp, Task Events, string Target)>();
        var automatic = new HashSet<string>();
        bool autoAttach = false, waitForDebugger = false;
        JsonArray? filter = null;
        Target[] Targets() => Volatile.Read(ref pages).Select(p => p with { attached = sessions.Values.Any(s => s.Target == p.targetId) }).ToArray();

        async Task<string> Attach(string targetId, bool flat, bool pause = false)
        {
            var page = Volatile.Read(ref listings).SingleOrDefault(p => $"{p.ApplicationId}:{p.Id}" == targetId)
                ?? throw new IOException("Target is no longer available.");
            var transport = await connect(token);
            WebInspectorSession session;
            try { session = await WebInspectorSession.AttachAsync(transport, page, TimeSpan.FromSeconds(10), pause, token); }
            catch { await transport.DisposeAsync(); throw; }
            string sid = flat ? Guid.NewGuid().ToString("N") : "";
            Task PublishEvent(JsonObject item)
            {
                if (flat) item["sessionId"] = sid;
                return Send(item);
            }
            var cdp = new WebKitCdp(session.CommandAsync, session.ResumeTargetAsync, PublishEvent);
            async Task Pump()
            {
                await foreach (var raw in session.Events(token))
                {
                    if (!await cdp.ProfileEventAsync(raw)) await PublishEvent(cdp.Event(raw));
                }
            }
            if (flat)
            {
                try
                {
                    var info = Volatile.Read(ref pages).FirstOrDefault(t => t.targetId == targetId)
                        ?? throw new IOException("Target closed during attachment.");
                    await Send(new { method = "Target.attachedToTarget", @params = new { sessionId = sid, targetInfo = info with { attached = true }, waitingForDebugger = session.WaitingForDebugger } });
                }
                catch
                {
                    await session.DisposeAsync();
                    await transport.DisposeAsync();
                    throw;
                }
            }
            sessions.Add(sid, (transport, session, cdp, Pump(), targetId));
            return sid;
        }
        async Task Detach(string sid)
        {
            automatic.Remove(sid);
            if (!sessions.Remove(sid, out var client)) return;
            try { await client.Page.DisposeAsync(); }
            finally { await client.Transport.DisposeAsync(); }
            await client.Events.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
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
            var current = Targets().ToDictionary(t => t.targetId);
            foreach (var (sid, client) in sessions.ToArray())
            {
                if (current.TryGetValue(client.Target, out var active) && !client.Events.IsCompleted &&
                    (!automatic.Contains(sid) || autoAttach && Includes(filter, active.type))) continue;
                await Detach(sid);
                await Send(new { method = "Target.detachedFromTarget", @params = new { sessionId = sid, targetId = client.Target } });
            }
            if (autoAttach)
            {
                foreach (var target in current.Values)
                {
                    if (!Includes(filter, target.type) || sessions.Values.Any(s => s.Target == target.targetId)) continue;
                    try { automatic.Add(await Attach(target.targetId, true, waitForDebugger)); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    catch (IOException) { }
                }
            }
            if (!discover) return;
            current = Targets().ToDictionary(t => t.targetId);
            foreach (var (id, target) in current)
            {
                if (known.TryGetValue(id, out var previous) && previous == target) continue;
                await Send(new { method = previous == null ? "Target.targetCreated" : "Target.targetInfoChanged", @params = new { targetInfo = target } });
            }
            foreach (var id in known.Keys.Except(current.Keys)) await Send(new { method = "Target.targetDestroyed", @params = new { targetId = id } });
            known = current;
        }

        try
        {
            if (direct != null) await Attach(direct, false);
            while (socket.State == WebSocketState.Open)
            {
                var read = Receive();
                while (direct == null && (discover || autoAttach || sessions.Count > 0) && !read.IsCompleted)
                {
                    if (await Task.WhenAny(read, Task.Delay(1000, token)) == read) break;
                    token.ThrowIfCancellationRequested();
                    await Publish();
                }
                var command = await read;
                if (command == null) break;
                if (command["id"] is not JsonValue idNode || !idNode.TryGetValue<int>(out int id)) throw new JsonException("Expected a CDP command ID.");
                var sessionId = (string?)command["sessionId"] ?? "";
                if (direct != null || sessionId.Length > 0 && (string?)command["method"] != "Target.detachFromTarget")
                {
                    if (!sessions.TryGetValue(sessionId, out var attached))
                    { await Send(new { id, error = new { code = -32001, message = "Unknown session." } }); continue; }
                    var method = (string?)command["method"] ?? throw new JsonException();
                    var parameters = command["params"] as JsonObject ?? new JsonObject();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    JsonObject reply;
                    try { reply = await attached.Cdp.CommandAsync(method, parameters, deadline.Token); }
                    catch (Exception ex) when (ex is InvalidOperationException or OverflowException or FormatException or InvalidCastException)
                    { reply = new JsonObject { ["error"] = new JsonObject { ["code"] = -32602, ["message"] = "Invalid command parameters." } }; }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { reply = new JsonObject { ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Page timed out or closed." } }; }
                    reply["id"] = id;
                    if (sessionId != "") reply["sessionId"] = sessionId;
                    await Send(reply);
                    continue;
                }
                object result;
                switch ((string?)command["method"])
                {
                    case "Target.setAutoAttach":
                        if (command["params"]?["autoAttach"] is not JsonValue flag || !flag.TryGetValue<bool>(out bool enabled) ||
                            enabled && ((bool?)command["params"]?["flatten"] != true || command["params"]?["filter"] is not (null or JsonArray)))
                        {
                            await Send(new { id, error = new { code = -32602, message = "Use autoAttach with flatten=true and an optional target filter." } });
                            continue;
                        }
                        if (command["params"]?["waitForDebuggerOnStart"] is { } waitNode &&
                            (waitNode is not JsonValue waitFlag || !waitFlag.TryGetValue<bool>(out _)))
                        {
                            await Send(new { id, error = new { code = -32602, message = "Expected a boolean waitForDebuggerOnStart." } });
                            continue;
                        }
                        autoAttach = enabled;
                        waitForDebugger = (bool?)command["params"]?["waitForDebuggerOnStart"] == true;
                        filter = command["params"]?["filter"] as JsonArray;
                        await Publish();
                        result = new { }; break;
                    case "Target.attachToTarget":
                        string targetId = (string?)command["params"]?["targetId"] ?? "";
                        var info = Volatile.Read(ref pages).FirstOrDefault(t => t.targetId == targetId);
                        if (info == null) { await Send(new { id, error = new { code = -32602, message = "Unknown target." } }); continue; }
                        try { result = new { sessionId = await Attach(targetId, true) }; }
                        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or OperationCanceledException)
                        { await Send(new { id, error = new { code = -32000, message = "Could not attach to target." } }); continue; }
                        break;
                    case "Target.detachFromTarget":
                        var closing = (string?)command["params"]?["sessionId"] ?? sessionId;
                        await Detach(closing);
                        await Send(new { method = "Target.detachedFromTarget", @params = new { sessionId = closing } });
                        result = new { }; break;
                    case "Browser.getVersion": result = VersionInfo; break;
                    case "Target.getTargets": result = new { targetInfos = Targets() }; break;
                    case "Target.getTargetInfo":
                        var target = Targets().FirstOrDefault(t => t.targetId == (string?)command["params"]?["targetId"]);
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
        finally
        {
            foreach (string sid in sessions.Keys.ToArray()) await Detach(sid);
        }
    }
}
