namespace iMobileDevice.Tools;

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

internal static class WirelessTunnel
{
    internal static PairedRemoteEndpoint Select(IEnumerable<PairedRemoteEndpoint> devices, string? udid)
    {
        var expected = UsbmuxdClient.NormalizeUdid(udid);
        bool Match(string? value) => !string.IsNullOrWhiteSpace(value) &&
            string.Equals(UsbmuxdClient.NormalizeUdid(value), expected, StringComparison.OrdinalIgnoreCase);
        var matches = devices.Where(d => expected == null || Match(d.Identifier) || Match(d.SavedUdid))
            .GroupBy(d => d.Identifier).ToArray();
        return matches.Length switch
        {
            0 => throw new IOException("No matching paired Wi-Fi device. Check the network and remote pairing record."),
            1 => matches[0].First(),
            _ => throw new ArgumentException("Multiple paired devices found. Select one with --udid."),
        };
    }

    internal static async Task RunAsync(Arguments args, CancellationToken token)
    {
        var pin = QuicPacketStream.ParseProtocol(args, out bool quic);
        var device = Select(await new BonjourClient().FindPairedRemoteDevicesAsync(token: token), args.Value("--udid"));
        await RunAsync(device, (name, p) =>
        {
            if (!args.Has("--script-mode")) Console.Error.WriteLine($"Wi-Fi tunnel interface {name}.");
            Console.WriteLine($"{p.ServerAddress} {p.ServerRsdPort}");
        }, token, quic, pin);
    }

    internal static async Task RunAsync(PairedRemoteEndpoint device, Action<string, CoreDeviceTunnelParameters> ready, CancellationToken token,
        bool quic = false, byte[]? pin = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await using var control = await ConnectControlAsync(device, TcpTransport.ConnectAsync, ct, token);
        using var session = new RemotePinSession(control, false, RemotePinCommands.HostIdentifier(), "", "", []);
        await RunPairedAsync(session, device.Identifier, device.Address, ready, deadline, token, quic, pin);
    }

