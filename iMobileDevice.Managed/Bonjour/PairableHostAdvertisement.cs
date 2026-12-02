namespace iMobileDevice.Managed.Bonjour;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

public sealed partial class BonjourClient
{
    /// <summary>Publishes a listening PIN-pairing host until cancellation and withdraws its DNS-SD records on exit.</summary>
    public static async Task AdvertisePairableHostAsync(Guid identifier, string name, string model, ReadOnlyMemory<byte> hostIrk,
        ushort port, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (hostIrk.Length != 16) throw new ArgumentException("Expected a 16-byte host IRK.", nameof(hostIrk));
        if (port == 0) throw new ArgumentOutOfRangeException(nameof(port));
        token.ThrowIfCancellationRequested();
        string id = identifier.ToString().ToUpperInvariant();
        var service = DnsWireName.Parse(BonjourServiceTypes.RemotePairingPairableHost);
        var instance = new DnsWireName([id, .. service.Labels]);
        var host = new DnsWireName([id, "local"]);
        var tag = Convert.ToBase64String(AdvertisementTag(hostIrk.Span, Encoding.UTF8.GetBytes(id)));
        string[] attributes = ["name=" + name, "identifier=" + id, "authTag=" + tag, "model=" + model, "flags=1", "ver=26", "minVer=17"];
        using var txt = new MemoryStream();
        foreach (string attribute in attributes)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(attribute);
            if (bytes.Length > 255) throw new ArgumentException("A DNS-SD TXT entry exceeds 255 bytes.");
            txt.WriteByte((byte)bytes.Length);
            txt.Write(bytes);
        }
        await using var transport = new UdpMdnsTransport();
        if (transport.LocalAddresses.Count == 0) throw new IOException("No local address is available to advertise the pairing listener.");
        var txtRecord = txt.ToArray();
        var announcement = PairingAnnouncement(service, instance, host, port, txtRecord, transport.LocalAddresses, 120);
        var goodbye = PairingAnnouncement(service, instance, host, port, txtRecord, transport.LocalAddresses, 0);
        bool Matches(DnsQuestion question) =>
            (question.Name.Equals(service) && question.Type is DnsRecordType.PTR or DnsRecordType.ANY) ||
            (question.Name.Equals(instance) && question.Type is DnsRecordType.SRV or DnsRecordType.TXT or DnsRecordType.ANY) ||
            (question.Name.Equals(host) && question.Type is DnsRecordType.A or DnsRecordType.AAAA or DnsRecordType.ANY);
        try
        {
            await transport.SendQueryAsync(announcement, token).ConfigureAwait(false);
            if (transport.SuccessfulSends == 0) throw new IOException("Could not advertise the pairing listener on any multicast interface.");
            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            await transport.SendQueryAsync(announcement, token).ConfigureAwait(false);
            long last = Stopwatch.GetTimestamp();
            while (await transport.ReceiveAsync(token).ConfigureAwait(false) is { } packet)
            {
                if (Stopwatch.GetElapsedTime(last).TotalMilliseconds < 250 || packet.Payload.Length is < 12 or > 9000 ||
                    (packet.Payload.Span[2] & 0x80) != 0 || !DnsWireCodec.TryDecodeMessage(packet.Payload.Span, out var query) ||
                    !query.Questions.Any(Matches)) continue;
                await transport.SendQueryAsync(announcement, token).ConfigureAwait(false);
                last = Stopwatch.GetTimestamp();
            }
            token.ThrowIfCancellationRequested();
            throw new IOException("Multicast discovery stopped while advertising the pairing listener.");
        }
        finally
        {
            using var end = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await transport.SendQueryAsync(goodbye, end.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (end.IsCancellationRequested) { }
        }
    }

    private static byte[] PairingAnnouncement(DnsWireName service, DnsWireName instance, DnsWireName host, ushort port,
        byte[] txt, IReadOnlyCollection<IPAddress> addresses, uint ttl)
    {
        using var packet = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        header.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], 0x8400);
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], 3);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..], checked((ushort)addresses.Count));
        packet.Write(header);
        void Record(DnsWireName owner, DnsRecordType type, byte[] data)
        {
            packet.Write(DnsWireCodec.EncodeName(owner));
            Span<byte> fields = stackalloc byte[10];
            BinaryPrimitives.WriteUInt16BigEndian(fields, (ushort)type);
            BinaryPrimitives.WriteUInt16BigEndian(fields[2..], type == DnsRecordType.PTR ? (ushort)1 : (ushort)0x8001);
            BinaryPrimitives.WriteUInt32BigEndian(fields[4..], ttl);
            BinaryPrimitives.WriteUInt16BigEndian(fields[8..], checked((ushort)data.Length));
            packet.Write(fields);
            packet.Write(data);
        }
        byte[] srv = [0, 0, 0, 0, (byte)(port >> 8), (byte)port, .. DnsWireCodec.EncodeName(host)];
        Record(service, DnsRecordType.PTR, DnsWireCodec.EncodeName(instance));
        Record(instance, DnsRecordType.SRV, srv);
        Record(instance, DnsRecordType.TXT, txt);
        foreach (var address in addresses)
            Record(host, address.AddressFamily == AddressFamily.InterNetwork ? DnsRecordType.A : DnsRecordType.AAAA, address.GetAddressBytes());
        return packet.ToArray();
    }
}
