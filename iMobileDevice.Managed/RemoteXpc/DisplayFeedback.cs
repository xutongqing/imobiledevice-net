namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;

public enum MirrorDecoder { Auto, Av, VideoToolbox }

/// <summary>Viewer settings. Media negotiation and receiver feedback only apply to CoreDevice video.</summary>
public sealed record DisplayViewerOptions
{
    public bool Https { get; init; }
    /// <summary>Offer browser HEVC decoding for CoreDevice video. MJPEG remains available.</summary>
    public bool BrowserHevc { get; init; } = true;
    public MirrorDecoder Decoder { get; init; }
    public DisplayStreamOptions Stream { get; init; } = new();
    public bool ReceiverControl { get; init; }
    public bool MotionKeyFrames { get; init; } = true;
    public bool Compensate { get; init; } = true;
}

internal sealed class DisplayFeedback(uint local, uint remote, DisplayViewerOptions options)
{
    private uint received, packets, timestamp;
    private long lastControl = -1000, lastRefresh = -1000, window = -1;
    private int bytes;
    private bool moving;
    private ushort? previous;

    // RCTL and frame receipts are independent of the normal RTCP receiver report.
    internal List<byte[]>? Observe(ReadOnlySpan<byte> rtp, long now)
    {
        uint ts = BinaryPrimitives.ReadUInt32BigEndian(rtp[4..]);
        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(rtp[2..]);
        if (previous is ushort last && unchecked((ushort)(seq - last)) is 0 or >= 32768) return null;
        previous = seq;
        if (timestamp != ts) packets = 0;
        timestamp = ts;
        received++;
        packets++;
        bytes += rtp.Length;
        if (window < 0) window = now;
        if ((rtp[1] & 128) == 0) return null;
        List<byte[]>? reports = null;
        if (options.ReceiverControl)
        {
            reports = [Packet(0x80cc0003, local, 5, ts)];
            if (now - lastControl >= 50)
            {
                reports.Add(Packet(0x80cc0007, local, 0x5243544c, 0x85000004, (ts >> 8) << 16,
                    packets, ts / 24 << 16, received << 16 | 0xea61));
                lastControl = now;
            }
        }
        packets = 0;
        if (options.MotionKeyFrames && now - window >= 250)
        {
            bool active = bytes > 100L * (now - window);
            if (moving && now - lastRefresh >= (active ? 1000 : 250))
            {
                (reports ??= []).Add(Packet(0x81ce0002, local, remote)); // RTCP PLI
                lastRefresh = now;
            }
            moving = active;
            window = now;
            bytes = 0;
        }
        return reports;
    }

    private static byte[] Packet(params uint[] words)
    {
        var buffer = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(i * 4), words[i]);
        return buffer;
    }
}
