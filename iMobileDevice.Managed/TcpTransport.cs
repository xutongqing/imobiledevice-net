namespace iMobileDevice.Managed;

using System.Net.Sockets;

internal static class TcpTransport
{
    internal static Task<Stream> ConnectAsync(string host, ushort port, CancellationToken token) =>
        ConnectAsync(host, port, token, false);

    internal static async Task<Stream> ConnectAsync(string host, ushort port, CancellationToken token, bool keepAlive)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(host, port, token).ConfigureAwait(false);
            if (keepAlive)
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
                    socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
                }
                catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
                {
                    // Keep SO_KEEPALIVE enabled even on hosts with system-wide probe timings.
                }
            }
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
