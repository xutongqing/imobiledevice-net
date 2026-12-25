namespace iMobileDevice.Managed.RemoteXpc;

using System.IO.Compression;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

// RFB Extended Clipboard, text format only. Advertise a zero push limit and request data on notify.
internal sealed class VncClipboard
{
    internal const int EncodingId = unchecked((int)0xc0a1e5ce);
    private const uint Text = 1, Caps = 1u << 24, Request = 1u << 25, Peek = 1u << 26, Notify = 1u << 27, Provide = 1u << 28;
    internal const int Limit = 1024 * 1024;
    private static readonly UTF8Encoding Strict = new(false, true);
    private string? previous;
    public bool Extended { get; set; }

    private static byte[] ServerCut(uint flags, byte[] content)
    {
        int start = flags == 0 ? 8 : 12;
        var bytes = new byte[start + content.Length];
        bytes[0] = 3;
        WriteInt32BigEndian(bytes.AsSpan(4), flags == 0 ? content.Length : -(content.Length + 4));
        if (flags != 0) WriteUInt32BigEndian(bytes.AsSpan(8), flags);
        content.CopyTo(bytes, start);
        return bytes;
    }

    public byte[] Capabilities()
    {
        previous = null;
        return ServerCut(Caps | Request | Peek | Notify | Provide | Text, new byte[4]);
    }

    public byte[]? Publish(string? text)
    {
        if (text == previous) return null;
        if (text == null || text.Length > Limit || text.Contains('\0')) { previous = null; return null; }
        if (Extended)
        {
            if (Strict.GetByteCount(text.ReplaceLineEndings("\r\n")) >= Limit) { previous = null; return null; }
            previous = text;
            return ServerCut(Notify | Text, []);
        }
        if (text.Any(c => c > 255)) return null;
        previous = text;
        return ServerCut(0, Encoding.Latin1.GetBytes(text));
    }

    private static byte[] Encode(string text)
    {
        byte[] data = Strict.GetBytes(text.ReplaceLineEndings("\r\n") + '\0');
        using var buffer = new MemoryStream();
        using (var z = new ZLibStream(buffer, CompressionLevel.Fastest, true))
        {
            Span<byte> header = stackalloc byte[4];
            WriteInt32BigEndian(header, data.Length);
            z.Write(header);
            z.Write(data);
        }
        return ServerCut(Provide | Text, buffer.ToArray());
    }

    public (string? Value, byte[]? Response) Accept(bool extended, byte[] data)
    {
        if (!extended) return (previous = Encoding.Latin1.GetString(data), null);
        if (!Extended || data.Length < 4) throw new InvalidDataException("Unexpected extended clipboard message.");
        uint flags = ReadUInt32BigEndian(data);
        if ((flags & Caps) != 0) return default;
        switch (flags & 0xff000000)
        {
            case Peek: return (null, ServerCut(Notify | (previous == null ? 0 : Text), []));
            case Notify when (flags & Text) != 0: return (null, ServerCut(Request | Text, []));
            case Request when (flags & Text) != 0 && previous != null: return (null, Encode(previous));
            case Provide when (flags & Text) != 0:
                using (var compressed = new MemoryStream(data, 4, data.Length - 4))
                using (var z = new ZLibStream(compressed, CompressionMode.Decompress))
                {
                    Span<byte> header = stackalloc byte[4];
                    z.ReadExactly(header);
                    int count = ReadInt32BigEndian(header);
                    if (count is <= 0 or > Limit) throw new InvalidDataException("Invalid clipboard length.");
                    byte[] bytes = new byte[count];
                    z.ReadExactly(bytes);
                    if (bytes[^1] != 0) throw new InvalidDataException("Missing clipboard terminator.");
                    try { previous = Strict.GetString(bytes, 0, count - 1).ReplaceLineEndings("\n"); }
                    catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid clipboard UTF-8.", e); }
                    return (previous, null);
                }
            default: return default;
        }
    }
}
