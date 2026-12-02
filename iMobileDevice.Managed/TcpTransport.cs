namespace iMobileDevice.Managed;

using System.Net.Sockets;

internal static class TcpTransport
{
    internal static async Task<Stream> ConnectAsync(string host, ushort port, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(host, port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
