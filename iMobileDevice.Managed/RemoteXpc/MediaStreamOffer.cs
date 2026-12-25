namespace iMobileDevice.Managed.RemoteXpc;

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Plist;

/// <summary>Negotiation options for the display service. Settings are offers, the device chooses the actual encoding.</summary>
public sealed record DisplayStreamOptions(bool AllowRtcpFeedback = false, bool LongTermReferencePictures = false,
    bool ForwardErrorCorrection = true, int TilesPerFrame = 1, string HevcFeatures = "FLS;SW:1;", string AvcFeatures = "FLS;SW:1;");

internal static class MediaStreamOffer
{
    private sealed class Message : MemoryStream
    {
        private void Varint(ulong n, int minBytes = 1)
        {
            do
            {
                var low = (byte)(n & 127);
                n >>= 7;
                minBytes--;
                WriteByte(n != 0 || minBytes > 0 ? (byte)(low | 128) : low);
            } while (n != 0 || minBytes > 0);
        }
        public void Number(int field, ulong value, int width = 1)
        {
            Varint((ulong)field << 3);
            Varint(value, width);
        }
        public void Bytes(int field, byte[] data)
        {
            Varint(((ulong)field << 3) | 2);
            Varint((ulong)data.Length);
            Write(data);
        }
        public void Text(int field, string text) => Bytes(field, Encoding.UTF8.GetBytes(text));
    }

    private static byte[] Codec(int payloadType, int count, ulong profile, string features)
    {
        var bank = new Message();
        bank.Number(1, (ulong)payloadType);
        for (int i = 0; i < count; i++)
        {
            var size = new Message();
            size.Number(1, 1);
            size.Number(2, (ulong)(i % 2 + 1));
            size.Number(3, 50115);
            size.Number(4, 0);
            bank.Bytes(2, size.ToArray());
        }
        bank.Text(3, features);
        bank.Number(4, profile);
        return bank.ToArray();
    }

    public static byte[] Build(bool video, DisplayStreamOptions? options = null)
    {
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.TilesPerFrame);
        ArgumentNullException.ThrowIfNull(options.HevcFeatures);
        ArgumentNullException.ThrowIfNull(options.AvcFeatures);
        var settings = new Message();
        settings.Number(1, BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)), 5);
        settings.Number(2, video && options.AllowRtcpFeedback ? 1UL : 0UL);
        if (video)
        {
            settings.Bytes(3, Codec(123, 4, 1, options.HevcFeatures));
            settings.Bytes(3, Codec(100, 2, 14, options.AvcFeatures));
            if (options.TilesPerFrame != 1) settings.Number(6, (ulong)options.TilesPerFrame);
            settings.Number(7, options.LongTermReferencePictures ? 1UL : 0UL);
            settings.Number(8, 63);
            if (options.ForwardErrorCorrection) settings.Number(10, 1);
            settings.Number(12, 1);
        }
        else
        {
            settings.Number(3, 0);
            settings.Number(4, 24191);
            settings.Number(5, 0);
            settings.Number(6, 0);
        }

        var media = new Message();
        media.Number(1, 1);
        media.Number(2, 1);
        media.Bytes(video ? 5 : 3, settings.ToArray());
        media.Text(6, "Viceroy 1.7.0");
        media.Number(8, 0);
        (uint Kind, uint Rate, uint Limit)[] tiers = [(4074,0,16384), (0,75000000,524288), (0,40000000,12288), (16,4100,0),
            (0,20000000,98304), (4,6500,0), (0,6000000,131072), (0,100000000,1048576), (0,60000000,262144), (1,299,0)];
        foreach (int i in video ? Enumerable.Range(0, tiers.Length) : new[] { 0,9,8,5,4,7,2,6,3,1 })
        {
            var tier = new Message();
            tier.Number(1, tiers[i].Kind);
            tier.Number(2, tiers[i].Rate);
            if (tiers[i].Limit != 0) tier.Number(3, tiers[i].Limit);
            media.Bytes(9, tier.ToArray());
        }
        media.Number(13, video ? 17137042128614416384UL : 17137179377605574656UL);
        media.Number(14, 2);
        media.Number(16, 0);
        media.Number(18, 1);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, true)) zlib.Write(media.ToArray());

        var endpoint = new Message();
        endpoint.Number(1, 0);
        endpoint.Number(2, 1);
        endpoint.Text(3, video ? "Mac15,9" : "Mac16,11");
        endpoint.Text(4, "2205.3.1");
        endpoint.Text(5, "25F80");
        return PlistSerializer.Serialize(new PlistDictionary {
            ["avcMediaStreamNegotiatorMediaBlob"] = compressed.ToArray(), ["avcMediaStreamNegotiatorMode"] = video ? 5 : 6,
            ["avcMediaStreamOptionCallID"] = Guid.NewGuid().ToString().ToUpperInvariant(), ["avcMediaStreamOptionRemoteEndpointInfo"] = endpoint.ToArray()
        }, PlistFormat.Binary);
    }
}
