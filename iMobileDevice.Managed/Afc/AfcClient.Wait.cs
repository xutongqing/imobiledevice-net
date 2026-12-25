namespace iMobileDevice.Managed.Afc;

public sealed partial class AfcClient
{
    private readonly TaskCompletionSource terminated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<AfcPacket>? pendingRead;

    public async Task WaitExistsAsync(string path, TimeSpan? pollInterval = null, CancellationToken cancellationToken = default)
    {
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        while (!await ExistsAsync(path, cancellationToken).ConfigureAwait(false))
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Observe idle disconnects. Cancelling a waiter never cancels a shared packet read.</summary>
    public async Task WaitTerminatedAsync(CancellationToken cancellationToken = default)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsClosed && pendingRead == null) StartIdleRead();
        }
        finally { ioLock.Release(); }
        await terminated.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Only called while holding ioLock. The next exchange consumes this exact read.
    private void StartIdleRead()
    {
        pendingRead = ReadPacketAsync(CancellationToken.None);
        _ = ObserveAsync(pendingRead);
        async Task ObserveAsync(Task<AfcPacket> read)
        {
            try { await read.ConfigureAwait(false); }
            catch { terminated.TrySetResult(); }
        }
    }
}
