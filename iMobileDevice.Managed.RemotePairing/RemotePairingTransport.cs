namespace iMobileDevice.Managed.RemotePairing;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

/// <summary>Optional paired Wi-Fi route for devices without a USB CoreDeviceProxy service.</summary>
public static class RemotePairingTransport
{
    internal static string HostIdentifier()
    {
        // uuid3(NAMESPACE_DNS, hostname), as used by the Python pairing record.
        byte[] ns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8").ToByteArray(bigEndian: true);
        byte[] hash = MD5.HashData([.. ns, .. Encoding.UTF8.GetBytes(Dns.GetHostName())]);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash, bigEndian: true).ToString().ToUpperInvariant();
    }

    public static async Task<CoreDeviceProxyClient> ConnectAsync(string udid, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        var endpoints = await new BonjourClient().FindPairedRemoteDevicesAsync(token: token).ConfigureAwait(false);
        var device = Select(endpoints, udid);
        var control = await TcpTransport.ConnectAsync(device.Address, device.Port, token).ConfigureAwait(false);
        Stream? socket = null;
        byte[] key = new byte[32];
        try
        {
            using var session = new RemotePinSession(control, false, HostIdentifier(), "", "", []);
            ushort port = await session.OpenListenerAsync(device.Identifier, key, token).ConfigureAwait(false);
            socket = await TcpTransport.ConnectAsync(device.Address, port, token).ConfigureAwait(false);
            using var stop = token.Register(socket.Dispose);
            var tls = new TlsClientProtocol(socket);
            await Task.Run(() => tls.Connect(new TunnelClient(key)), token).ConfigureAwait(false);
            return await CoreDeviceProxyClient.OpenPairedTransportAsync(new DuplexTlsStream(tls.Stream, socket, control),
                udid, token).ConfigureAwait(false);
        }
        catch
        {
            socket?.Dispose();
            control.Dispose();
            token.ThrowIfCancellationRequested();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static PairedRemoteEndpoint Select(IEnumerable<PairedRemoteEndpoint> devices, string udid)
    {
        var matches = devices.Where(d => RsdTunnel.Matches(d.SavedUdid ?? d.Identifier, udid))
            .GroupBy(d => d.Identifier).ToArray();
        return matches.Length switch
        {
            0 => throw new IOException("No matching paired Wi-Fi device."),
            1 => matches[0].First(),
            _ => throw new InvalidDataException("Multiple RemotePairing identities matched this UDID.")
        };
    }

    internal static Task<CoreDeviceProxyClient> OpenTlsProxyAsync(TlsClientProtocol tls, CancellationToken token) =>
        CoreDeviceProxyClient.OpenAsync(new DuplexTlsStream(tls.Stream), token);

    // Bouncy Castle's blocking stream inherits Stream's shared async read/write gate.
    // A queued write must reach the peer even while the reader waits for that peer's response.
    // CoreDeviceProxyClient serializes writes, and the tunnel owner interrupts I/O by closing the socket.
    private sealed class DuplexTlsStream(Stream inner, Stream? socket = null, Stream? control = null) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            new(Task.Run(() => inner.Read(buffer.Span), token));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            new(Task.Run(() => inner.Write(buffer.Span), token));
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Interrupt a blocking Bouncy Castle read before disposing TLS.
                socket?.Dispose();
                control?.Dispose();
                try { inner.Dispose(); }
                catch (IOException) when (socket != null) { }
                catch (ObjectDisposedException) when (socket != null) { }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class TunnelClient(byte[] key) : PskTlsClient(new BcTlsCrypto(new SecureRandom()), [], key)
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv12];
        protected override int[] GetSupportedCipherSuites() =>
            [CipherSuite.TLS_PSK_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_PSK_WITH_AES_256_GCM_SHA384,
             CipherSuite.TLS_PSK_WITH_AES_128_CBC_SHA256, CipherSuite.TLS_PSK_WITH_AES_256_CBC_SHA384];
    }
}
