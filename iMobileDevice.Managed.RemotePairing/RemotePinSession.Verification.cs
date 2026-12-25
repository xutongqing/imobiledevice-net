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
