namespace iMobileDevice.Managed.Services;

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using iMobileDevice.Managed.Plist;

public sealed record DeviceNetworkPacket(uint ProcessId, string Process, uint EffectiveProcessId, string EffectiveProcess,
    uint ServiceClass, string Interface, ushort Unit, byte InterfaceType, uint ProtocolFamily, uint Seconds, uint Microseconds, byte[] Frame);

public static class DeviceTrafficCapture
{
    public const string NetworkService = "com.apple.pcapd";
    public const string BluetoothService = "com.apple.bluetooth.BTPacketLogger";

    public static async IAsyncEnumerable<DeviceNetworkPacket> WatchNetworkAsync(Stream service, int count = -1,
        string? process = null, string? networkInterface = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        var wire = new PlistServiceWire(service);
        for (int seen = 0; seen != count;)
        {
            var reply = await wire.ReceiveAsync(token).ConfigureAwait(false);
            if (reply is not PlistData raw) throw new InvalidDataException("pcapd returned an unexpected plist.");
            if (raw.Value.Length == 0) yield break;
            var packet = ParseNetworkPacket(raw.Value);
            if (process != null && process != packet.ProcessId.ToString(CultureInfo.InvariantCulture) && process != packet.Process) continue;
            if (networkInterface != null && networkInterface != packet.Interface && networkInterface != packet.Interface + packet.Unit) continue;
            seen++;
            yield return packet;
        }
    }

    public static DeviceNetworkPacket ParseNetworkPacket(ReadOnlySpan<byte> data)
    {
        // The two fixed-size command names are each 17 bytes. Only the PID fields use little-endian encoding.
        const int fixedHeader = 95;
        if (data.Length < fixedHeader) throw new InvalidDataException("Truncated pcapd header.");
        uint offset = BinaryPrimitives.ReadUInt32BigEndian(data);
        uint size = BinaryPrimitives.ReadUInt32BigEndian(data[5..]);
        if (offset < fixedHeader || offset > data.Length || size > data.Length - offset) throw new InvalidDataException("Invalid pcapd frame bounds.");
        string deviceInterface = ReadText(data.Slice(25, 16));
        ReadOnlySpan<byte> payload = data.Slice((int)offset, (int)size);
        uint prefix = BinaryPrimitives.ReadUInt32BigEndian(data[17..]);
        byte[] frame;
        if (prefix == 0 || deviceInterface == "pdp_ip")
        {
            if (prefix != 0) payload = payload[Math.Min(payload.Length, 4)..];
            frame = new byte[14 + payload.Length];
            for (int i = 0; i < 12; i += 2) { frame[i] = 0xbe; frame[i + 1] = 0xef; }
            frame[12] = 8;
            payload.CopyTo(frame.AsSpan(14));
        }
        else frame = payload.ToArray();
        return new(BinaryPrimitives.ReadUInt32LittleEndian(data[41..]), ReadText(data.Slice(45, 17)), BinaryPrimitives.ReadUInt32LittleEndian(data[66..]),
            ReadText(data.Slice(70, 17)), BinaryPrimitives.ReadUInt32BigEndian(data[62..]), deviceInterface, BinaryPrimitives.ReadUInt16BigEndian(data[10..]),
            data[9], BinaryPrimitives.ReadUInt32BigEndian(data[13..]), BinaryPrimitives.ReadUInt32BigEndian(data[87..]),
            BinaryPrimitives.ReadUInt32BigEndian(data[91..]), frame);
    }

