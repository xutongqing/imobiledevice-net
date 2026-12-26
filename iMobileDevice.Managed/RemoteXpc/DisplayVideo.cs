namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;

/// <summary>Converts the device's RTP/HEVC access units to an Annex B video stream.</summary>
public static class DisplayVideo
{
    public static async Task WriteHevcAsync(CoreDeviceClient device, Stream output, long? displayId = null, CancellationToken token = default)
        => await WriteHevcAsync(device, output, displayId, Guid.NewGuid(), token).ConfigureAwait(false);

    internal static async Task WriteHevcAsync(CoreDeviceClient device, Stream output, long? displayId, Guid session, CancellationToken token, DisplayViewerOptions? viewer = null)
    {
        using var decoder = new Frames();
        await foreach (var packet in device.MirrorPacketsAsync(true, displayId, session, token, viewer).ConfigureAwait(false))
        {
            if (decoder.Accept(packet.Span) is not byte[] frame) continue;
            await output.WriteAsync(frame, token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
        }
    }

    // WebCodecs needs exactly one complete Annex B access unit per chunk.
    // The header contains length, 90 kHz RTP timestamp (both big endian), key flag.
    internal static async Task WriteBrowserAsync(CoreDeviceClient device, Stream output, long? displayId,
        Guid session, CancellationToken token, DisplayViewerOptions? viewer)
    {
        using var frames = new Frames();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        bool started = false;
        await foreach (var packet in device.MirrorPacketsAsync(true, displayId, session, deadline.Token, viewer).ConfigureAwait(false))
        {
            if (frames.Accept(packet.Span) is not byte[] data || (!started && !frames.LastKey)) continue;
            await WriteChunkAsync(output, data, frames.LastTimestamp, frames.LastKey, deadline.Token).ConfigureAwait(false);
            started = true;
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
        }
    }

    internal static async Task WriteChunkAsync(Stream output, ReadOnlyMemory<byte> data, uint timestamp, bool key, CancellationToken token)
    {
        if (data.Length is 0 or > 32 * 1024 * 1024) throw new InvalidDataException("Invalid HEVC access unit.");
        byte[] header = new byte[9];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), timestamp);
        header[8] = key ? (byte)1 : (byte)0;
        await output.WriteAsync(header, token).ConfigureAwait(false);
        await output.WriteAsync(data, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    internal sealed class Frames : IDisposable
    {
        private const int MaxFrame = 32 * 1024 * 1024;
        private static ReadOnlySpan<byte> StartCode => [0, 0, 0, 1];
        private static ReadOnlySpan<byte> Trailer => [4, 240, 10, 192, 0, 0, 3, 0, 0, 4, 236, 10, 176, 3];
        private readonly MemoryStream access = new(), fragment = new();
        private readonly byte[]?[] parameters = new byte[3][];
        internal uint LastTimestamp { get; private set; }
        internal bool LastKey { get; private set; }
        private ushort? lastSeq;
        private uint? timestamp, source;
        private bool corrupt, key, haveSlice, waitingForKey = true;

        public byte[]? Accept(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 12 || packet[0] >> 6 != 2 || (packet[1] & 127) is >= 64 and <= 95) return null;
            int header = 12 + (packet[0] & 15) * 4;
            if ((packet[0] & 16) != 0)
            {
                if (packet.Length < header + 4) return null;
                header += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(header + 2)..]) * 4;
            }
            int end = packet.Length - ((packet[0] & 32) == 0 ? 0 : packet[^1]);
            if (end < header + 2) return null;
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]), ts = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
            ushort seq = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
            if (source != ssrc) { Reset(); Array.Clear(parameters); waitingForKey = true; lastSeq = null; source = ssrc; }
            if (lastSeq.HasValue)
            {
                ushort gap = unchecked((ushort)(seq - lastSeq.Value));
                if (gap == 0 || gap >= 0x8000) return null;
                if (timestamp != ts && (access.Length != 0 || fragment.Length != 0)) { Reset(); waitingForKey = true; }
                if (gap != 1) { corrupt = true; waitingForKey = true; }
            }
            lastSeq = seq; timestamp = ts;
            if (!corrupt) ReadPayload(packet[header..end]);
            if ((packet[1] & 128) == 0) return null;
            byte[]? result = null;
            if (!corrupt && fragment.Length == 0 && haveSlice && (key || !waitingForKey))
            {
                if (key && parameters.All(p => p != null))
                {
                    using var complete = new MemoryStream();
                    foreach (var p in parameters) { complete.Write(StartCode); complete.Write(p!); }
                    access.WriteTo(complete);
                    result = complete.ToArray();
                    waitingForKey = false;
                }
                else if (!waitingForKey) result = access.ToArray();
            }
            if (corrupt || fragment.Length != 0) waitingForKey = true;
            if (result != null) { LastTimestamp = ts; LastKey = key; }
            Reset();
            return result;
        }

        private void Reset()
        {
            access.SetLength(0); fragment.SetLength(0);
            corrupt = key = haveSlice = false;
        }

        private void ReadPayload(ReadOnlySpan<byte> p)
        {
            int type = (p[0] >> 1) & 63;
            if (access.Length + fragment.Length + p.Length > MaxFrame) { corrupt = true; return; }
            if (type == 48)
            {
                p = p[2..];
                while (p.Length >= 2)
                {
                    int length = BinaryPrimitives.ReadUInt16BigEndian(p);
                    if (length < 2 || length > p.Length - 2) { corrupt = true; return; }
                    AddNal(p.Slice(2, length)); p = p[(2 + length)..];
                }
                if (!p.IsEmpty) corrupt = true;
            }
            else if (type == 49)
            {
                if (p.Length < 4) { corrupt = true; return; }
                if ((p[2] & 128) != 0)
                {
                    if (fragment.Length != 0) { corrupt = true; return; }
                    fragment.WriteByte((byte)((p[0] & 129) | ((p[2] & 63) << 1))); fragment.WriteByte(p[1]);
                }
                if (fragment.Length == 0) { corrupt = true; return; }
                fragment.Write(p[3..]);
                if ((p[2] & 64) != 0)
                {
                    AddNal(fragment.GetBuffer().AsSpan(0, (int)fragment.Length));
                    fragment.SetLength(0);
                }
            }
            else if (type < 48) AddNal(p);
        }

        private void AddNal(ReadOnlySpan<byte> nal)
        {
            if (nal.EndsWith(Trailer)) nal = nal[..^Trailer.Length];
            if (nal.Length < 2) { corrupt = true; return; }
            int type = (nal[0] >> 1) & 63;
            if (type is >= 32 and <= 34) { parameters[type - 32] = nal.ToArray(); return; }
            key |= type is 19 or 20 or 21;
            haveSlice |= type < 32;
            access.Write(StartCode); access.Write(nal);
        }

        public void Dispose() { access.Dispose(); fragment.Dispose(); }
    }
}
