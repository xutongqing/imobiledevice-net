namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Lockdown;

public static class RemotePairingHandshake
{
    private const string ServiceName = "com.apple.dt.remotepairingdeviced.lockdown";

    public static async Task<JsonObject> ReadAsync(LockdownClient device, CancellationToken token = default)
    {
        await using var stream = await device.ConnectToServiceAsync(ServiceName, cancellationToken: token).ConfigureAwait(false);
        return await ReadAsync(stream, token).ConfigureAwait(false);
    }

    internal static async Task<JsonObject> ReadAsync(Stream stream, CancellationToken token)
    {
        var handshake = new { hostOptions = new { attemptPairVerify = true }, wireProtocolVersion = 19 };
        var request = new { request = new { _0 = new { handshake = new { _0 = handshake } } } };
        await WriteFrameAsync(stream, new { message = new { plain = new { _0 = request } }, originatedBy = "host", sequenceNumber = 0 }, token).ConfigureAwait(false);
        var reply = await ReadFrameAsync(stream, token).ConfigureAwait(false);
        return reply["message"]?["plain"]?["_0"]?["response"]?["_1"]?["handshake"]?["_0"] as JsonObject
            ?? throw new InvalidDataException("Device returned no RemotePairing handshake.");
    }

    internal static async Task WriteFrameAsync(Stream stream, object message, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = new byte[11];
        "RPPairing"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(9), checked((ushort)payload.Length));
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<JsonObject> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[11];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (!header.AsSpan(0, 9).SequenceEqual("RPPairing"u8)) throw new InvalidDataException("Invalid RemotePairing frame.");
        var reply = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(9))];
        await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        return JsonNode.Parse(reply) as JsonObject ?? throw new InvalidDataException("Invalid RemotePairing message.");
    }
}
