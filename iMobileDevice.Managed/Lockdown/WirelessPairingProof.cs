namespace iMobileDevice.Managed.Lockdown;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

/// <summary>Supplies the SRP-6a and Ed25519 operations for a device-displayed PIN. The CLI uses Bouncy Castle.</summary>
public interface IWirelessPairingCrypto
{
    WirelessPairingProof Begin(string pin, byte[] salt, byte[] peerKey);

    /// <summary>Creates an Ed25519 key and signs prefix, account ID, then the raw public key.</summary>
    (byte[] PublicKey, byte[] Signature) SignController(byte[] prefix, byte[] accountId);
}

/// <summary>One SRP exchange. The caller transfers ownership of the session key and expected proof to this object.</summary>
public sealed class WirelessPairingProof(byte[] publicKey, byte[] proof, byte[] expectedPeerProof, byte[] sessionKey) : IDisposable
{
    internal byte[] PublicKey { get; } = publicKey;
    internal byte[] Proof { get; } = proof;
    internal byte[] ServerProof => expectedPeerProof;
    internal void Verify(byte[] peerProof)
    {
        if (!CryptographicOperations.FixedTimeEquals(expectedPeerProof, peerProof))
            throw new CryptographicException("Device failed the Pair-Setup proof.");
    }

    internal byte[] Derive(string salt, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, sessionKey, 32, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));

    internal ChaCha20Poly1305 Cipher(string salt, string info)
    {
        var key = Derive(salt, info);
        try { return new ChaCha20Poly1305(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(sessionKey);
        CryptographicOperations.ZeroMemory(expectedPeerProof);
    }
}

internal static class PairingWire
{
    internal static byte[] Encrypt(ChaCha20Poly1305 cipher, byte[] nonce, byte[] plain)
    {
        var output = new byte[checked(plain.Length + 16)];
        cipher.Encrypt(nonce, plain, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length));
        return output;
    }

    internal static byte[] Decrypt(ChaCha20Poly1305 cipher, byte[] nonce, byte[] data)
    {
        if (data.Length < 16 || nonce.Length != 12) throw new InvalidDataException("Invalid Pair-Setup encrypted envelope.");
        var plain = new byte[data.Length - 16];
        cipher.Decrypt(nonce, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain);
        return plain;
    }

    internal static byte[] Tlv(params (byte Type, byte[] Data)[] fields)
    {
        using var output = new MemoryStream();
        foreach (var (type, data) in fields)
        {
            for (int start = 0; start < data.Length || start == 0; start += 255)
            {
                int n = Math.Min(255, data.Length - start);
                output.WriteByte(type);
                output.WriteByte((byte)n);
                output.Write(data, start, n);
            }
        }
        return output.ToArray();
    }

    internal static Dictionary<byte, byte[]> ReadTlv(byte[] payload)
    {
        if (payload.Length > 65535) throw new InvalidDataException("Pair-Setup reply is too large.");
        var fields = new Dictionary<byte, MemoryStream>();
        for (int start = 0; start < payload.Length;)
        {
            if (payload.Length - start < 2) throw new InvalidDataException("Truncated pairing TLV header.");
            byte type = payload[start++], n = payload[start++];
            if (payload.Length - start < n) throw new InvalidDataException("Truncated pairing TLV value.");
            if (!fields.TryGetValue(type, out var field)) fields.Add(type, field = new MemoryStream());
            field.Write(payload, start, n);
            start += n;
        }
        return fields.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
    }

    // Pair-Setup host info only uses short OPACK dictionaries containing primitive values.
    internal static byte[] PackInfo(params (string Key, object Value)[] fields)
    {
        if (fields.Length > 14) throw new ArgumentOutOfRangeException(nameof(fields));
        using var output = new MemoryStream();
        output.WriteByte((byte)(0xE0 + fields.Length));
        void Blob(int first, byte[] bytes)
        {
            if (bytes.Length <= 32) output.WriteByte((byte)(first + bytes.Length));
            else if (bytes.Length <= 255) { output.WriteByte((byte)(first + 33)); output.WriteByte((byte)bytes.Length); }
            else
            {
                output.WriteByte((byte)(first + 34));
                Span<byte> size = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(size, checked((ushort)bytes.Length));
                output.Write(size);
            }
            output.Write(bytes);
        }
        foreach (var (key, value) in fields)
        {
            Blob(0x40, Encoding.UTF8.GetBytes(key));
            switch (value)
            {
                case string s: Blob(0x40, Encoding.UTF8.GetBytes(s)); break;
                case byte[] bytes: Blob(0x70, bytes); break;
                case bool b: output.WriteByte(b ? (byte)1 : (byte)2); break;
                default: throw new ArgumentException("Unsupported pairing info type.");
            }
        }
        return output.ToArray();
    }
}
