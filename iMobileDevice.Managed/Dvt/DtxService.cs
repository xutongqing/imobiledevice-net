namespace iMobileDevice.Managed.Dvt;

using System.Threading.Channels;

/// <summary>One DTX service subscription. The originating connection and other channels remain owned by the caller.</summary>
public sealed class DtxService : IAsyncDisposable
{
    private readonly DtxConnection connection;
    private readonly ChannelReader<DtxMessage> inbox;
    private int closed;
    public uint ChannelCode { get; }
    public Task Completion => inbox.Completion;

    public DtxService(DtxConnection connection, uint channelCode, int capacity = 256, Action<DtxMessage>? dropped = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentOutOfRangeException.ThrowIfZero(channelCode);
        this.connection = connection;
        ChannelCode = channelCode;
        inbox = connection.Subscribe(channelCode, dropped, capacity);
    }

    public static async Task<DtxService> OpenAsync(DvtClient client, string identifier, int capacity = 256, CancellationToken token = default) =>
        new(client.Connection, await client.OpenChannelAsync(identifier, token).ConfigureAwait(false), capacity);

    public Task<DtxMessage> InvokeAsync(string selector, IReadOnlyList<DtxAuxArg>? arguments = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.InvokeAsync(ChannelCode, selector, arguments, true, token);
    }

    public Task SendNotificationAsync(string selector, IReadOnlyList<DtxAuxArg>? arguments = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.InvokeAsync(ChannelCode, selector, arguments, false, token);
    }

    public Task SendDataAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.SendDataAsync(ChannelCode, [], data.ToArray(), token);
    }

    public Task SendKeyedMessageAsync(IReadOnlyDictionary<string, object> values, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.SendKeyedDataAsync(ChannelCode, values, token);
    }

    /// <summary>Consume messages from a single reader. The oldest queued event is dropped if capacity is exceeded.</summary>
    public IAsyncEnumerable<DtxMessage> Messages(CancellationToken token = default) => inbox.ReadAllAsync(token);

    public async Task DispatchAsync(Func<DtxMessage, CancellationToken, Task> handler, CancellationToken token = default)
    {
        await foreach (var message in Messages(token).ConfigureAwait(false))
            await handler(message, token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0) connection.Unsubscribe(ChannelCode);
        return ValueTask.CompletedTask;
    }
}
