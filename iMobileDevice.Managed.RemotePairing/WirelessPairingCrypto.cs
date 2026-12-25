namespace iMobileDevice.Managed.RemotePairing;

using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

public sealed class WirelessPairingCrypto : IWirelessPairingCrypto
{
    public WirelessPairingProof Begin(string pin, byte[] salt, byte[] peerKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        if (salt.Length is 0 or > 64 || peerKey.Length is 0 or > 384) throw new InvalidDataException("Invalid Pair-Setup challenge.");
        var group = Srp6StandardGroups.rfc5054_3072;
        var peer = new BigInteger(1, peerKey);
        if (peer.SignValue <= 0 || peer.CompareTo(group.N) >= 0) throw new CryptographicException("Invalid SRP public value.");
        var client = new Srp6Client();
        client.Init(group.N, group.G, new Sha512Digest(), new SecureRandom());
        byte[] username = "Pair-Setup"u8.ToArray(), password = Encoding.UTF8.GetBytes(pin);
        byte[] publicKey;
        try { publicKey = client.GenerateClientCredentials(salt, username, password).ToByteArrayUnsigned(); }
        finally { CryptographicOperations.ZeroMemory(password); }
        return Finish(salt, publicKey, peer.ToByteArrayUnsigned(), client.CalculateSecret(peer).ToByteArrayUnsigned());
    }

    internal static (Srp6Server Server, byte[] Key) StartServer(string pin, byte[] salt)
    {
        var group = Srp6StandardGroups.rfc5054_3072;
        var verifier = new Srp6VerifierGenerator();
        verifier.Init(group.N, group.G, new Sha512Digest());
        var password = Encoding.UTF8.GetBytes(pin);
        BigInteger v;
        try { v = verifier.GenerateVerifier(salt, "Pair-Setup"u8.ToArray(), password); }
        finally { CryptographicOperations.ZeroMemory(password); }
        var server = new Srp6Server();
        server.Init(group.N, group.G, v, new Sha512Digest(), new SecureRandom());
        var key = server.GenerateServerCredentials().ToByteArrayUnsigned();
        return (server, key);
    }

    internal static WirelessPairingProof FinishServer(Srp6Server server, byte[] salt, byte[] clientKey, byte[] serverKey)
    {
        var peer = new BigInteger(1, clientKey);
        if (clientKey.Length is 0 or > 384 || peer.SignValue <= 0 || peer.CompareTo(Srp6StandardGroups.rfc5054_3072.N) >= 0)
            throw new CryptographicException("Invalid SRP client public value.");
        return Finish(salt, peer.ToByteArrayUnsigned(), serverKey, server.CalculateSecret(peer).ToByteArrayUnsigned());
    }

    private static WirelessPairingProof Finish(byte[] salt, byte[] publicKey, byte[] peerKey, byte[] secret)
    {
        byte[] sessionKey;
        try { sessionKey = SHA512.HashData(secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }

        var group = Srp6StandardGroups.rfc5054_3072;
        var username = "Pair-Setup"u8.ToArray();
        // Apple hashes unsigned big-endian integers without padding outside SRP's k and u.
        byte[] n = SHA512.HashData(group.N.ToByteArrayUnsigned());
        byte[] g = SHA512.HashData(group.G.ToByteArrayUnsigned());
        for (int i = 0; i < n.Length; i++) n[i] ^= g[i];
        var proof = Hash(new BigInteger(1, n).ToByteArrayUnsigned(), new BigInteger(1, SHA512.HashData(username)).ToByteArrayUnsigned(),
            salt, publicKey, peerKey, sessionKey);
        return new WirelessPairingProof(publicKey, proof, Hash(publicKey, proof, sessionKey), sessionKey);
    }

    private static byte[] Hash(params byte[][] fields)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        foreach (byte[] field in fields) hash.AppendData(field);
        return hash.GetHashAndReset();
    }

    public (byte[] PublicKey, byte[] Signature) SignController(byte[] prefix, byte[] accountId)
    {
        return SignIdentity(new Ed25519PrivateKeyParameters(new SecureRandom()), prefix, accountId);
    }

    internal static (byte[] PublicKey, byte[] Signature) SignIdentity(Ed25519PrivateKeyParameters identity, byte[] prefix, byte[] accountId)
    {
        var publicKey = identity.GeneratePublicKey().GetEncoded();
        var signature = new Ed25519Signer();
        signature.Init(true, identity);
        signature.BlockUpdate(prefix, 0, prefix.Length);
        signature.BlockUpdate(accountId, 0, accountId.Length);
        signature.BlockUpdate(publicKey, 0, publicKey.Length);
        return (publicKey, signature.GenerateSignature());
    }
}
