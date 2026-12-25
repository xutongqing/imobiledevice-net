namespace iMobileDevice.Managed.Dvt;

using System.Threading.Channels;

/// <summary>One DTX service subscription. The originating connection and other channels remain owned by the caller.</summary>
public sealed class DtxService : IAsyncDisposable
{
    private readonly DtxConnection connection;
    private readonly ChannelReader<DtxMessage> inbox;
    private bool ownsChannel;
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

    public static async Task<DtxService> OpenAsync(DvtClient client, string identifier, int capacity = 256, CancellationToken token = default)
    {
        return await OpenAsync(client.Connection, identifier, capacity, token).ConfigureAwait(false);
    }

    public static async Task<DtxService> OpenAsync(DtxConnection connection, string identifier, int capacity = 256, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        var channel = await connection.OpenChannelAsync(identifier, token).ConfigureAwait(false);
        try { return new DtxService(connection, channel, capacity) { ownsChannel = true }; }
        catch
        {
            await CloseAsync(connection, channel).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task CloseAsync(DtxConnection connection, uint channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await connection.CloseChannelAsync(channel, timeout.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Bind an interface containing DtxMethod-annotated asynchronous methods to this channel.</summary>
    public T CreateProxy<T>() where T : class => DtxMethodProxy.Bind<T>(this);

    public Task SendInvocationAsync(string selector, IReadOnlyList<DtxAuxArg>? arguments = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.InvokeAsync(ChannelCode, selector, arguments, false, token);
    }

    public Task<DtxMessage> InvokeAsync(string selector, IReadOnlyList<DtxAuxArg>? arguments = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.InvokeAsync(ChannelCode, selector, arguments, true, token);
    }

    public Task SendNotificationAsync(object payload, IReadOnlyList<DtxAuxArg>? arguments = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return connection.SendNotificationAsync(ChannelCode, payload, arguments, token);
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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        connection.Unsubscribe(ChannelCode);
        if (ownsChannel) await CloseAsync(connection, ChannelCode).ConfigureAwait(false);
    }
}