    private static string ReadText(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    public static async IAsyncEnumerable<byte[]> WatchBluetoothAsync(Stream service, int count = -1,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var header = new byte[2];
        for (int seen = 0; seen != count;)
        {
            await service.ReadExactlyAsync(header, token).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadUInt16LittleEndian(header);
            if (size == 0) continue;
            var packet = new byte[size];
            await service.ReadExactlyAsync(packet, token).ConfigureAwait(false);
            seen++;
            yield return packet;
        }
    }

    public static async Task WriteNetworkAsync(Stream destination, string productVersion, IAsyncEnumerable<DeviceNetworkPacket> packets,
        CancellationToken token = default)
    {
        await PcapngHeadersAsync(destination, 1, "iOS Packet Capture", productVersion, token).ConfigureAwait(false);
        await foreach (var p in packets.WithCancellation(token).ConfigureAwait(false))
        {
            var timestamp = p.Seconds != 0 ? (long)p.Seconds * 1000000 + p.Microseconds : (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;
            await WritePacketAsync(destination, timestamp, p.Frame, $"PID: {p.ProcessId}, ProcName: {p.Process}, EPID: {p.EffectiveProcessId}, EProcName: {p.EffectiveProcess}, SVC: {p.ServiceClass}", token).ConfigureAwait(false);
        }
    }

    public static async Task WriteBluetoothAsync(Stream destination, IAsyncEnumerable<byte[]> records, bool pcapng = false,
        string productVersion = "", long utcOffsetSeconds = 0, CancellationToken token = default)
    {
        if (pcapng) await PcapngHeadersAsync(destination, 201, "Bluetooth HCI", productVersion, token).ConfigureAwait(false);
        await foreach (var record in records.WithCancellation(token).ConfigureAwait(false))
        {
            if (pcapng)
            {
                if (record.Length < 13) continue;
                int hci = record[12] switch { 0 => 1, 1 => 4, 2 or 3 => 2, 8 or 9 => 3, _ => 0 };
                if (hci == 0) continue;
                var frame = new byte[record.Length - 8];
                frame[3] = (byte)(record[12] is 1 or 3 or 9 ? 1 : 0);
                frame[4] = (byte)hci;
                record.AsSpan(13).CopyTo(frame.AsSpan(5));
                var time = (BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(4)) - utcOffsetSeconds) * 1000000 +
                    BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(8));
                await WritePacketAsync(destination, time, frame, null, token).ConfigureAwait(false);
            }
            else await destination.WriteAsync(record, token).ConfigureAwait(false);
            await destination.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task PcapngHeadersAsync(Stream target, ushort linkType, string description, string version, CancellationToken token)
    {
        await BlockAsync(target, 0x0a0d0d0a, w => {
            w.Write(0x1a2b3c4d); w.Write((ushort)1); w.Write((ushort)0); w.Write(-1L);
            Option(w, 2, "artificial"); Option(w, 3, "iOS"); Option(w, 4, "iMobileDevice.Managed"); w.Write(0);
        }, token).ConfigureAwait(false);
        await BlockAsync(target, 1, w => {
            w.Write(linkType); w.Write((ushort)0); w.Write(0); Option(w, 3, description); Option(w, 12, "iOS " + version); w.Write(0);
        }, token).ConfigureAwait(false);
    }

    private static Task WritePacketAsync(Stream target, long timestamp, byte[] frame, string? comment, CancellationToken token) =>
        BlockAsync(target, 6, w => {
            w.Write(0); w.Write((uint)((ulong)timestamp >> 32)); w.Write((uint)timestamp);
            w.Write(frame.Length); w.Write(frame.Length); w.Write(frame); Pad(w, frame.Length);
            if (comment != null) { Option(w, 1, comment); w.Write(0); }
        }, token);

    private static async Task BlockAsync(Stream target, uint type, Action<BinaryWriter> write, CancellationToken token)
    {
        using var storage = new MemoryStream();
        using var writer = new BinaryWriter(storage, Encoding.UTF8, true);
        writer.Write(type); writer.Write(0);
        write(writer);
        int length = checked((int)storage.Length + 4);
        writer.Write(length);
        storage.Position = 4;
        writer.Write(length);
        await target.WriteAsync(storage.GetBuffer().AsMemory(0, length), token).ConfigureAwait(false);
    }

    private static void Option(BinaryWriter w, ushort code, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write(code); w.Write(checked((ushort)bytes.Length)); w.Write(bytes); Pad(w, bytes.Length);
    }

    private static void Pad(BinaryWriter w, int length)
    {
        for (int n = 0; n < ((-length) & 3); n++) w.Write((byte)0);
    }
}
