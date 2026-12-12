namespace iMobileDevice.Managed.Dvt;

using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

// The DTX message boundary need not coincide with a v3 chunk boundary.
internal sealed class KernelTraceDecoder
{
    private const uint V2 = 0x55aa0200, V3 = 0x55aa0300;
    private const int Limit = 64 * 1024 * 1024;
    private readonly MemoryStream pending = new();
    private uint version;
    public KernelTraceClock? Clock { get; private set; }
    public Dictionary<ulong, long> Threads { get; } = [];
    public Dictionary<long, string> Names { get; } = [];

    internal List<byte[]> Feed(byte[] block)
    {
        if (version == V2) return [block];
        if (pending.Length + block.Length > Limit) throw new InvalidDataException("Oversized trace chunk.");
        pending.Write(block);
        var data = pending.GetBuffer().AsSpan(0, (int)pending.Length);
        var records = new List<byte[]>();
        if (version == 0 && data.Length >= 8)
        {
            uint magic = ReadUInt32LittleEndian(data);
            if (magic == V2)
            {
                uint count = ReadUInt32LittleEndian(data[4..]);
                if (count > 1000000) throw new InvalidDataException("Invalid thread map size.");
                int size = (int)count * 32, start = (288 + size + 4095) & ~4095;
                if (data.Length < start) return records;
                Map(data.Slice(288, size));
                version = V2;
                records.Add(data[start..].ToArray());
                pending.SetLength(0);
                pending.Capacity = 0;
                return records;
            }
            if (magic is not (V3 or 0x1000 or 0x1e00)) throw new InvalidDataException("Expected a kdebug v2 or v3 trace.");
        }
        while (data.Length >= 16)
        {
            uint tag = ReadUInt32LittleEndian(data);
            ulong length = ReadUInt64LittleEndian(data[8..]);
            if (length > Limit - 24) throw new InvalidDataException("Invalid trace payload length.");
            int size = (int)length;
            // The optional future-events timestamp is excluded from the length by some producers.
            if (tag == 0x1e00 && size % 64 == 0) size += 8;
            int next = (16 + size + 7) & ~7;
            if (data.Length < next) break;
            var body = data.Slice(16, size);
            switch (tag)
            {
                case V3 or 0x1000:
                    if (size < 40) throw new InvalidDataException("Truncated kdebug v3 header.");
                    uint num = ReadUInt32LittleEndian(body), den = ReadUInt32LittleEndian(body[4..]);
                    ulong secs = ReadUInt64LittleEndian(body[16..]);
                    uint micros = ReadUInt32LittleEndian(body[24..]);
                    if (num > 0 && den > 0 && secs is > 0 and < 253402300800 && micros < 1000000)
                        Clock = new(DateTimeOffset.FromUnixTimeSeconds((long)secs).AddTicks(micros * 10),
                            ReadUInt64LittleEndian(body[8..]), num, den);
                    version = V3;
                    break;
                case 0x1d00:
                    Map(body);
                    break;
                case 0x1e00:
                    version = V3;
                    if (size % 64 != 8) throw new InvalidDataException("Misaligned kdebug records.");
                    records.Add(body[8..].ToArray());
                    break;
            }
            data = data[next..];
        }
        data.CopyTo(pending.GetBuffer());
        pending.SetLength(data.Length);
        return records;
    }

    private void Map(ReadOnlySpan<byte> entries)
    {
        if (entries.Length % 32 != 0) throw new InvalidDataException("Truncated thread map.");
        for (; !entries.IsEmpty; entries = entries[32..])
        {
            long pid = ReadUInt32LittleEndian(entries[8..]);
            string name = Encoding.UTF8.GetString(entries.Slice(12, 20)).Split('\0')[0];
            if (pid == 1 && name == "kernel_task") pid = 0;
            Threads[ReadUInt64LittleEndian(entries)] = pid;
            Names[pid] = name;
        }
    }
}
