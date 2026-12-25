namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;

/// <summary>A complete encoded screen frame. The data remains valid after the next frame arrives.</summary>
public sealed class MirrorFrame
{
    public long Sequence { get; }
    public TimeSpan Timestamp { get; }
    public string ContentType { get; }
    public ReadOnlyMemory<byte> Data { get; }
    public int Width { get; }
    public int Height { get; }

    internal MirrorFrame(byte[] bytes, long sequence, TimeSpan timestamp)
    {
        if (bytes.Length > 64 * 1024 * 1024) throw new InvalidDataException("Screen frame exceeds 64 MiB.");
        (ContentType, Width, Height) = ReadSize(bytes);
        if (Width is < 1 or > 16384 || Height is < 1 or > 16384 || (long)Width * Height > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid screen dimensions.");
        Sequence = sequence;
        Timestamp = timestamp;
        Data = bytes;
    }

    private static (string, int, int) ReadSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 45 && bytes[0] == 137 && bytes.Slice(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8) &&
            bytes.Slice(12, 4).SequenceEqual("IHDR"u8) && bytes.Slice(bytes.Length - 8, 4).SequenceEqual("IEND"u8))
            return ("image/png", BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..]));

        if (bytes.Length >= 12 && bytes[0] == 255 && bytes[1] == 216 && bytes[^2] == 255 && bytes[^1] == 217)
        {
            var rest = bytes[2..];
            while (rest.Length >= 4 && rest[0] == 255)
            {
                if (rest[1] == 255) { rest = rest[1..]; continue; }
                byte marker = rest[1];
                int size = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
                if (size < 2 || size + 2 > rest.Length || marker == 0xda) break;
                if (marker is 0xc0 or 0xc1 or 0xc2 && size >= 8)
                    return ("image/jpeg", BinaryPrimitives.ReadUInt16BigEndian(rest[7..]), BinaryPrimitives.ReadUInt16BigEndian(rest[5..]));
                rest = rest[(size + 2)..];
            }
        }
        throw new InvalidDataException("Expected a complete PNG or JPEG screen frame.");
    }
}
