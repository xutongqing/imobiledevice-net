namespace iMobileDevice.Managed.RemotePairing;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

internal sealed partial class RemotePinSession(PairingChannel channel, bool responder, string hostId, string name, string model, byte[] hostIrk) : IDisposable
{
    internal RemotePinSession(Stream stream, bool responder, string hostId, string name, string model, byte[] hostIrk)
        : this(new PairingChannel.Framed(stream), responder, hostId, name, model, hostIrk) { }

    private Ed25519PrivateKeyParameters identity = new(new SecureRandom());
    private PlistDictionary? previous;
    private FileStream? recordLease;
    private int sequence;

    private static string RecordPath(string identifier)
    {
        BackupStorage.ValidateIdentifier(identifier);
        string folder = RemotePairingRecords.DefaultFolder();
        BackupStorage.CreatePrivateDirectory(folder);
        return BackupStorage.Resolve(folder, "remote_" + identifier + ".plist");
    }

    private async Task LoadIdentityAsync(string identifier, CancellationToken token)
    {
        var path = RecordPath(identifier);
        recordLease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!File.Exists(path)) return;
        var bytes = await File.ReadAllBytesAsync(path, token);
        PlistDictionary old;
        try { old = PlistSerializer.Parse(bytes).AsDictionary(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (old.GetData("private_key") is not { Length: 32 } key) throw new InvalidDataException("Invalid saved remote pairing key.");
        var saved = new Ed25519PrivateKeyParameters(key);
        if (old.GetData("public_key") is not { Length: 32 } pub || !CryptographicOperations.FixedTimeEquals(saved.GeneratePublicKey().GetEncoded(), pub))
            throw new InvalidDataException("Inconsistent saved remote pairing keys.");
        identity = saved;
        previous = old;
        if (!responder && old.GetString("host_identifier") is { Length: > 0 } identifierOverride) hostId = identifierOverride;
    }

    private Task SendAsync(object data, CancellationToken token) =>
        channel.WriteAsync(new { message = new { plain = new { _0 = data } },
            originatedBy = responder ? "device" : "host", sequenceNumber = sequence++ }, token);

    private async Task<JsonObject> ReceiveAsync(CancellationToken token)
    {
        var reply = await channel.ReadAsync(token);
        return reply["message"]?["plain"]?["_0"] as JsonObject ?? throw new InvalidDataException("Unexpected RemotePairing envelope.");
    }

    private Task SendStepAsync(byte[] data, bool start, CancellationToken token)
    {
        const string kind = "setupManualPairing";
        object payload = start ? new { data, kind, startNewSession = true, sendingHost = name } : new { data, kind, startNewSession = false };
        return SendAsync(new { @event = new { _0 = new { pairingData = new { _0 = payload } } } }, token);
    }

    private async Task<Dictionary<byte, byte[]>> ReceiveStepAsync(byte state, CancellationToken token, string expectedKind = "setupManualPairing")
    {
        var body = (await ReceiveAsync(token))["event"]?["_0"];
        if (state == 2 && body?["awaitingUserConsent"] != null) body = (await ReceiveAsync(token))["event"]?["_0"];
        if (body?["pairingRejectedWithError"] != null) throw new IOException("The device declined pairing.");
        var packet = body?["pairingData"]?["_0"];
        if ((string?)packet?["kind"] is string kind && kind != expectedKind) throw new InvalidDataException("Unexpected pairing exchange.");
        var raw = (string?)packet?["data"] ?? throw new InvalidDataException("Missing pairing data.");
        var fields = PairingWire.ReadTlv(Convert.FromBase64String(raw));
        if (fields.TryGetValue(7, out var error)) throw new IOException($"Device rejected pairing (code {Convert.ToHexString(error)}).");
        if (fields.GetValueOrDefault((byte)6) is not { Length: 1 } step || step[0] != state)
            throw new InvalidDataException($"Expected pairing step {state}.");
        return fields;
    }

    private byte[] Identity(WirelessPairingProof setup, string role, bool includeUdid)
    {
        var account = Encoding.UTF8.GetBytes(hostId);
        var prefix = setup.Derive($"Pair-Setup-{role}-Sign-Salt", $"Pair-Setup-{role}-Sign-Info");
        var (key, signature) = WirelessPairingCrypto.SignIdentity(identity, prefix, account);
        CryptographicOperations.ZeroMemory(prefix);
        byte[] mac = hostIrk[..6];
        mac[0] = (byte)((mac[0] | 2) & 0xfe);
        var fields = new List<(string, object)> { ("altIRK", hostIrk), ("btAddr", string.Join(":", mac.Select(b => b.ToString("X2")))),
            ("mac", mac), ("remotepairing_serial_number", Convert.ToHexString(key.AsSpan(0, 6))), ("accountID", hostId), ("model", model), ("name", name) };
        if (includeUdid) fields.Add(("remotepairing_udid", ""));
        return PairingWire.Tlv((1, account), (3, key), (10, signature), (17, PairingWire.PackInfo(fields.ToArray())));
    }

    private static Dictionary<string, object> PeerIdentity(WirelessPairingProof setup, string role, byte[] data)
    {
        var tlv = PairingWire.ReadTlv(data);
        var account = tlv[1];
        var key = tlv[3];
        var signature = tlv[10];
        if (key.Length != 32 || signature.Length != 64) throw new InvalidDataException("Invalid peer identity key or signature.");
        var prefix = setup.Derive($"Pair-Setup-{role}-Sign-Salt", $"Pair-Setup-{role}-Sign-Info");
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(key));
        verifier.BlockUpdate(prefix, 0, prefix.Length);
        CryptographicOperations.ZeroMemory(prefix);
        verifier.BlockUpdate(account, 0, account.Length);
        verifier.BlockUpdate(key, 0, key.Length);
        if (!verifier.VerifySignature(signature)) throw new CryptographicException("Invalid peer pairing signature.");
        var info = new PairingIdentityInfo(tlv[17]).Read();
        if (info.GetValueOrDefault("accountID") is not string id || id != Encoding.UTF8.GetString(account))
            throw new InvalidDataException("The peer returned inconsistent pairing identifiers.");
        info["public_key"] = key;
        return info;
    }

