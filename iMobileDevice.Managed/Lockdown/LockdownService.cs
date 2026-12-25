namespace iMobileDevice.Managed.Lockdown;

/// <summary>Owns one service stream. EOF, transport errors and local close complete Disconnected.
/// No background reader consumes protocol bytes. A peer close is observed on the next I/O.</summary>
public sealed class LockdownService : Stream
{
    private readonly Stream stream;
    private readonly TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int closed;

    internal LockdownService(string name, Stream stream)
    {
        ServiceName = name;
        this.stream = stream;
    }

    public string ServiceName { get; }
    public Task Disconnected => disconnected.Task;
    public Exception? DisconnectError { get; private set; }

    public static async Task<LockdownService> ConnectAsync(LockdownClient client, string serviceName,
        bool withEscrowBag = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var stream = await client.ConnectToServiceAsync(serviceName, withEscrowBag, cancellationToken).ConfigureAwait(false);
        return new(serviceName, stream);
    }

    private void Signal(Exception? error = null)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        DisconnectError = error;
        disconnected.TrySetResult();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            int count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0 && !buffer.IsEmpty) Signal();
            return count;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { Signal(ex); throw; }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try { await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { Signal(ex); throw; }
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        try { await stream.FlushAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { Signal(ex); throw; }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();
    public override void Flush() => FlushAsync(default).GetAwaiter().GetResult();
    public override bool CanRead => stream.CanRead;
    public override bool CanWrite => stream.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { stream.Dispose(); }
            finally { Signal(); }
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try { await stream.DisposeAsync().ConfigureAwait(false); }
        finally { Signal(); GC.SuppressFinalize(this); }
    }
}
