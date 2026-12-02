namespace iMobileDevice.Managed.Usbmuxd;

using System.Net;
using System.Net.Sockets;

/// <summary>Forwards independent local TCP connections for the lifetime of the listener.</summary>
public sealed class PortForwarder : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop;
    public IPEndPoint LocalEndpoint { get; }
    public Task Completion { get; }

    public PortForwarder(IPEndPoint local, Func<CancellationToken, Task<Stream>> connect,
        CancellationToken cancellationToken = default, Action<Exception>? connectionError = null)
    {
        ArgumentNullException.ThrowIfNull(connect);
        listener = new TcpListener(local);
        listener.Start();
        LocalEndpoint = (IPEndPoint)listener.LocalEndpoint;
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Completion = ListenAsync(connect, connectionError);
    }

    public static PortForwarder Start(UsbmuxdClient mux, int deviceId, ushort devicePort, IPEndPoint local,
        CancellationToken cancellationToken = default, Action<Exception>? connectionError = null) =>
        new(local, async token => await mux.ConnectAsync(deviceId, devicePort, token).ConfigureAwait(false),
            cancellationToken, connectionError);

    private async Task ListenAsync(Func<CancellationToken, Task<Stream>> connect, Action<Exception>? report)
    {
        var active = new HashSet<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                var task = RelayAsync(client);
                lock (active) active.Add(task);
                _ = task.ContinueWith(done => { lock (active) active.Remove(done); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            stop.Cancel();
            Task[] remaining;
            lock (active) remaining = active.ToArray();
            await Task.WhenAll(remaining).ConfigureAwait(false);
        }

        async Task RelayAsync(TcpClient client)
        {
            using var owner = client;
            try
            {
                await using var device = await connect(stop.Token).ConfigureAwait(false);
                var local = client.GetStream();
                using var pair = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var upstream = CopyAsync(local, device, pair.Token);
                var downstream = CopyAsync(device, local, pair.Token);
                var first = await Task.WhenAny(upstream, downstream).ConfigureAwait(false);
                if (!first.IsCompletedSuccessfully || device is not NetworkStream) pair.Cancel();
                await Task.WhenAll(upstream, downstream).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (!stop.IsCancellationRequested) { report?.Invoke(ex); }
            catch (Exception) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken token)
    {
        await from.CopyToAsync(to, token).ConfigureAwait(false);
        if (to is NetworkStream socket) socket.Socket.Shutdown(SocketShutdown.Send);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