    internal async Task<string> PairAsync(string advertisedId, CancellationToken token, bool remoteUnlock = false, bool trustedUsb = false)
    {
        if (trustedUsb && File.Exists(RecordPath(advertisedId)))
        {
            await LoadIdentityAsync(advertisedId, token);
            if (previous?.GetData("peer_public_key") is not { Length: 32 } key)
                throw new InvalidDataException("Saved pairing lacks a peer public key.");
            var secret = new byte[32];
            try
            {
                await VerifyAsync(advertisedId, key, previous.GetString("peer_identifier"), secret, token);
                if (remoteUnlock && string.IsNullOrEmpty(previous.GetString("remote_unlock_host_key")))
                {
                    using var client = Derive(secret, "ClientEncrypt-main");
                    using var server = Derive(secret, "ServerEncrypt-main");
                    await RequestUnlockKeyAsync(advertisedId, client, server, token);
                }
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
            return RecordPath(advertisedId);
        }
        await SendAsync(new { request = new { _0 = new { handshake = new { _0 = new
        { hostOptions = new { attemptPairVerify = false }, wireProtocolVersion = 19 } } } } }, token);
        var handshake = (await ReceiveAsync(token))["response"]?["_1"]?["handshake"]?["_0"] ?? throw new InvalidDataException("Missing pairing handshake.");
        if (handshake["deviceOptions"]?["allowsPairSetup"]?.GetValue<bool>() == false)
            throw new IOException("The device is not accepting new pairings.");
        string modelId = (string?)handshake["peerDeviceInfo"]?["model"] ?? "";
        if (trustedUsb && (string?)handshake["peerDeviceInfo"]?["udid"] is { Length: > 0 } udid &&
            !string.Equals(udid.Replace("-", ""), advertisedId.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("RemotePairing reported a different USB device.");
        await LoadIdentityAsync(advertisedId, token);
        if (previous?.GetData("host_alt_irk") is { Length: 16 } savedIrk) hostIrk = savedIrk;
        await SendStepAsync(PairingWire.Tlv((0, [0]), (6, [1])), true, token);
        var m2 = await ReceiveStepAsync(2, token);
        string pin;
        if (trustedUsb && (modelId.StartsWith("iPhone", StringComparison.Ordinal) || modelId.StartsWith("iPad", StringComparison.Ordinal)))
            pin = "000000"; // SRP setup value defined for the trusted Lockdown transport.
        else
        {
            Console.Error.Write("Enter the PIN displayed by the device: ");
            pin = (await Console.In.ReadLineAsync(token))?.Trim() ?? throw new EndOfStreamException("No PIN entered.");
        }
        using var setup = new WirelessPairingCrypto().Begin(pin, m2[2], m2[3]);
        await SendStepAsync(PairingWire.Tlv((6, [3]), (3, setup.PublicKey), (4, setup.Proof)), false, token);
        setup.Verify((await ReceiveStepAsync(4, token))[4]);
        using var cipher = setup.Cipher("Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");
        var m5 = PairingWire.Encrypt(cipher, "\0\0\0\0PS-Msg05"u8.ToArray(), Identity(setup, "Controller", false));
        await SendStepAsync(PairingWire.Tlv((5, m5), (6, [5])), false, token);
        var m6 = (await ReceiveStepAsync(6, token))[5];
        var peer = PeerIdentity(setup, "Accessory", PairingWire.Decrypt(cipher, "\0\0\0\0PS-Msg06"u8.ToArray(), m6));
        CheckPreviousPeer(peer);
        string path = await SaveAsync(advertisedId, peer);
        if (remoteUnlock)
        {
            using var client = setup.Cipher("", "ClientEncrypt-main");
            using var server = setup.Cipher("", "ServerEncrypt-main");
            await RequestUnlockKeyAsync(advertisedId, client, server, token);
        }
        return path;
    }

    private async Task RequestUnlockKeyAsync(string identifier, ChaCha20Poly1305 client, ChaCha20Poly1305 server, CancellationToken token)
    {
        var response = await FirstRequestAsync(client, server, new { createRemoteUnlockKey = new { } }, token);
        if ((string?)response?["createRemoteUnlockKey"]?["hostKey"] is not { Length: > 0 } key)
            throw new IOException("The device did not issue a remote unlock key. The pairing was saved.");
        string path = RecordPath(identifier);
        byte[] original = await File.ReadAllBytesAsync(path, token);
        PlistDictionary record;
        try { record = PlistSerializer.Parse(original).AsDictionary(); }
        finally { CryptographicOperations.ZeroMemory(original); }
        record["remote_unlock_host_key"] = key;
        byte[] bytes = PlistSerializer.WriteXml(record);
        try { await PairRecord.WriteFileAsync(path, bytes, token); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<string> AcceptAsync(CancellationToken token)
    {
        var handshake = (await ReceiveAsync(token))["request"]?["_0"]?["handshake"]?["_0"]
            ?? throw new InvalidDataException("Expected a device-initiated pairing handshake.");
        if ((bool?)handshake["hostOptions"]?["attemptPairVerify"] == true)
            throw new IOException("The device requested verification of a previous pairing.");
        var options = new { allowsPairSetup = true, allowsPinlessPairing = false, allowsIncomingTunnelConnections = false,
            allowsUpgradeOfLockdownPairings = false, allowsSharingSensitiveInfo = false };
        var info = new { udid = "", deviceKVSIncludesSensitiveInfo = false, identifier = hostId, name, model };
        await SendAsync(new { response = new { forRequestIdentifier = 0, _1 = new { handshake = new { _0 = new
        { wireProtocolVersion = 26, minimumSupportedWireProtocolVersion = 8, deviceOptions = options, peerDeviceInfo = info } } } } }, token);
        var m1 = await ReceiveStepAsync(1, token);
        if (m1.GetValueOrDefault((byte)0) is not [0]) throw new InvalidDataException("Expected PIN Pair-Setup.");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        salt[0] |= 0x80;
        string pin = RandomNumberGenerator.GetInt32(1000000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var (server, key) = WirelessPairingCrypto.StartServer(pin, salt);
        while (key.Length != 384) (server, key) = WirelessPairingCrypto.StartServer(pin, salt);
        Console.Error.WriteLine($"Enter this code on the device: {pin}");
        await SendStepAsync(PairingWire.Tlv((6, [2]), (2, salt), (3, key)), false, token);
        var m3 = await ReceiveStepAsync(3, token);
        using var setup = WirelessPairingCrypto.FinishServer(server, salt, m3[3], key);
        if (!CryptographicOperations.FixedTimeEquals(setup.Proof, m3[4]))
        {
            await SendStepAsync(PairingWire.Tlv((6, [4]), (7, [2])), false, token);
            throw new CryptographicException("The device did not prove knowledge of the displayed PIN.");
        }
        await SendStepAsync(PairingWire.Tlv((6, [4]), (4, setup.ServerProof)), false, token);
        using var cipher = setup.Cipher("Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");
        var m5 = (await ReceiveStepAsync(5, token))[5];
        var peer = PeerIdentity(setup, "Controller", PairingWire.Decrypt(cipher, "\0\0\0\0PS-Msg05"u8.ToArray(), m5));
        if (peer.GetValueOrDefault("altIRK") is not byte[] { Length: 16 } || peer.GetValueOrDefault("model") is not string ||
            peer.GetValueOrDefault("name") is not string)
            throw new InvalidDataException("Missing device identity information in the signed pairing exchange.");
        var deviceId = peer.GetValueOrDefault("remotepairing_udid") as string;
        if (string.IsNullOrWhiteSpace(deviceId)) deviceId = (string)peer["accountID"];
        await LoadIdentityAsync(deviceId, token);
        CheckPreviousPeer(peer);
        var m6 = PairingWire.Encrypt(cipher, "\0\0\0\0PS-Msg06"u8.ToArray(), Identity(setup, "Accessory", true));
        await SendStepAsync(PairingWire.Tlv((5, m6), (6, [6])), false, token);
        return await SaveAsync(deviceId, peer);
    }

    private void CheckPreviousPeer(Dictionary<string, object> peer)
    {
        if (previous == null) return;
        if (previous.GetData("peer_public_key") is { } savedKey)
        {
            if (!CryptographicOperations.FixedTimeEquals(savedKey, (byte[])peer["public_key"]))
                throw new CryptographicException("The device identity differs from the saved pairing record.");
            return;
        }
        // Older Python records can identify the device by its IRK or UDID instead.
        if (previous.GetData("peer_alt_irk") is { Length: 16 } savedIrk &&
            peer.GetValueOrDefault("altIRK") is byte[] irk && CryptographicOperations.FixedTimeEquals(savedIrk, irk)) return;
        if (previous.GetString("peer_udid") is { Length: > 0 } udid &&
            string.Equals(udid, peer.GetValueOrDefault("remotepairing_udid") as string, StringComparison.OrdinalIgnoreCase)) return;
        if (previous.GetString("remote_unlock_host_key") is { Length: > 0 } || previous.ContainsKey("peer_alt_irk") ||
            previous.GetString("peer_udid") is { Length: > 0 })
            throw new CryptographicException("Could not verify the device against its existing pairing record.");
    }

    private async Task<string> SaveAsync(string identifier, Dictionary<string, object> peer)
    {
        string path = RecordPath(identifier);
        var record = new PlistDictionary { ["public_key"] = identity.GeneratePublicKey().GetEncoded(), ["private_key"] = identity.GetEncoded(),
            ["remote_unlock_host_key"] = "", ["host_identifier"] = hostId, ["host_alt_irk"] = hostIrk,
            ["peer_public_key"] = (byte[])peer["public_key"], ["peer_identifier"] = (string)peer["accountID"],
            ["peer_name"] = peer.GetValueOrDefault("name") as string ?? "",
            ["peer_model"] = peer.GetValueOrDefault("model") as string ?? "", ["peer_udid"] = peer.GetValueOrDefault("remotepairing_udid") as string ?? "" };
        if (previous != null)
            foreach (var (key, value) in previous)
                if (!record.ContainsKey(key) || key == "remote_unlock_host_key") record[key] = value;
        if (peer.GetValueOrDefault("altIRK") is byte[] { Length: 16 } irk) record["peer_alt_irk"] = irk;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] bytes = PlistSerializer.WriteXml(record);
        try { await PairRecord.WriteFileAsync(path, bytes, deadline.Token); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return path;
    }

    public void Dispose() => recordLease?.Dispose();
}
