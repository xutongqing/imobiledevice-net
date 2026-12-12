namespace iMobileDevice.Managed.Tunnel;

using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

internal sealed class MediaDatagramReceiver : IDisposable
{
    private readonly UdpClient? udp;
    private readonly Channel<ReadOnlyMemory<byte>>? queue;
    private readonly Action? release;
    private readonly Func<ushort, byte[], CancellationToken, Task>? send;
    internal async Task ReportAsync(ushort port, byte[] report, CancellationToken token)
    {
        if (send != null) await send(port, report, token).ConfigureAwait(false);
        else if (udp != null) await udp.SendAsync(report, new IPEndPoint(peer, port), token).ConfigureAwait(false);
    }
    private readonly IPAddress peer;
    private int disposed;
    internal IPEndPoint Local { get; }

    internal MediaDatagramReceiver(IPAddress peer, ushort port)
    {
        this.peer = peer;
        using var route = new Socket(peer.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        route.Connect(new IPEndPoint(peer, 9)); // Select the kernel route without transmitting.
        var local = new IPEndPoint(((IPEndPoint)route.LocalEndPoint!).Address, port);
        udp = new UdpClient(local);
        try { udp.Client.ReceiveBufferSize = 4 * 1024 * 1024; Local = (IPEndPoint)udp.Client.LocalEndPoint!; }
        catch { udp.Dispose(); throw; }
    }

    internal MediaDatagramReceiver(IPEndPoint local, IPAddress peer, Action release, Func<ushort, byte[], CancellationToken, Task>? send = null)
    {
        Local = local;
        this.peer = peer;
        this.release = release;
        this.send = send;
        queue = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(2048) {
            SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    }
    internal void Deliver(ReadOnlyMemory<byte> payload) => queue!.Writer.TryWrite(payload);
    internal void Complete(Exception? error = null) => queue?.Writer.TryComplete(error);
    internal async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token)
    {
        if (queue != null) return await queue.Reader.ReadAsync(token).ConfigureAwait(false);
        while (true)
        {
            var datagram = await udp!.ReceiveAsync(token).ConfigureAwait(false);
            if (datagram.RemoteEndPoint.Address.Equals(peer)) return datagram.Buffer;
        }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        release?.Invoke();
        Complete();
        udp?.Dispose();
    }
}
