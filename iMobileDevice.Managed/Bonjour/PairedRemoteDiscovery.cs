namespace iMobileDevice.Managed.Bonjour;

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

public sealed record PairedRemoteEndpoint([property: JsonPropertyName("address")] string Address,
    [property: JsonPropertyName("port")] ushort Port, [property: JsonPropertyName("identifier")] string Identifier)
{
    internal string? SavedUdid { get; init; }
}

public sealed partial class BonjourClient
{
    public async Task<IReadOnlyList<PairedRemoteEndpoint>> FindPairedRemoteDevicesAsync(TimeSpan? timeout = null,
        CancellationToken token = default)
    {
        var folder = RemotePairingRecords.DefaultFolder();
        if (!Directory.Exists(folder)) return [];
        var identities = new Dictionary<string, (byte[] Key, string? Udid)>();
        foreach (var file in Directory.EnumerateFiles(folder, "remote_*.plist"))
        {
            try
            {
                var plist = PlistSerializer.Parse(await File.ReadAllBytesAsync(file, token).ConfigureAwait(false));
                if (plist is PlistDictionary record && record.GetData("peer_alt_irk") is { Length: 16 } key)
                    identities[Path.GetFileNameWithoutExtension(file)["remote_".Length..]] = (key, record.GetString("peer_udid"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or
                System.Xml.XmlException or ArgumentException or OverflowException or NotSupportedException) { }
        }
        if (identities.Count == 0) return [];
        var records = await BrowseRemotePairingAsync(timeout, token).ConfigureAwait(false);
        var found = new HashSet<PairedRemoteEndpoint>();
        foreach (var record in records)
        {
            if (record.TxtRecords.GetValueOrDefault("identifier") is not string identifier ||
                record.TxtRecords.GetValueOrDefault("authTag") is not string encoded) continue;
            var tag = new byte[6];
            if (!Convert.TryFromBase64String(encoded, tag, out int len) || len != tag.Length) continue;
            byte[] name = Encoding.UTF8.GetBytes(identifier);
            string? deviceId = identities.FirstOrDefault(pair => MatchesAdvertisement(pair.Value.Key, name, tag)).Key;
            if (deviceId == null) continue;
            foreach (var ep in MappedEndpoints(record))
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
                probe.CancelAfter(timeout ?? DefaultTimeout);
                using var socket = new TcpClient(ep.Address.AddressFamily);
                try
                {
                    await socket.ConnectAsync(ep.Address, ep.Port, probe.Token).ConfigureAwait(false);
                    var info = await RemotePairingHandshake.ReadAsync(socket.GetStream(), probe.Token).ConfigureAwait(false);
                    if ((string?)info["peerDeviceInfo"]?["identifier"] == deviceId || (string?)info["peerDeviceInfo"]?["udid"] == deviceId)
                        found.Add(new(DisplayHost(ep), ep.Port, deviceId) { SavedUdid = identities[deviceId].Udid });
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                catch (Exception e) when (e is IOException or SocketException or InvalidDataException or JsonException or InvalidOperationException) { }
            }
        }
        return found.ToArray();
    }

    // The tag is the low 48 bits of SipHash-2-4 in network order.
    private static bool MatchesAdvertisement(byte[] key, ReadOnlySpan<byte> name, byte[] advertised) =>
        CryptographicOperations.FixedTimeEquals(AdvertisementTag(key, name), advertised);

    private static byte[] AdvertisementTag(ReadOnlySpan<byte> key, ReadOnlySpan<byte> name)
    {
        ulong k0 = BinaryPrimitives.ReadUInt64LittleEndian(key), k1 = BinaryPrimitives.ReadUInt64LittleEndian(key[8..]);
        ulong v0 = k0 ^ 0x736f6d6570736575UL, v1 = k1 ^ 0x646f72616e646f6dUL;
        ulong v2 = k0 ^ 0x6c7967656e657261UL, v3 = k1 ^ 0x7465646279746573UL;
        void Round()
        {
            v0 += v1; v1 = BitOperations.RotateLeft(v1, 13) ^ v0; v0 = BitOperations.RotateLeft(v0, 32);
            v2 += v3; v3 = BitOperations.RotateLeft(v3, 16) ^ v2;
            v0 += v3; v3 = BitOperations.RotateLeft(v3, 21) ^ v0;
            v2 += v1; v1 = BitOperations.RotateLeft(v1, 17) ^ v2; v2 = BitOperations.RotateLeft(v2, 32);
        }
        void Mix(ulong word) { v3 ^= word; Round(); Round(); v0 ^= word; }
        ulong tail = (ulong)name.Length << 56;
        while (name.Length >= 8) { Mix(BinaryPrimitives.ReadUInt64LittleEndian(name)); name = name[8..]; }
        for (int i = 0; i < name.Length; i++) tail |= (ulong)name[i] << (8 * i);
        Mix(tail);
        v2 ^= 0xff;
        for (int i = 0; i < 4; i++) Round();
        Span<byte> result = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(result, v0 ^ v1 ^ v2 ^ v3);
        return result[2..].ToArray();
    }
}
