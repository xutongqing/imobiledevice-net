namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.RemotePairing;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Tools;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

public class WirelessTunnelTests
{
    [Fact]
    public async Task WirelessDaemonRequiresExplicitTargetBeforeBinding()
    {
        var args = new Arguments(["remote", "tunneld", "--connection-type", "wifi"]);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => TunnelDaemon.RunAsync(args, new(), default));
        Assert.Contains("--udid", error.Message);
        var quic = new Arguments(["remote", "start-tunnel", "--connection-type", "wifi", "--protocol", "quic"]);
        Assert.Null(QuicPacketStream.ParseProtocol(quic, out var enabled));
        Assert.True(enabled);
        var unsupported = new Arguments(["remote", "start-tunnel", "--connection-type", "wifi", "--protocol", "udp"]);
        await Assert.ThrowsAsync<NotSupportedException>(() => WirelessTunnel.RunAsync(unsupported, default));
    }

    [Fact]
    public void WirelessSelectionGroupsAddressesButNeverPicksAnotherDevice()
    {
        var a = new PairedRemoteEndpoint("::1", 2, "P1") { SavedUdid = "AAA-01" };
        var b = new PairedRemoteEndpoint("::2", 3, "P2");
        Assert.Equal(a, WirelessTunnel.Select([a, a with { Address = "::3" }], null));
        Assert.Equal(a, WirelessTunnel.Select([b, a], "aaa01"));
        Assert.Throws<ArgumentException>(() => WirelessTunnel.Select([a, b], null));
        Assert.Throws<IOException>(() => WirelessTunnel.Select([a, b], "missing"));
    }

    [Fact]
    public void UsbDiscoveryAndExplicitRsdPreserveTheSelectedDevice()
    {
        var args = new Arguments(["remote", "start-tunnel", "--rsd", "fe80::1%en1", "58783", "--protocol", "quic"]);
        Assert.Equal("fe80::1%en1,58783", args.Value("--rsd"));
        var a = new RsdDevice("fe80::1%en1", 58783, "AAA-01", null, null);
        var b = a with { UniqueDeviceID = "BBB-02" };
        Assert.Equal(a, WirelessTunnel.SelectUsb([a, a with { Address = "::1" }], null));
        Assert.Equal(b, WirelessTunnel.SelectUsb([a, b], "bbb02"));
        Assert.Throws<ArgumentException>(() => WirelessTunnel.SelectUsb([a, b], null));
        Assert.Throws<IOException>(() => WirelessTunnel.SelectUsb([a], "bbb02"));
    }

    [Fact]
    public void UsbTunnelUsesTypedXpcControlMessages()
    {
        static Dictionary<string, object?> RoundTrip(object message) =>
            Assert.IsType<Dictionary<string, object?>>(XpcSerializer.ParseBody(XpcSerializer.SerializeBody(PairingChannel.Xpc.Wrap(message))));
        static object Field(object? body, params string[] keys)
        {
            foreach (var key in keys) body = Assert.IsType<Dictionary<string, object?>>(body)[key];
            return body!;
        }
        var handshake = RoundTrip(new { sequenceNumber = 0, message = new { plain = new { _0 = new { wireProtocolVersion = 19 } } } });
        Assert.Equal("RemotePairing.ControlChannelMessageEnvelope", handshake["mangledTypeName"]);
        Assert.Equal(0UL, Field(handshake, "value", "sequenceNumber"));
        Assert.Equal(19L, Field(handshake, "value", "message", "plain", "_0", "wireProtocolVersion"));
        byte[] data = [0, 147, 254];
        var plain = RoundTrip(new { message = new { plain = new { _0 = new { data, startNewSession = true } } } });
        Assert.Equal(data, Assert.IsType<byte[]>(Field(plain, "value", "message", "plain", "_0", "data")));
        var body = RoundTrip(new { message = new { streamEncrypted = new { _0 = data } } });
        Assert.Equal(data, Assert.IsType<byte[]>(Field(body, "value", "message", "streamEncrypted", "_0")));
        Assert.Equal(Convert.ToBase64String(data), (string?)PairingChannel.Xpc.Unwrap(body)["message"]!["streamEncrypted"]!["_0"]);
        body["mangledTypeName"] = "Other";
        Assert.Throws<InvalidDataException>(() => PairingChannel.Xpc.Unwrap(body));
        Assert.Throws<InvalidDataException>(() => PairingChannel.Xpc.Unwrap(new()));
    }

    private sealed class Identity(byte[] key) : TlsPskIdentityManager
    {
        public byte[] GetHint() => [];
        public byte[] GetPsk(byte[] identity) => identity.Length == 0 ? key.ToArray() : throw new InvalidDataException();
    }

    private sealed class Server(byte[] key) : PskTlsServer(new BcTlsCrypto(new SecureRandom()), new Identity(key))
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv12];
        protected override int[] GetSupportedCipherSuites() => [CipherSuite.TLS_PSK_WITH_AES_128_GCM_SHA256];
    }

    [Fact]
    public async Task PskTunnelNegotiatesAndForwardsIpv6WhileReading()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var close = ct.Register(() => { client.Dispose(); server.Dispose(); });
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] packet = new byte[40];
        packet[0] = 0x60;
        var respond = Task.Run(async () =>
        {
            var tls = new TlsServerProtocol(server.GetStream());
            tls.Accept(new Server(key));
            var header = new byte[10];
            await tls.Stream.ReadExactlyAsync(header, ct);
            Assert.Equal("CDTunnel"u8.ToArray(), header[..8]);
            await tls.Stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(8))], ct);
            byte[] parameters = """{"clientParameters":{"address":"fd00::2","mtu":1400},"serverAddress":"fd00::1","serverRSDPort":1234}"""u8.ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), (ushort)parameters.Length);
            await tls.Stream.WriteAsync(header, ct);
            await tls.Stream.WriteAsync(parameters, ct);
            byte[] received = new byte[40];
            for (byte sequence = 0; sequence < 12; sequence++)
            {
                await tls.Stream.ReadExactlyAsync(received, ct);
                Assert.Equal(sequence, received[39]);
                await tls.Stream.WriteAsync(received, ct);
            }
        }, ct);
        var transport = new TlsClientProtocol(client.GetStream());
        await Task.Run(() => transport.Connect(new RemotePairingTransport.TunnelClient(key.ToArray())), ct);
        await using var proxy = await RemotePairingTransport.OpenTlsProxyAsync(transport, ct);
        Assert.Equal(1234, proxy.Parameters.ServerRsdPort);
        // Start the read first on every exchange. Scheduling it on a separate task can hide a
        // duplex deadlock if the write happens to win the race for Stream's async I/O gate.
        for (byte sequence = 0; sequence < 12; sequence++)
        {
            packet[39] = sequence;
            var read = proxy.ReadPacketAsync(ct);
            Assert.False(read.IsCompleted);
            await proxy.WritePacketAsync(packet, ct);
            Assert.Equal(packet, await read);
        }
        await respond;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ListenerRequiresSignedDeviceIdentity(bool trusted, bool quic)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var session = new RemotePinSession(client.GetStream(), false, "HOST", "", "", []);
        var device = new Ed25519PrivateKeyParameters(new SecureRandom());
        byte[] secret = new byte[32];
        using var certificateKey = quic ? RSA.Create(2048) : null;
        var publicKey = certificateKey?.ExportSubjectPublicKeyInfo();
        var port = session.VerifyAndListenAsync("DEVICE", device.GeneratePublicKey().GetEncoded(), "peer", secret, ct, publicKey);
        var wire = server.GetStream();
        Task<JsonObject> Read() => RemotePairingHandshake.ReadFrameAsync(wire, ct);
        Task Send(object body) => RemotePairingHandshake.WriteFrameAsync(wire, new { message = new { plain = new { _0 = body } } }, ct);
        Task Step(byte[] data) => Send(new { @event = new { _0 = new { pairingData = new { _0 = new { data, kind = "verifyManualPairing" } } } } });
        async Task<Dictionary<byte, byte[]>> Receive()
        {
            var body = (await Read())["message"]!["plain"]!["_0"]!["event"]!["_0"]!["pairingData"]!["_0"]!;
            Assert.Equal("verifyManualPairing", (string?)body["kind"]);
            return PairingWire.ReadTlv(Convert.FromBase64String((string)body["data"]!));
        }
        await Read();
        await Send(new { response = new { _1 = new { handshake = new { _0 = new { peerDeviceInfo = new { identifier = "DEVICE" } } } } } });
        var host = (await Receive())[3];
        var x = new X25519PrivateKeyParameters(new SecureRandom());
        var remote = x.GeneratePublicKey().GetEncoded();
        var shared = new byte[32];
        x.GenerateSecret(new X25519PublicKeyParameters(host), shared, 0);
        using var cipher = new ChaCha20Poly1305(HKDF.DeriveKey(HashAlgorithmName.SHA512, shared, 32,
            "Pair-Verify-Encrypt-Salt"u8.ToArray(), "Pair-Verify-Encrypt-Info"u8.ToArray()));
        var signer = new Ed25519Signer();
        signer.Init(true, device);
        signer.BlockUpdate([.. remote, .. "peer"u8, .. host], 0, 68);
        byte[] signature = signer.GenerateSignature();
        if (!trusted) signature[0] ^= 1;
        var proof = PairingWire.Encrypt(cipher, "\0\0\0\0PV-Msg02"u8.ToArray(), PairingWire.Tlv((1, "peer"u8.ToArray()), (10, signature)));
        await Step(PairingWire.Tlv((6, [2]), (3, remote), (5, proof)));
        if (!trusted)
        {
            await Assert.ThrowsAsync<CryptographicException>(() => port);
            return;
        }
        var third = PairingWire.ReadTlv(PairingWire.Decrypt(cipher, "\0\0\0\0PV-Msg03"u8.ToArray(), (await Receive())[5]));
        Assert.Equal("HOST"u8.ToArray(), third[1]);
        Assert.Equal(64, third[10].Length);
        await Step(PairingWire.Tlv((6, [4])));
        using var inbound = new ChaCha20Poly1305(HKDF.DeriveKey(HashAlgorithmName.SHA512, shared, 32, null, "ClientEncrypt-main"u8.ToArray()));
        using var outbound = new ChaCha20Poly1305(HKDF.DeriveKey(HashAlgorithmName.SHA512, shared, 32, null, "ServerEncrypt-main"u8.ToArray()));
        var packet = Convert.FromBase64String((string)(await Read())["message"]!["streamEncrypted"]!["_0"]!);
        var request = JsonNode.Parse(PairingWire.Decrypt(inbound, new byte[12], packet))!["request"]!["_0"]!["createListener"]!;
        Assert.Equal(quic ? "quic" : "tcp", (string?)request["transportProtocolType"]);
        Assert.Equal(Convert.ToBase64String(publicKey ?? shared), (string?)request["key"]);
        byte[] reply = PairingWire.Encrypt(outbound, new byte[12], """{"response":{"_1":{"createListener":{"port":1234}}}}"""u8.ToArray());
        await RemotePairingHandshake.WriteFrameAsync(wire, new { message = new { streamEncrypted = new { _0 = reply } } }, ct);
        Assert.Equal(1234, await port);
        Assert.Equal(shared, secret);
    }
}
