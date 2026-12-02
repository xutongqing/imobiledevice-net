namespace iMobileDevice.Tools;

using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

internal sealed class WirelessPairingCrypto : IWirelessPairingCrypto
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
        byte[] secret = client.CalculateSecret(peer).ToByteArrayUnsigned();
        byte[] sessionKey;
        try { sessionKey = SHA512.HashData(secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }

        // Apple hashes unsigned big-endian integers without padding outside SRP's k and u.
        byte[] n = SHA512.HashData(group.N.ToByteArrayUnsigned());
        byte[] g = SHA512.HashData(group.G.ToByteArrayUnsigned());
        for (int i = 0; i < n.Length; i++) n[i] ^= g[i];
        var proof = Hash(new BigInteger(1, n).ToByteArrayUnsigned(), new BigInteger(1, SHA512.HashData(username)).ToByteArrayUnsigned(),
            salt, publicKey, peer.ToByteArrayUnsigned(), sessionKey);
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
        var identity = new Ed25519PrivateKeyParameters(new SecureRandom());
        var publicKey = identity.GeneratePublicKey().GetEncoded();
        var signature = new Ed25519Signer();
        signature.Init(true, identity);
        signature.BlockUpdate(prefix, 0, prefix.Length);
        signature.BlockUpdate(accountId, 0, accountId.Length);
        signature.BlockUpdate(publicKey, 0, publicKey.Length);
        return (publicKey, signature.GenerateSignature());
    }
}
