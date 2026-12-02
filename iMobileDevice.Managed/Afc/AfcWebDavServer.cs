namespace iMobileDevice.Managed.Afc;

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

/// <summary>Serves a directory from an open AFC session. The caller owns the AFC client.</summary>
public sealed class AfcWebDavServer : IAsyncDisposable
{
    private readonly HttpListener listener;
    private readonly CancellationTokenSource stop = new();
    public Uri Url { get; }
    /// <summary>Completes on shutdown and faults if the device disconnects.</summary>
    public Task Completion { get; }

    private AfcWebDavServer(HttpListener listener, Uri url, AfcClient afc, string root, bool readOnly)
    {
        this.listener = listener;
        Url = url;
        Completion = RunAsync(afc, new AfcWebDavSession(afc, root, readOnly));
    }

    public static async Task<AfcWebDavServer> StartAsync(AfcClient afc, string path = "/", string host = "127.0.0.1",
        int port = 0, bool readOnly = false, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(afc);
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        string root = AfcWebDavSession.NormalizeRoot(path);
        await AfcWebDavSession.RequireDirectoryAsync(afc, root, token).ConfigureAwait(false);
        var addresses = await Dns.GetHostAddressesAsync(host.Trim('[', ']'), token).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
        bool wildcard = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        for (int attempt = 0; ; attempt++)
        {
            int bound = port;
            if (bound == 0)
            {
                using var probe = new TcpListener(address, 0);
                probe.Start();
                bound = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            var url = new UriBuilder("http", host, bound).Uri;
            var listener = new HttpListener { IgnoreWriteExceptions = false };
            try
            {
                listener.Prefixes.Add(wildcard ? $"http://+:{bound}/" : url.AbsoluteUri);
                listener.Start();
                return new AfcWebDavServer(listener, url, afc, root, readOnly);
            }
            catch (HttpListenerException) when (port == 0 && attempt < 3) { listener.Close(); }
            catch { listener.Close(); throw; }
        }
    }

    private async Task RunAsync(AfcClient afc, AfcWebDavSession session)
    {
        async IAsyncEnumerable<HttpListenerContext> Requests([EnumeratorCancellation] CancellationToken token)
        {
            while (!token.IsCancellationRequested)
                yield return await listener.GetContextAsync().WaitAsync(token).ConfigureAwait(false);
        }
        async Task WatchDevice()
        {
            // AFC is request/response. Probe even while the HTTP listener has no clients.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                await afc.GetFileInfoAsync("/", stop.Token).ConfigureAwait(false);
        }
        var serve = Parallel.ForEachAsync(Requests(stop.Token),
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = stop.Token },
            (ctx, token) => new ValueTask(session.HandleAsync(ctx, token)));
        var watch = WatchDevice();
        try { await (await Task.WhenAny(serve, watch).ConfigureAwait(false)).ConfigureAwait(false); }
        catch (Exception ex) when (stop.IsCancellationRequested && IsShutdown(ex)) { }
        finally
        {
            stop.Cancel();
            listener.Abort();
            // Join both tasks before returning ownership of the AFC client.
            await Task.WhenAll(serve, watch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static bool IsShutdown(Exception ex) => ex is OperationCanceledException or ObjectDisposedException or HttpListenerException or IOException;

    public async ValueTask DisposeAsync()
    {
        if (!stop.IsCancellationRequested) stop.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
