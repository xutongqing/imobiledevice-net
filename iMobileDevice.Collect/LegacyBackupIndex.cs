namespace iMobileDevice.Collect;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

internal sealed record LegacyBackupRecord(long Offset, string Id, string Domain, string Path,
    uint Modified, uint Accessed, uint Changed, ulong Size);

internal static class LegacyBackupIndex
{
    public static IEnumerable<LegacyBackupRecord> Read(string path)
    {
        using var file = File.OpenRead(path);
        byte[] ReadBytes(int count)
        {
            var result = new byte[count];
            file.ReadExactly(result);
            return result;
        }
        byte[] ReadField()
        {
            ushort size = BinaryPrimitives.ReadUInt16BigEndian(ReadBytes(2));
            return size == ushort.MaxValue ? [] : ReadBytes(size);
        }

        if (!ReadBytes(6).AsSpan().SequenceEqual("mbdb\x05\x00"u8))
            throw new InvalidDataException("Unrecognized or encrypted legacy backup index.");
        while (file.Position < file.Length)
        {
            long offset = file.Position;
            byte[] domain = ReadField(), name = ReadField();
            ReadField(); // Link target
            ReadField(); // Content digest
            ReadField(); // Encryption key
            // Network byte order. Mode, inode, uid and gid occupy the first 18 bytes.
            byte[] metadata = ReadBytes(40);
            uint modified = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(18));
            uint accessed = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(22));
            uint changed = BinaryPrimitives.ReadUInt32BigEndian(metadata.AsSpan(26));
            ulong size = BinaryPrimitives.ReadUInt64BigEndian(metadata.AsSpan(30));
            for (int i = 0; i < metadata[39]; i++)
            {
                ReadField();
                ReadField();
            }
            // Legacy backup payloads are named using SHA-1(domain + "-" + relative path).
            string id = Convert.ToHexString(SHA1.HashData([.. domain, (byte)'-', .. name])).ToLowerInvariant();
            yield return new(offset, id, Encoding.UTF8.GetString(domain), Encoding.UTF8.GetString(name), modified, accessed, changed, size);
        }
    }
}
