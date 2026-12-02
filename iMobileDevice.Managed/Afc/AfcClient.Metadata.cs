namespace iMobileDevice.Managed.Afc;

using System.Buffers.Binary;
using System.Text;

public sealed partial class AfcClient
{
    public Task CreateSymbolicLinkAsync(string target, string link, CancellationToken cancellationToken = default) =>
        SendPathOperationAsync(AfcOperation.MakeLink, 2, [target, link], cancellationToken);

    public Task SetModifiedTimeAsync(string path, DateTimeOffset time, CancellationToken cancellationToken = default) =>
        SendPathOperationAsync(AfcOperation.SetModTime, checked((time.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) * 100), [path], cancellationToken);

    public Task TruncateAsync(string path, long size, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        return SendPathOperationAsync(AfcOperation.Truncate, size, [path], cancellationToken);
    }

    private async Task SendPathOperationAsync(AfcOperation operation, long value, string[] paths, CancellationToken token)
    {
        foreach (var path in paths)
            if (string.IsNullOrEmpty(path) || path.Contains('\0')) throw new ArgumentException("Invalid AFC path.");
        byte[] names = Encoding.UTF8.GetBytes(string.Join('\0', paths) + '\0');
        byte[] payload = new byte[8 + names.Length];
        BinaryPrimitives.WriteInt64LittleEndian(payload, value);
        names.CopyTo(payload, 8);
        var reply = await ExchangeAsync(operation, payload, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
        EnsureStatusOk(reply, operation.ToString());
    }

    public async Task<byte[]> GetFileHashAsync(string path, CancellationToken cancellationToken = default)
    {
        var reply = await ExchangeAsync(AfcOperation.GetFileHash, EncodeNullTerminated(path), ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        EnsureDataPacket(reply, "GetFileHash");
        return reply.GetCombinedPayload();
    }
}
