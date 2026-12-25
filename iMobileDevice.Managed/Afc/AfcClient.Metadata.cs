namespace iMobileDevice.Managed.Afc;

using System.Buffers.Binary;
using System.Text;

/// <summary>Non-blocking AFC file locks. An unavailable lock fails with WouldBlock.</summary>
public enum AfcFileLock : ulong { Shared = 5, Exclusive = 6, Unlock = 12 }

public sealed partial class AfcClient
{
    public Task CreateHardLinkAsync(string target, string link, CancellationToken cancellationToken = default) =>
        SendPathOperationAsync(AfcOperation.MakeLink, 1, [target, link], cancellationToken);

    public Task TruncateAsync(ulong handle, long size, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        return SetHandleAsync(AfcOperation.FileRefSetFileSize, handle, (ulong)size, cancellationToken);
    }

    public Task LockFileAsync(ulong handle, AfcFileLock operation, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(operation)) throw new ArgumentOutOfRangeException(nameof(operation));
        return SetHandleAsync(AfcOperation.FileRefLock, handle, (ulong)operation, cancellationToken);
    }

    private async Task SetHandleAsync(AfcOperation operation, ulong handle, ulong value, CancellationToken token)
    {
        byte[] payload = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, handle);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), value);
        var reply = await ExchangeAsync(operation, payload, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
        EnsureStatusOk(reply, operation.ToString());
    }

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
