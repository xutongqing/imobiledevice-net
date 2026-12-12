namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Runtime.CompilerServices;

public sealed partial class DvtClient
{
    /// <summary>Records raw kdebug buffers, excluding stackshots and control messages, until cancellation.</summary>
    public async Task SaveKernelTraceAsync(Stream destination, IEnumerable<int> classes, IEnumerable<int> subclasses,
        CancellationToken token = default)
    {
        await foreach (var data in ReadTraceBlocksAsync(classes, subclasses, true, token).ConfigureAwait(false))
        {
            await destination.WriteAsync(data, token).ConfigureAwait(false);
            await destination.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<byte[]> ReadTraceBlocksAsync(IEnumerable<int> classes, IEnumerable<int> subclasses, bool callstacks,
        [EnumeratorCancellation] CancellationToken token, bool stackshotOnly = false)
    {
        var filters = new HashSet<long>();
        foreach (int value in classes)
        {
            if ((uint)value > byte.MaxValue) throw new ArgumentOutOfRangeException(nameof(classes));
            filters.Add(((long)value << 24) | 0x00ff0000);
            if (value == 4) filters.UnionWith([0x03010000, 0x07ff0000]);
        }
        foreach (int value in subclasses)
        {
            if ((uint)value > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(subclasses));
            filters.Add((long)value << 16);
            if (value == 0x040c) filters.UnionWith([0x03010000, 0x07ff0000]);
        }
        if (filters.Count == 0) filters.Add(uint.MaxValue);
        var trigger = new Dictionary<string, object?> { ["kdf2"] = filters, ["tk"] = 3, ["uuid"] = Guid.NewGuid().ToString(),
            ["ta"] = new object[][] { [0], [2] } };
        if (callstacks)
        {
            trigger["csd"] = 128;
            trigger["ta"] = new object[][] { [3], [0], [2], [1, 1, 0] };
        }
        var config = new Dictionary<string, object?> { ["tc"] = new object[] { trigger }, ["rp"] = 100, ["bm"] = 0, ["ur"] = 100 };
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.coreprofilesessiontap", token).ConfigureAwait(false);
        int dropped = 0;
        var events = dtx.Subscribe(channel, _ => Interlocked.Exchange(ref dropped, 1), capacity: 32);
        try
        {
            await dtx.InvokeAsync(channel, "setConfig:", [DtxAuxArg.Archived(config)], false, token).ConfigureAwait(false);
            await dtx.InvokeAsync(channel, "start", expectsReply: false, cancellationToken: token).ConfigureAwait(false);
            await foreach (var message in events.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref dropped) != 0) throw new IOException("Trace output fell behind and a buffer was lost.");
                object? payload = message.Payload;
                if (payload is byte[] plist && plist.AsSpan().StartsWith("bplist"u8)) payload = NsKeyedArchiver.Unarchive(plist);
                if (payload is IDictionary<string, object?> status && status.TryGetValue("notice", out var notice)
                    && status.TryGetValue("status", out var code) && Convert.ToInt64(code) != 0) throw new IOException($"Instruments: {notice}");
                if (payload is not byte[] data || data.Length == 0) continue;
                if (data.Length < 4)
                {
                    if (!stackshotOnly) yield return data;
                    continue;
                }
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
                if (stackshotOnly && magic is 0x55aa0200 or 0x55aa0300 or 0x1000 or 0x1e00) throw new IOException("The device produced a kdebug trace before a stackshot.");
                if (stackshotOnly != (magic == 0x59a25807)) continue;
                yield return data;
            }
        }
        finally
        {
            dtx.Unsubscribe(channel);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await dtx.InvokeAsync(channel, "stop", expectsReply: false, cancellationToken: deadline.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
        }
    }
}
