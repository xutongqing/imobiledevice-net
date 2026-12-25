namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using static QuicNative;

// CDTunnel negotiates on bidirectional stream 0. Subsequent writes are complete IPv6 DATAGRAMs.
// A single owner calls libquiche, even when the two ends of the tunnel are active concurrently.
internal sealed class QuicPacketStream : Stream
{
    private readonly Channel<byte[]> inbound = Channel.CreateBounded<byte[]>(256);
    private readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(256);
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private ReadOnlyMemory<byte> current;
    private int closed;

    internal QuicPacketStream(IPEndPoint endpoint, RSA identity, byte[]? peerHash, int idleMilliseconds = 30000)
    {
        if (peerHash is not null and not { Length: 32 }) throw new ArgumentException("Invalid QUIC server certificate SHA-256.");
        worker = Task.Factory.StartNew(() =>
        {
            Exception? error = null;
            try { Pump(endpoint, identity, peerHash, idleMilliseconds); }
            catch (Exception e) { if (!stop.IsCancellationRequested) error = e; }
            finally { inbound.Writer.TryComplete(error); outbound.Writer.TryComplete(error); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal static int IdleMilliseconds(Arguments args)
    {
        if (args.Value("--max-idle-timeout") is not string value) return 30000;
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds is < 0.1 or > 86400)
            throw new ArgumentException("Expected 0.1 to 86400 seconds for --max-idle-timeout.");
        return (int)Math.Ceiling(seconds * 1000);
    }

    internal static byte[]? ParseProtocol(Arguments args, out bool quic)
    {
        _ = IdleMilliseconds(args);
        string protocol = (args.Value("--protocol") ?? "tcp").ToLowerInvariant();
        quic = protocol == "quic";
        if (protocol is not ("tcp" or "quic")) throw new NotSupportedException("Expected --protocol tcp or quic.");
        if (args.Value("--quic-peer-sha256") is not string pin) return null;
        if (!quic || pin.Length != 64 || !pin.All(Uri.IsHexDigit)) throw new ArgumentException("Expected a 64-digit SHA-256 fingerprint with --protocol quic.");
        return Convert.FromHexString(pin);
    }

    internal static byte[] Configure(nint config, RSA key, int idleMilliseconds = 30000)
    {
        var request = new CertificateRequest("CN=RemotePairing", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var directory = Directory.CreateTempSubdirectory("imobile-quic-");
        try
        {
            string cert = Path.Combine(directory.FullName, "client.pem");
            string privateKey = Path.Combine(directory.FullName, "key.pem");
            File.WriteAllText(cert, certificate.ExportCertificatePem());
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(privateKey, options)) writer.Write(key.ExportRSAPrivateKeyPem());
            if (quiche_config_load_cert_chain_from_pem_file(config, cert) != 0 || quiche_config_load_priv_key_from_pem_file(config, privateKey) != 0)
                throw new IOException("Could not load the ephemeral QUIC client identity.");
        }
        finally { directory.Delete(true); }
        byte[] alpn = "RemotePairingTunnelProtocol"u8.ToArray();
        if (quiche_config_set_application_protos(config, [(byte)alpn.Length, .. alpn], (nuint)(alpn.Length + 1)) != 0)
            throw new IOException("Cannot set RemotePairing ALPN.");
        // RemotePairing uses ephemeral self-signed certificates. Check the certificate pin before sending CDTunnel data.
        quiche_config_verify_peer(config, 0);
        quiche_config_set_max_idle_timeout(config, (ulong)idleMilliseconds);
        quiche_config_set_max_recv_udp_payload_size(config, 1500);
        quiche_config_set_max_send_udp_payload_size(config, 1472);
        quiche_config_set_initial_max_data(config, 1048576);
        quiche_config_set_initial_max_stream_data_bidi_local(config, 131072);
        quiche_config_set_initial_max_stream_data_bidi_remote(config, 131072);
        quiche_config_set_initial_max_streams_bidi(config, 4);
        quiche_config_enable_dgram(config, 1, 256, 256);
        return SHA256.HashData(certificate.RawData);
    }

    private static void Authenticate(nint connection, byte[]? expected)
    {
        quiche_conn_peer_cert(connection, out var ptr, out var length);
        if (ptr == 0 || length is 0 or > 65536) throw new IOException("Missing QUIC peer certificate.");
        byte[] der = new byte[(int)length];
        Marshal.Copy(ptr, der, 0, der.Length);
        byte[] digest = SHA256.HashData(der);
        if (expected != null && !CryptographicOperations.FixedTimeEquals(digest, expected))
            throw new AuthenticationException("The QUIC peer certificate changed.");
        if (expected == null) Console.Error.WriteLine($"Paired QUIC listener uses a self-signed certificate. SHA-256 {Convert.ToHexString(digest)}");
    }

    private void Pump(IPEndPoint endpoint, RSA identity, byte[]? peerHash, int idleMilliseconds)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(endpoint);
        using var local = new Address(socket.LocalEndPoint!);
        using var remote = new Address(endpoint);
        var info = new ReceiveInfo { From = remote.Value, FromSize = remote.Length, To = local.Value, ToSize = local.Length };
        nint config = quiche_config_new(1), connection = 0;
        if (config == 0) throw new IOException("libquiche does not support QUIC v1.");
        var outputInfo = Marshal.AllocHGlobal(512);
        try
        {
            Configure(config, identity, idleMilliseconds);
            var id = RandomNumberGenerator.GetBytes(16);
            connection = quiche_connect(0, id, 16, local.Value, local.Length, remote.Value, remote.Length, config);
            if (connection == 0) throw new IOException("Could not initialize QUIC.");
            byte[] data = new byte[65536];
            bool sent = false, received = false;
            long ping = Environment.TickCount64;
            using var reply = new MemoryStream();
            while (!stop.IsCancellationRequested)
            {
                if (quiche_conn_is_closed(connection) != 0) throw new EndOfStreamException("QUIC peer closed the tunnel.");
                if (quiche_conn_is_established(connection) != 0)
                {
                    if (!sent && outbound.Reader.TryRead(out var request))
                    {
                        Authenticate(connection, peerHash);
                        if (quiche_conn_dgram_send(connection, Enumerable.Repeat((byte)'x', 1024).ToArray(), 1024) < 0 ||
                            quiche_conn_stream_send(connection, 0, request, (nuint)request.Length, 0, out _) != request.Length)
                            throw new IOException("Peer did not negotiate QUIC DATAGRAMs.");
                        sent = true;
                    }
                    if (!received && quiche_conn_stream_readable(connection, 0) != 0)
                    {
                        int count = checked((int)quiche_conn_stream_recv(connection, 0, data, (nuint)data.Length, out byte fin, out _));
                        if (count <= 0) throw new InvalidDataException("Invalid QUIC handshake response.");
                        reply.Write(data, 0, count);
                        if (reply.Length >= 10)
                        {
                            int size = 10 + BinaryPrimitives.ReadUInt16BigEndian(reply.GetBuffer().AsSpan(8));
                            if (reply.Length > size) throw new InvalidDataException("Oversized handshake response.");
                            if (reply.Length == size) { inbound.Writer.TryWrite(reply.ToArray()); received = true; }
                        }
                        if (fin != 0 && !received) throw new EndOfStreamException("Truncated QUIC handshake.");
                    }
                    for (int i = 0; i < 64 && received && outbound.Reader.TryRead(out var packet); i++)
                    {
                        var result = quiche_conn_dgram_send(connection, packet, (nuint)packet.Length);
                        if (result < -1) throw new IOException($"QUIC DATAGRAM rejected ({result}).");
                    }
                    while (true)
                    {
                        int length = checked((int)quiche_conn_dgram_recv(connection, data, (nuint)data.Length));
                        if (length == -1) break;
                        if (length < 0) throw new IOException($"QUIC DATAGRAM read failed ({length}).");
                        if (received && ValidPacket(data.AsSpan(0, length))) inbound.Writer.TryWrite(data[..length]);
                    }
                    if (Environment.TickCount64 - ping >= idleMilliseconds / 3) { quiche_conn_send_ack_eliciting(connection); ping = Environment.TickCount64; }
                }
                while (true)
                {
                    int length = checked((int)quiche_conn_send(connection, data, (nuint)data.Length, outputInfo));
                    if (length == -1) break;
                    if (length <= 0) throw new IOException($"QUIC packet write failed ({length}).");
                    socket.Send(data, length, SocketFlags.None);
                }
                if (socket.Poll(3000, SelectMode.SelectRead))
                {
                    int size = socket.Receive(data);
                    var result = quiche_conn_recv(connection, data, (nuint)size, ref info);
                    if (result < -1) throw new IOException($"QUIC packet rejected ({result}).");
                }
                if (quiche_conn_timeout_as_millis(connection) == 0) quiche_conn_on_timeout(connection);
            }
        }
        finally
        {
            if (connection != 0) quiche_conn_free(connection);
            quiche_config_free(config);
            Marshal.FreeHGlobal(outputInfo);
        }
    }

    internal static bool ValidPacket(ReadOnlySpan<byte> data) => data.Length is >= 40 and <= 1420 &&
        data[0] >> 4 == 6 && BinaryPrimitives.ReadUInt16BigEndian(data[4..]) == data.Length - 40;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (current.IsEmpty)
        {
            try { current = await inbound.Reader.ReadAsync(token); }
            catch (ChannelClosedException ex) when (ex.InnerException != null) { throw new IOException(ex.InnerException.Message, ex.InnerException); }
            catch (ChannelClosedException) { return 0; }
        }
        int size = Math.Min(current.Length, buffer.Length);
        current[..size].CopyTo(buffer);
        current = current[size..];
        return size;
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
        outbound.Writer.WriteAsync(buffer.ToArray(), token);
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref closed, 1) == 0)
        {
            stop.Cancel();
            worker.GetAwaiter().GetResult();
            stop.Dispose();
        }
        base.Dispose(disposing);
    }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
