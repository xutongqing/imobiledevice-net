namespace iMobileDevice.Managed.Recovery;

using System.Security.Cryptography;
using iMobileDevice.Managed.Plist;

/// <summary>ASR validation and transfer for an existing restored filesystem data channel.</summary>
public static class AppleSoftwareRestore
{
    private const int ChunkSize = 128 * 1024;
    private static readonly byte[] End = "</plist>"u8.ToArray();

    private static async Task<PlistDictionary> ReadCommandAsync(Stream input, CancellationToken token)
    {
        using var message = new MemoryStream();
        var one = new byte[1];
        int matched = 0;
        while (message.Length < 1024 * 1024)
        {
            await input.ReadExactlyAsync(one, token).ConfigureAwait(false);
            if (message.Length == 0 && one[0] is 10 or 13) continue;
            message.WriteByte(one[0]);
            matched = one[0] == End[matched] ? matched + 1 : one[0] == End[0] ? 1 : 0;
            if (matched == End.Length) return PlistSerializer.ParseXml(message.ToArray()).AsDictionary();
        }
        throw new InvalidDataException("Invalid ASR message size.");
    }

    /// <summary>Caller supplies the ASR channel and seekable OS image. Neither stream is closed.</summary>
    public static async Task TransferAsync(Stream channel, Stream image, IProgress<long>? progress = null, CancellationToken token = default)
    {
        if (!image.CanSeek || !image.CanRead || image.Length <= 0) throw new ArgumentException("Expected a seekable OS image.", nameof(image));
        long length = image.Length;
        bool checksums = false, initiated = false;
        var buffer = new byte[ChunkSize];
        async Task CopyAsync(long offset, long size, bool payload)
        {
            if (offset < 0 || offset > length || size < 0 || size > length - offset) throw new InvalidDataException("Invalid ASR image range.");
            image.Position = offset;
            while (size > 0)
            {
                int count = (int)Math.Min(size, ChunkSize);
                var chunk = buffer.AsMemory(0, count);
                await image.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                await channel.WriteAsync(chunk, token).ConfigureAwait(false);
                // ASR specifies a SHA-1 checksum per payload chunk when negotiated.
                if (payload && checksums) await channel.WriteAsync(SHA1.HashData(chunk.Span), token).ConfigureAwait(false);
                size -= count;
                if (payload) progress?.Report(length - size);
            }
            await channel.FlushAsync(token).ConfigureAwait(false);
        }

        while (true)
        {
            var message = await ReadCommandAsync(channel, token).ConfigureAwait(false);
            switch (message.GetString("Command"))
            {
                case "Initiate":
                    initiated = true;
                    checksums = message.GetBoolean("Checksum Chunks") ?? checksums;
                    var response = new PlistDictionary
                    {
                        ["Version"] = 1, ["Stream ID"] = 1, ["FEC Slice Stride"] = 40,
                        ["Packet Payload Size"] = 1450, ["Packets Per FEC"] = 25,
                        ["Payload"] = new PlistDictionary { ["Port"] = 1, ["Size"] = length }
                    };
                    if (checksums) response["Checksum Chunk Size"] = ChunkSize;
                    await channel.WriteAsync(PlistSerializer.WriteXml(response), token).ConfigureAwait(false);
                    await channel.WriteAsync(new byte[] { 10 }, token).ConfigureAwait(false);
                    await channel.FlushAsync(token).ConfigureAwait(false);
                    break;
                case "OOBData" when initiated:
                    await CopyAsync(message.GetInt64("OOB Offset") ?? -1, message.GetInt64("OOB Length") ?? -1, false).ConfigureAwait(false);
                    break;
                case "Payload" when initiated:
                    await CopyAsync(0, length, true).ConfigureAwait(false);
                    return;
                default: throw new InvalidDataException("Unexpected ASR command or sequence.");
            }
        }
    }
}
