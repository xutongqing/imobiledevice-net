namespace iMobileDevice.Managed.RemotePairing;

using System.Buffers.Binary;
using System.Text;

/// <summary>Decode the OPACK dictionary in an authenticated pairing identity.</summary>
internal sealed class PairingIdentityInfo(byte[] data)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int offset;
    private readonly List<object> references = [];

    internal Dictionary<string, object> Read()
    {
        if (ReadValue(0) is not Dictionary<string, object> result || offset != data.Length)
            throw new InvalidDataException("Expected one OPACK identity dictionary.");
        return result;
    }

    private ReadOnlySpan<byte> Take(int length)
    {
        if (length < 0 || length > data.Length - offset) throw new InvalidDataException("Truncated OPACK identity.");
        var slice = data.AsSpan(offset, length);
        offset += length;
        return slice;
    }

    private object ReadValue(int depth)
    {
        if (depth > 24) throw new InvalidDataException("Excessive nesting in pairing info.");
        byte kind = Take(1)[0];
        if (kind is 1 or 2) return kind == 1;
        if (kind is >= 8 and <= 0x2f) return kind - 8;
        if (kind is >= 0xa0 and <= 0xc4)
        {
            int n = kind - 0xc0;
            long index = kind - 0xa0;
            if (n > 0)
            {
                index = 0;
                var encoded = Take(n);
                for (int i = n - 1; i >= 0; i--) index = (index << 8) | encoded[i];
            }
            if (index >= references.Count) throw new InvalidDataException("Invalid OPACK reference.");
            return references[(int)index];
        }
        if (kind is >= 0xd0 and <= 0xef)
        {
            bool dictionary = kind >= 0xe0;
            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            var entries = new List<object>();
            int size = kind & 15;
            for (int i = 0; size == 15 || i < size; i++)
            {
                if (size == 15 && offset < data.Length && data[offset] == 3)
                {
                    offset++;
                    // opack2 writes the terminator key with a value, normally another terminator.
                    if (dictionary && offset < data.Length)
                    {
                        if (data[offset] == 3) offset++;
                        else _ = ReadValue(depth + 1);
                    }
                    break;
                }
                var item = ReadValue(depth + 1);
                if (!dictionary) entries.Add(item);
                else if (item is not string key || !fields.TryAdd(key, ReadValue(depth + 1)))
                    throw new InvalidDataException("Invalid OPACK dictionary key.");
            }
            return dictionary ? fields : entries;
        }
        if (kind is >= 0x40 and <= 0x64 or >= 0x70 and <= 0x94)
        {
            bool text = kind < 0x70;
            int n = kind - (text ? 0x40 : 0x70);
            int length = n switch { <= 32 => n, 33 => Take(1)[0], 34 => BinaryPrimitives.ReadUInt16BigEndian(Take(2)),
                35 => checked((int)BinaryPrimitives.ReadUInt32BigEndian(Take(4))), _ => checked((int)BinaryPrimitives.ReadUInt64BigEndian(Take(8))) };
            var bytes = Take(length);
            object value = text ? Utf8.GetString(bytes) : bytes.ToArray();
            if (length >= (text ? 1 : 2)) references.Add(value);
            return value;
        }
        object scalar = kind switch
        {
            0x06 or 0x36 => (object)BinaryPrimitives.ReadDoubleLittleEndian(Take(8)),
            0x30 => (long)Take(1)[0], 0x31 => (long)BinaryPrimitives.ReadInt16LittleEndian(Take(2)),
            0x32 => (long)BinaryPrimitives.ReadUInt32LittleEndian(Take(4)), 0x33 => BinaryPrimitives.ReadUInt64LittleEndian(Take(8)),
            0x35 => (object)BinaryPrimitives.ReadSingleLittleEndian(Take(4)), _ => throw new InvalidDataException($"Unknown OPACK type {kind:X2}.")
        };
        if (scalar is not (long and >= -1 and <= 39 or ulong and <= 39)) references.Add(scalar);
        return scalar;
    }
}