    internal static async Task<Stream> ConnectControlAsync(PairedRemoteEndpoint device,
        Func<string, ushort, CancellationToken, Task<Stream>> connect, CancellationToken deadline, CancellationToken caller)
    {
        try { return await connect(device.Address, device.Port, deadline); }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            // TunnelDaemon retries timeouts. Only a caller cancellation should stop the monitor.
            throw new TimeoutException("RemotePairing control connection timed out.", ex);
        }
    }

    internal static RsdDevice SelectUsb(IEnumerable<RsdDevice> devices, string? udid)
    {
        string? expected = UsbmuxdClient.NormalizeUdid(udid);
        var matches = devices.Where(d => expected == null || string.Equals(expected, UsbmuxdClient.NormalizeUdid(d.UniqueDeviceID),
            StringComparison.OrdinalIgnoreCase)).DistinctBy(d => UsbmuxdClient.NormalizeUdid(d.UniqueDeviceID), StringComparer.OrdinalIgnoreCase).ToArray();
        return matches.Length switch
        {
            0 => throw new IOException("No matching USB RSD device. Specify --rsd HOST PORT for a reachable RSD service."),
            1 => matches[0],
            _ => throw new ArgumentException("Multiple RSD devices found. Select one with --udid.")
        };
    }

    internal static async Task RunUsbAsync(Arguments args, RemoteServiceDiscoveryClient rsd, CancellationToken token)
    {
        var pin = QuicPacketStream.ParseProtocol(args, out bool quic);
        if (!string.Equals(args.Value("--connection-type") ?? "usb", "usb", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--rsd requires a USB connection for remote start-tunnel.");
        string id = rsd.UniqueDeviceId ?? throw new InvalidDataException("RSD did not identify the device.");
        string address = rsd.PeerAddress ?? throw new InvalidDataException("Expected a directly accessible RSD address.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var control = await rsd.OpenMessageServiceAsync(PairingChannel.Xpc.ServiceName, deadline.Token);
        var hello = await control.ReadServiceMessageAsync(deadline.Token);
        if (hello.GetValueOrDefault("ServiceVersion") is not (long or ulong))
            throw new InvalidDataException("Missing RemotePairing XPC service version.");
        using var session = new RemotePinSession(new PairingChannel.Xpc(control), false, RemotePinCommands.HostIdentifier(), "", "", []);
        await RunPairedAsync(session, id, address, (name, p) =>
        {
            if (!args.Has("--script-mode")) Console.Error.WriteLine($"USB RSD tunnel interface {name}.");
            Console.WriteLine($"{p.ServerAddress} {p.ServerRsdPort}");
        }, deadline, token, quic, pin);
    }

    private static async Task RunPairedAsync(RemotePinSession session, string identifier, string address,
        Action<string, CoreDeviceTunnelParameters> ready, CancellationTokenSource deadline, CancellationToken token, bool quic, byte[]? pin)
    {
        var ct = deadline.Token;
        var key = new byte[32];
        try
        {
            using var identity = quic ? RSA.Create(2048) : null;
            ushort port = await session.OpenListenerAsync(identifier, key, ct, identity?.ExportSubjectPublicKeyInfo());
            if (identity != null)
            {
                CryptographicOperations.ZeroMemory(key);
                var ip = IPAddress.TryParse(address, out var parsed) ? parsed : (await Dns.GetHostAddressesAsync(address, ct)).First();
                var remote = new IPEndPoint(ip, port);
                await using var quicStream = new QuicPacketStream(remote, identity, pin);
                await using var quicTunnel = await CoreDeviceProxyClient.OpenAsync(quicStream, ct, 1420);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                await ExternalTunnel.RunAsync(quicTunnel, ready, token);
                return;
            }
            await using var socket = await TcpTransport.ConnectAsync(address, port, ct);
            // The TLS engine uses blocking socket I/O. Closing the socket also interrupts a pending read.
            using var stop = ct.Register(socket.Dispose);
            var tls = new TlsClientProtocol(socket);
            await Task.Run(() => tls.Connect(new TunnelClient(key)), ct);
            CryptographicOperations.ZeroMemory(key);
            await using var proxy = await OpenTlsProxyAsync(tls, ct);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            await ExternalTunnel.RunAsync(proxy, ready, token, socket.Dispose);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception ex) when (ct.IsCancellationRequested) { throw new TimeoutException("RemotePairing tunnel setup timed out.", ex); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static Task<CoreDeviceProxyClient> OpenTlsProxyAsync(TlsClientProtocol tls, CancellationToken token) =>
        CoreDeviceProxyClient.OpenAsync(new DuplexTlsStream(tls.Stream), token);

    // Bouncy Castle's blocking stream inherits Stream's shared async read/write gate.
    // A queued write must reach the peer even while the reader waits for that peer's response.
    // CoreDeviceProxyClient serializes writes, and the tunnel owner interrupts I/O by closing the socket.
    private sealed class DuplexTlsStream(Stream inner) : Stream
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
            if (disposing) inner.Dispose();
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

internal sealed partial class RemotePinSession
{
    internal async Task<ushort> OpenListenerAsync(string identifier, byte[] secret, CancellationToken token, byte[]? quicKey = null)
    {
        await LoadIdentityAsync(identifier, token);
        if (previous?.GetData("peer_public_key") is not { Length: 32 } peerKey)
            throw new InvalidDataException("Missing device public key. Pair first using lockdown remotepairing --pair over trusted USB or remote pair over Wi-Fi.");
        return await VerifyAndListenAsync(identifier, peerKey, previous.GetString("peer_identifier"), secret, token, quicKey);
    }

    internal async Task<ushort> VerifyAndListenAsync(string identifier, byte[] peerKey, string? peerAccount, byte[] secret, CancellationToken token, byte[]? quicKey = null)
    {
        await VerifyAsync(identifier, peerKey, peerAccount, secret, token);
        // Each direction has its own key. createListener is the first and only encrypted request.
        using var client = Derive(secret, "ClientEncrypt-main");
        using var server = Derive(secret, "ServerEncrypt-main");
        var listener = new { key = quicKey ?? secret, transportProtocolType = quicKey == null ? "tcp" : "quic",
            peerConnectionsInfo = new[] { new { owningPID = Environment.ProcessId, owningProcessName = "CoreDeviceService" } } };
        var reply = await FirstRequestAsync(client, server, new { createListener = listener }, token);
        var port = (int?)reply?["createListener"]?["port"];
        return port is > 0 and <= 65535 ? (ushort)port.Value : throw new InvalidDataException("Device did not provide the requested tunnel listener.");
    }

    private async Task VerifyAsync(string identifier, byte[] peerKey, string? peerAccount, byte[] secret, CancellationToken token)
    {
        var handshake = new { hostOptions = new { attemptPairVerify = true }, wireProtocolVersion = 19 };
        await SendAsync(new { request = new { _0 = new { handshake = new { _0 = handshake } } } }, token);
        var info = (await ReceiveAsync(token))["response"]?["_1"]?["handshake"]?["_0"]?["peerDeviceInfo"];
        if ((string?)info?["identifier"] != identifier && !string.Equals(UsbmuxdClient.NormalizeUdid((string?)info?["udid"]),
            UsbmuxdClient.NormalizeUdid(identifier), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected RemotePairing device identifier.");
        var ephemeral = new X25519PrivateKeyParameters(new SecureRandom());
        var hostPublic = ephemeral.GeneratePublicKey().GetEncoded();
        var second = await VerifyStepAsync(PairingWire.Tlv((6, [1]), (3, hostPublic)), true, token);
        if (second.GetValueOrDefault((byte)3) is not { Length: 32 } remote || !second.TryGetValue(5, out var proof))
            throw new InvalidDataException("Incomplete Pair-Verify reply.");
        ephemeral.GenerateSecret(new X25519PublicKeyParameters(remote), secret, 0);
        using var cipher = Derive(secret, "Pair-Verify-Encrypt-Info", "Pair-Verify-Encrypt-Salt");
        var fields = PairingWire.ReadTlv(PairingWire.Decrypt(cipher, "\0\0\0\0PV-Msg02"u8.ToArray(), proof));
        if (!fields.TryGetValue(1, out var account) || !fields.TryGetValue(10, out var signature) ||
            signature.Length != 64 || (peerAccount != null && peerAccount != Encoding.UTF8.GetString(account)))
            throw new CryptographicException("Unexpected RemotePairing identity.");
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(peerKey));
        verifier.BlockUpdate([.. remote, .. account, .. hostPublic], 0, 64 + account.Length);
        if (!verifier.VerifySignature(signature)) throw new CryptographicException("Device failed Pair-Verify.");

        var signer = new Ed25519Signer();
        signer.Init(true, identity);
        var host = Encoding.UTF8.GetBytes(hostId);
        signer.BlockUpdate([.. hostPublic, .. host, .. remote], 0, 64 + host.Length);
        var signed = PairingWire.Tlv((1, host), (10, signer.GenerateSignature()));
        var encrypted = PairingWire.Encrypt(cipher, "\0\0\0\0PV-Msg03"u8.ToArray(), signed);
        await VerifyStepAsync(PairingWire.Tlv((6, [3]), (5, encrypted)), false, token);
    }

    // The first encrypted exchange after setup or verification uses nonce zero in each direction.
    internal async Task<JsonNode?> FirstRequestAsync(ChaCha20Poly1305 client, ChaCha20Poly1305 server, object request, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { request = new { _0 = request } });
        byte[] message;
        try { message = PairingWire.Encrypt(client, new byte[12], body); }
        finally { CryptographicOperations.ZeroMemory(body); }
        await channel.WriteAsync(new { message = new { streamEncrypted = new { _0 = message } },
            originatedBy = "host", sequenceNumber = sequence++ }, token);
        var response = await channel.ReadAsync(token);
        var encoded = (string?)response["message"]?["streamEncrypted"]?["_0"] ?? throw new InvalidDataException("Missing encrypted response.");
        byte[] plain = PairingWire.Decrypt(server, new byte[12], Convert.FromBase64String(encoded));
        try { return JsonNode.Parse(plain)?["response"]?["_1"]; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task<Dictionary<byte, byte[]>> VerifyStepAsync(byte[] data, bool start, CancellationToken token)
    {
        const string kind = "verifyManualPairing";
        var payload = new { data, kind, startNewSession = start };
        await SendAsync(new { @event = new { _0 = new { pairingData = new { _0 = payload } } } }, token);
        return await ReceiveStepAsync(start ? (byte)2 : (byte)4, token, kind);
    }

    private static ChaCha20Poly1305 Derive(byte[] secret, string info, string? salt = null)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA512, secret, 32, salt == null ? null : Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));
        try { return new ChaCha20Poly1305(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
