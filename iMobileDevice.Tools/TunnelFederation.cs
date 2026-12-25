namespace iMobileDevice.Tools;

using System.Net;
using System.Text.Json;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

internal static partial class TunnelDaemon
{
    // The HTTP accept loop owns the registry. Each upstream publishes a complete
    // immutable snapshot, so removals and port changes cannot leave stale routes.
    private sealed class Federation(string? requested, CancellationToken token) : IAsyncDisposable
    {
        private readonly string node = Guid.NewGuid().ToString("N");
        private readonly SortedDictionary<string, Feed> feeds = new(StringComparer.Ordinal);
        private sealed class Feed(Uri uri, CancellationToken parent) : IAsyncDisposable
        {
            internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(parent);
            internal readonly TunnelDaemonClient Client = new(uri, true);
            internal volatile Route[] Rows = [];
            internal volatile bool Answering;
            internal int Refresh;
            internal Task Poll = Task.CompletedTask;

            public async ValueTask DisposeAsync()
            {
                Stop.Cancel();
                try { await Poll; } catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
                finally { Stop.Dispose(); }
            }
        }

        internal IEnumerable<Route> Routes => feeds.Values.SelectMany(f => f.Rows);
        internal IEnumerable<string> Urls => feeds.Keys;
        internal object Status => feeds.Select(p => new { url = p.Key, answering = p.Value.Answering });
        internal void Add(Uri uri)
        {
            string key = uri.GetLeftPart(UriPartial.Authority);
            if (feeds.ContainsKey(key)) return;
            if (feeds.Count >= 64) throw new ArgumentException("Too many upstreams.");
            var feed = feeds[key] = new(uri, token);
            feed.Poll = PollAsync(uri, feed);
        }

        internal async Task RemoveAsync(Uri uri)
        {
            if (feeds.Remove(uri.GetLeftPart(UriPartial.Authority), out var feed)) await feed.DisposeAsync();
        }

        internal void Refresh(int hops)
        {
            if (hops > 0)
                foreach (var feed in feeds.Values) Interlocked.Exchange(ref feed.Refresh, hops);
        }

        private async Task PollAsync(Uri url, Feed feed)
        {
            var ct = feed.Stop.Token;
            int delay = 2;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int refresh = Interlocked.Exchange(ref feed.Refresh, 0);
                    var entries = await feed.Client.ForwardListAsync(refresh, ct);
                    if (refresh is > 0 and < 4)
                        entries = await feed.Client.ForwardListAsync(0, ct);
                    List<Route> snapshot = [];
                    foreach (var item in entries)
                    {
                        if (requested != null && !string.Equals(requested, UsbmuxdClient.NormalizeUdid(item.Udid), StringComparison.OrdinalIgnoreCase)) continue;
                        if (item.Via.Length >= 4 || item.Via.Contains(node)) continue;
                        snapshot.Add(new(item.Udid, item.Address, item.Port, item.Interface, url.Authority,
                            item.Metadata.Count == 0 ? null : Convert.ToBase64String(PlistSerializer.WriteBinary(item.Metadata)),
                            (p, t) => feed.Client.OpenSocketAsync(item, p, t))
                        {
                            Via = [node, .. item.Via], Reported = item.DeviceInfo,
                            Forward = (p, n, t) => feed.Client.OpenSocketAsync(item, p, t, n)
                        });
                    }
                    feed.Rows = snapshot.ToArray();
                    feed.Answering = true;
                    delay = 2;
                }
                catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException
                    or OperationCanceledException or InvalidDataException or FormatException or ArgumentException)
                {
                    feed.Rows = [];
                    feed.Answering = false;
                    delay = Math.Min(30, delay * 2);
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var feed in feeds.Values) await feed.DisposeAsync();
        }
    }

    private static async Task HandleAsync(HttpListenerContext context, Dictionary<string, Route[]> routes,
        Uri self, Federation upstreams, int hops, CancellationToken lifetime, CancellationToken token)
    {
        var req = context.Request;
        var res = context.Response;
        string path = req.Url?.AbsolutePath ?? "";
        bool local = self.IsLoopback && req.IsLocal && req.Headers["Host"] == self.Authority && req.Headers["Origin"] == null;
        if (!local && (path.StartsWith("/upstream", StringComparison.Ordinal) || path == "/status"))
        { res.StatusCode = 403; return; }
        object result;
        switch (req.HttpMethod, path)
        {
            case ("GET", "/"):
                if (local && req.QueryString["refresh"] is "true" or "1")
                {
                    foreach (var route in routes.Values.SelectMany(x => x).Where(r => r.Forward == null))
                        route.Health.Request(route, lifetime);
                    upstreams.Refresh(hops);
                }
                result = routes.ToDictionary(p => p.Key, p => p.Value.Select(r => r.Listing));
                break;
            case ("GET", "/status"):
                res.Headers["Content-Security-Policy"] = "default-src 'none'; connect-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'";
                using (var html = typeof(TunnelDaemon).Assembly.GetManifestResourceStream("TunnelStatus.html")!)
                {
                    res.ContentType = "text/html; charset=utf-8";
                    res.ContentLength64 = html.Length;
                    await html.CopyToAsync(res.OutputStream, token);
                }
                return;
            case ("GET", "/hello"): result = new { message = "Hello, I'm alive" }; break;
            case ("GET", "/upstream"): result = upstreams.Urls; break;
            case ("GET", "/upstream/status"): result = upstreams.Status; break;
            case ("POST" or "DELETE", "/upstream"):
                try
                {
                    if (req.ContentLength64 is 0 or > 4096 ||
                        !string.Equals(req.ContentType?.Split(';')[0], "application/json", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Expected a JSON object containing url.");
                    // System.Net.Http.Json may stream a small object without Content-Length.
                    byte[] data = new byte[4097];
                    int used = 0, read;
                    while (used < data.Length && (read = await req.InputStream.ReadAsync(data.AsMemory(used), token)) != 0)
                        used += read;
                    if (used > 4096) throw new ArgumentException("Upstream request exceeds 4096 bytes.");
                    using var body = JsonDocument.Parse(data.AsMemory(0, used));
                    if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("url", out var field)
                        || field.ValueKind != JsonValueKind.String) throw new ArgumentException("Missing url.");
                    var uri = Upstream(field.GetString()!);
                    if (uri.IsLoopback && uri.Port == self.Port) throw new ArgumentException("Cannot register this daemon as its own upstream.");
                    bool adding = req.HttpMethod == "POST";
                    if (adding) upstreams.Add(uri);
                    else await upstreams.RemoveAsync(uri);
                    result = new { operation = adding ? "add_upstream" : "remove_upstream", url = uri.GetLeftPart(UriPartial.Authority), data = true };
                }
                catch (Exception e) when (e is ArgumentException or JsonException or UriFormatException)
                { res.StatusCode = 400; result = new { error = e.Message }; }
                break;
            default: res.StatusCode = req.HttpMethod == "GET" ? 404 : 405; return;
        }
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(result);
        res.ContentType = "application/json";
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = json.Length;
        await res.OutputStream.WriteAsync(json, token);
    }
}
