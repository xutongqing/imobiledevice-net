namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Runtime.CompilerServices;

/// <summary>
/// Pure managed cleartext HTTP/2 (h2c) transport for Apple RemoteXPC channels (Root Stream 1 &amp; Reply Stream 3),
/// with per-message-ID RPC reply routing and RFC 9113 outbound flow-control window tracking.
/// </summary>
public sealed class RemoteXpcConnection : IAsyncDisposable
{
    public const uint RootStreamId = 1;
    public const uint ReplyStreamId = 3;

    private const byte FrameData = 0x0;
    private const byte FrameHeaders = 0x1;
    private const byte FrameRstStream = 0x3;
    private const byte FrameSettings = 0x4;
    private const byte FramePing = 0x6;
    private const byte FrameGoAway = 0x7;
    private const byte FrameWindowUpdate = 0x8;

    private const byte FlagAck = 0x1;
    private const byte FlagEndHeaders = 0x4;
    private const int DefaultHttp2Window = 65535;

    private static ReadOnlySpan<byte> Http2Preface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

    private readonly Stream stream;
    private readonly Action<string>? trace;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, SemaphoreSlim> messageWriters = new();
    private sealed class FileReceiver
    {
        public readonly Channel<byte[]> Chunks = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        public long Buffered;
        public bool Started;
    }

    // Only the frame reader accesses preambles. They may precede the RPC announcing the file.
    private readonly HashSet<uint> preambles = [];
    private readonly ConcurrentDictionary<uint, FileReceiver> fileReceivers = new();
    private readonly ConcurrentDictionary<uint, byte> activeUploads = new();
    private long lastUploadStream = ReplyStreamId;
    private readonly ConcurrentDictionary<uint, MemoryStream> streamBuffers = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<XpcMessage>> pendingReplies = new();
    private readonly Channel<XpcMessage> rootInbox = Channel.CreateUnbounded<XpcMessage>();
    private readonly Channel<XpcMessage> replyInbox = Channel.CreateUnbounded<XpcMessage>();
    private readonly CancellationTokenSource readerCts = new();
    private readonly Task readerTask;

    private readonly object windowLock = new();
    private readonly Dictionary<uint, long> streamSendWindows = new();
    private long connSendWindow = DefaultHttp2Window;
    private int peerInitialWindowSize = DefaultHttp2Window;
    private TaskCompletionSource windowAvailableTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly bool orderedInbox;
    // ID zero is reserved for setup. Client requests are odd, daemon requests are even.
    private long lastMessageId = -1;
    private ulong AllocateId() => unchecked((ulong)Interlocked.Add(ref lastMessageId, 2));
    private int disposed;

    private RemoteXpcConnection(Stream stream, Action<string>? trace, bool orderedInbox)
    {
        this.stream = stream;
        this.orderedInbox = orderedInbox;
        this.trace = trace;
        streamSendWindows[RootStreamId] = DefaultHttp2Window;
        streamSendWindows[ReplyStreamId] = DefaultHttp2Window;
        readerTask = Task.Run(() => ReadLoopAsync(readerCts.Token));
    }

    public static Task<RemoteXpcConnection> ConnectAsync(Stream stream, CancellationToken cancellationToken = default, Action<string>? trace = null) =>
        OpenAsync(stream, false, cancellationToken, trace);

    internal static async Task<RemoteXpcConnection> OpenAsync(Stream stream, bool orderedInbox, CancellationToken cancellationToken, Action<string>? trace = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var conn = new RemoteXpcConnection(stream, trace, orderedInbox);
        try
        {
            await conn.PerformHandshakeAsync(cancellationToken).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task PerformHandshakeAsync(CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 1. HTTP/2 connection preface
            await stream.WriteAsync(Http2Preface.ToArray(), cancellationToken).ConfigureAwait(false);

            // 2. Client SETTINGS: MAX_CONCURRENT_STREAMS (3) = 100, INITIAL_WINDOW_SIZE (4) = 1048576
            byte[] settings = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(settings.AsSpan(0, 2), 3);
            BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(2, 4), 100);
            BinaryPrimitives.WriteUInt16BigEndian(settings.AsSpan(6, 2), 4);
            BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(8, 4), 1048576);
            await WriteFrameLockedAsync(FrameSettings, 0, 0, settings, cancellationToken).ConfigureAwait(false);

            // 3. Connection WINDOW_UPDATE (+983041 -> 1 MiB window)
            byte[] winUp = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(winUp, 983041);
            await WriteFrameLockedAsync(FrameWindowUpdate, 0, 0, winUp, cancellationToken).ConfigureAwait(false);

            // 4. Open Root channel (Stream 1): empty dict (0x00000001) + init stream marker (0x00000201)
            await WriteFrameLockedAsync(FrameHeaders, FlagEndHeaders, RootStreamId, Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
            byte[] rootInit = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet, 0, new Dictionary<string, object?>());
            await WriteFrameLockedAsync(FrameData, 0, RootStreamId, rootInit, cancellationToken).ConfigureAwait(false);
            byte[] rootInitMarker = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.InitStreamData, 0, null);
            await WriteFrameLockedAsync(FrameData, 0, RootStreamId, rootInitMarker, cancellationToken).ConfigureAwait(false);

            // 5. Open Reply channel (Stream 3): init handshake (0x00400001) with empty body
            await WriteFrameLockedAsync(FrameHeaders, FlagEndHeaders, ReplyStreamId, Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
            byte[] replyInit = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.InitHandshake, 0, null);
            await WriteFrameLockedAsync(FrameData, 0, ReplyStreamId, replyInit, cancellationToken).ConfigureAwait(false);

            ConsumeSendWindow(RootStreamId, rootInit.Length + rootInitMarker.Length);
            ConsumeSendWindow(ReplyStreamId, replyInit.Length);

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task<ulong> SendAsync(IDictionary<string, object?> body, bool expectingReply = true, uint streamId = RootStreamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ulong msgId = AllocateId();
        XpcWrapperFlags flags = XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.DataFlag;
        if (expectingReply)
        {
            flags |= XpcWrapperFlags.WantingReply;
        }

        byte[] payload = XpcSerializer.SerializeWrapper(flags, msgId, body);
        await SendDataWithFlowControlAsync(streamId, payload, cancellationToken).ConfigureAwait(false);
        return msgId;
    }

    public ValueTask<XpcMessage> ReceiveRootMessageAsync(CancellationToken cancellationToken = default) =>
        rootInbox.Reader.ReadAsync(cancellationToken);

    public ValueTask<XpcMessage> ReceiveReplyMessageAsync(CancellationToken cancellationToken = default) =>
        replyInbox.Reader.ReadAsync(cancellationToken);

    internal async Task<Dictionary<string, object?>> ReadServiceMessageAsync(CancellationToken token)
    {
        while (true)
        {
            var message = await ReceiveRootMessageAsync(token).ConfigureAwait(false);
            if (message.Body is not Dictionary<string, object?> body) throw new InvalidDataException("Expected an XPC dictionary.");
            if (body.Count != 0) return body;
        }
    }

    public async Task<XpcMessage> SendAndReceiveAsync(IDictionary<string, object?> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ulong msgId = AllocateId();
        var tcs = new TaskCompletionSource<XpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingReplies[msgId] = tcs;

        try
        {
            XpcWrapperFlags flags = XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.DataFlag | XpcWrapperFlags.WantingReply;
            byte[] payload = XpcSerializer.SerializeWrapper(flags, msgId, request);
            await SendDataWithFlowControlAsync(RootStreamId, payload, cancellationToken).ConfigureAwait(false);

            using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            pendingReplies.TryRemove(msgId, out _);
        }
    }

    private async Task SendDataWithFlowControlAsync(uint streamId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        const int maxFramePayload = 16384;
        var messageWriter = messageWriters.GetOrAdd(streamId, static _ => new SemaphoreSlim(1, 1));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readerCts.Token);
        var token = lifetime.Token;
        await messageWriter.WaitAsync(token).ConfigureAwait(false);
        bool started = false;
        try
        {
            for (int offset = 0; offset < payload.Length;)
            {
                int count = await WaitForSendWindowAsync(streamId, Math.Min(maxFramePayload, payload.Length - offset), token).ConfigureAwait(false);
                try
                {
                    await writeLock.WaitAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    // No frame took ownership of this reservation.
                    CreditSendWindow(0, (uint)count);
                    CreditSendWindow(streamId, (uint)count);
                    throw;
                }

                try
                {
                    started = true;
                    await WriteFrameLockedAsync(FrameData, 0, streamId, payload.Slice(offset, count), token).ConfigureAwait(false);
                    offset += count;
                    if (offset == payload.Length)
                    {
                        await stream.FlushAsync(token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    writeLock.Release();
                }
            }
        }
        catch when (started)
        {
            // A following wrapper cannot start in the middle of an abandoned one.
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            messageWriter.Release();
        }
    }

    private async Task<int> WaitForSendWindowAsync(uint streamId, int desiredBytes, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task waitTask;
            lock (windowLock)
            {
                if (!streamSendWindows.TryGetValue(streamId, out long streamWin))
                {
                    streamWin = peerInitialWindowSize;
                    streamSendWindows[streamId] = streamWin;
                }

                long avail = Math.Min(connSendWindow, streamWin);
                if (avail > 0)
                {
                    int grant = (int)Math.Min(desiredBytes, avail);
                    connSendWindow -= grant;
                    streamSendWindows[streamId] = streamWin - grant;
                    return grant;
                }

                waitTask = windowAvailableTcs.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ConsumeSendWindow(uint streamId, int bytes)
    {
        lock (windowLock)
        {
            connSendWindow -= bytes;
            long current = streamSendWindows.TryGetValue(streamId, out long w) ? w : peerInitialWindowSize;
            streamSendWindows[streamId] = current - bytes;
        }
    }

    private void CreditSendWindow(uint streamId, uint increment)
    {
        lock (windowLock)
        {
            if (streamId == 0)
            {
                connSendWindow += increment;
            }
            else
            {
                long current = streamSendWindows.TryGetValue(streamId, out long w) ? w : peerInitialWindowSize;
                streamSendWindows[streamId] = current + increment;
            }

            var prev = windowAvailableTcs;
            windowAvailableTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult();
        }
    }

    private void ApplyPeerSettings(ReadOnlySpan<byte> payload)
    {
        for (int i = 0; i + 6 <= payload.Length; i += 6)
        {
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(i, 2));
            uint val = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(i + 2, 4));
            if (id == 4 && val <= int.MaxValue) // SETTINGS_INITIAL_WINDOW_SIZE
            {
                lock (windowLock)
                {
                    long delta = (long)val - peerInitialWindowSize;
                    peerInitialWindowSize = (int)val;
                    foreach (uint sid in streamSendWindows.Keys.ToList())
                    {
                        streamSendWindows[sid] += delta;
                    }

                    var prev = windowAvailableTcs;
                    windowAvailableTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    prev.TrySetResult();
                }
            }
        }
    }

    private async Task WriteFrameLockedAsync(byte type, byte flags, uint streamId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        byte[] header = new byte[9];
        int len = payload.Length;
        header[0] = (byte)((len >> 16) & 0xFF);
        header[1] = (byte)((len >> 8) & 0xFF);
        header[2] = (byte)(len & 0xFF);
        header[3] = type;
        header[4] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5, 4), streamId & 0x7FFFFFFFu);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[9];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                int len = (header[0] << 16) | (header[1] << 8) | header[2];
                byte type = header[3];
                byte flags = header[4];
                uint streamId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4)) & 0x7FFFFFFFu;

                byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                if (len > 0)
                {
                    await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
                }

                trace?.Invoke($"H2 RX type={type} flags=0x{flags:X2} stream={streamId} len={len}");

                switch (type)
                {
                    case FrameSettings:
                        if ((flags & FlagAck) == 0)
                        {
                            ApplyPeerSettings(payload);
                            await SendControlFrameAsync(FrameSettings, FlagAck, 0, Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
                        }
                        break;

                    case FramePing:
                        if ((flags & FlagAck) == 0)
                        {
                            await SendControlFrameAsync(FramePing, FlagAck, 0, payload, cancellationToken).ConfigureAwait(false);
                        }
                        break;

                    case FrameWindowUpdate:
                        if (payload.Length >= 4)
                        {
                            uint inc = BinaryPrimitives.ReadUInt32BigEndian(payload) & 0x7FFFFFFFu;
                            if (inc > 0)
                            {
                                CreditSendWindow(streamId, inc);
                            }
                        }
                        break;

                    case FrameData:
                        if (len > 0)
                        {
                            // Deliver complete messages even when the peer closes immediately after its final DATA.
                            fileReceivers.TryGetValue(streamId, out var receiver);
                            bool preamble = (streamId & 1) == 0 && receiver?.Started != true &&
                                !preambles.Contains(streamId) && IsFilePreamble(payload);
                            if (preamble)
                            {
                                if (receiver != null) receiver.Started = true;
                                else if (preambles.Count < 256) preambles.Add(streamId);
                                else throw new InvalidDataException("Too many unclaimed RemoteXPC file streams.");
                            }
                            else if (receiver != null)
                            {
                                receiver.Started = true;
                                preambles.Remove(streamId);
                                // Credit the stream only when consumed. Never block unrelated RPCs on a slow destination.
                                if (Interlocked.Add(ref receiver.Buffered, len) > 1048576)
                                    throw new InvalidDataException("XPC file exceeded its receive window.");
                                receiver.Chunks.Writer.TryWrite(payload);
                            }
                            else if ((streamId & 1) != 0) OnDataReceived(streamId, payload);
                            // Late bytes on abandoned even streams are not XPC wrappers.
                            await CreditReceiveWindowAsync(0, len, cancellationToken).ConfigureAwait(false);
                            if ((streamId & 1) != 0 || preamble)
                                await CreditReceiveWindowAsync(streamId, len, cancellationToken).ConfigureAwait(false);
                        }
                        if ((flags & 1) != 0 && fileReceivers.TryGetValue(streamId, out var ended))
                            ended.Chunks.Writer.TryComplete();
                        break;

                    case FrameGoAway:
                        FailPendingWaiters(new EndOfStreamException("RemoteXPC peer sent HTTP/2 GOAWAY."));
                        return;

                    case FrameRstStream:
                        if (payload.Length >= 4)
                        {
                            var code = BinaryPrimitives.ReadUInt32BigEndian(payload);
                            trace?.Invoke($"H2 RST_STREAM stream={streamId} errorCode=0x{code:X8}");
                            if (fileReceivers.TryGetValue(streamId, out var reset)) reset.Chunks.Writer.TryComplete(new IOException($"File stream reset (0x{code:X8})."));
                            if (activeUploads.ContainsKey(streamId) || streamId is RootStreamId or ReplyStreamId) throw new IOException($"RemoteXPC stream {streamId} was reset (0x{code:X8}).");
                        }
                        break;

                    case FrameHeaders:
                        if ((flags & 1) != 0 && fileReceivers.TryGetValue(streamId, out var finished))
                            finished.Chunks.Writer.TryComplete();
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            FailPendingWaiters(ex);
        }
        finally
        {
            FailPendingWaiters(new EndOfStreamException("RemoteXPC connection closed."));
            readerCts.Cancel();
        }
    }

    internal async Task SendAdvertisedFileAsync(ulong transferId, Stream source, long length, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        uint streamId = checked((uint)Interlocked.Add(ref lastUploadStream, 2));
        activeUploads.TryAdd(streamId, 0);
        try
        {
            await SendControlFrameAsync(FrameHeaders, FlagEndHeaders, streamId, Array.Empty<byte>(), token).ConfigureAwait(false);
            var preamble = XpcSerializer.SerializeWrapper(XpcWrapperFlags.FileTxStreamRequest, transferId, null);
            await SendDataWithFlowControlAsync(streamId, preamble, token).ConfigureAwait(false);
            var buffer = new byte[65536];
            while (length > 0)
            {
                int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("File ended before the declared XPC transfer length.");
                await SendDataWithFlowControlAsync(streamId, buffer.AsMemory(0, n), token).ConfigureAwait(false);
                length -= n;
            }
            // cryptexd may reset a successfully closed upload stream after acknowledging its bytes.
            activeUploads.TryRemove(streamId, out _);
            await SendControlFrameAsync(FrameData, 1, streamId, Array.Empty<byte>(), token).ConfigureAwait(false);
        }
        finally { activeUploads.TryRemove(streamId, out _); }
    }

    private Task CreditReceiveWindowAsync(uint streamId, int size, CancellationToken token)
    {
        byte[] increment = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(increment, (uint)size);
        return SendControlFrameAsync(FrameWindowUpdate, 0, streamId, increment, token);
    }

    /// <summary>Receive an advertised RemoteXPC file without buffering the entire file. Indices start at zero.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFileChunksAsync(long length, int index = 0,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, 0x3ffffffe);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        uint streamId = ((uint)index + 1) * 2;
        var receiver = new FileReceiver();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, readerCts.Token);
        if (!fileReceivers.TryAdd(streamId, receiver)) throw new InvalidOperationException("File transfer already active.");
        try
        {
            await SendControlFrameAsync(FrameHeaders, FlagEndHeaders, streamId, Array.Empty<byte>(), linked.Token).ConfigureAwait(false);
            var open = XpcSerializer.SerializeWrapper(XpcWrapperFlags.FileTxStreamResponse, 0, null);
            await SendDataWithFlowControlAsync(streamId, open, linked.Token).ConfigureAwait(false);
            while (length > 0)
            {
                token.ThrowIfCancellationRequested();
                byte[] chunk;
                try { chunk = await receiver.Chunks.Reader.ReadAsync(token).ConfigureAwait(false); }
                catch (ChannelClosedException ex) when (ex.InnerException is IOException io)
                {
                    throw new IOException("RemoteXPC file transfer interrupted.", io);
                }
                catch (ChannelClosedException ex) { throw new EndOfStreamException("Truncated RemoteXPC file.", ex); }
                if (chunk.LongLength > length) throw new InvalidDataException("File exceeded its advertised length.");
                length -= chunk.Length;
                Interlocked.Add(ref receiver.Buffered, -chunk.Length);
                yield return chunk;
                if (length > 0 && !receiver.Chunks.Reader.Completion.IsCompleted && !readerCts.IsCancellationRequested)
                    await CreditReceiveWindowAsync(streamId, chunk.Length, token).ConfigureAwait(false);
            }
        }
        finally
        {
            fileReceivers.TryRemove(streamId, out _);
            receiver.Chunks.Writer.TryComplete();
            if (length > 0 && !readerCts.IsCancellationRequested)
            {
                // HTTP/2 CANCEL. Cleanup must not mask a destination error or the caller's cancellation.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await SendControlFrameAsync(FrameRstStream, 0, streamId, new byte[] { 0, 0, 0, 8 }, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
        }
    }

    /// <summary>Copy the declared bytes to a caller-owned stream, leaving it open.</summary>
    public async Task ReceiveFileAsync(Stream destination, long length, int index = 0, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Expected a writable stream.", nameof(destination));
        await foreach (var chunk in ReadFileChunksAsync(length, index, token).ConfigureAwait(false))
            await destination.WriteAsync(chunk, token).ConfigureAwait(false);
    }

    private void FailPendingWaiters(Exception ex)
    {
        foreach (var queue in fileReceivers.Values) queue.Chunks.Writer.TryComplete(ex);
        rootInbox.Writer.TryComplete(ex);
        replyInbox.Writer.TryComplete(ex);
        foreach (var kv in pendingReplies)
        {
            kv.Value.TrySetException(ex);
        }

        lock (windowLock)
        {
            windowAvailableTcs.TrySetException(ex);
        }
    }

    private async Task SendControlFrameAsync(byte type, byte flags, uint streamId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteFrameLockedAsync(type, flags, streamId, payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static bool IsFilePreamble(byte[] payload) =>
        payload.Length == XpcSerializer.WrapperHeaderSize &&
        BinaryPrimitives.ReadUInt32LittleEndian(payload) == XpcSerializer.WrapperMagic &&
        BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(8)) == 0 &&
        ((XpcWrapperFlags)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4)) & XpcWrapperFlags.FileTxStreamRequest) != 0;

    private void OnDataReceived(uint streamId, byte[] chunk)
    {
        MemoryStream buf = streamBuffers.GetOrAdd(streamId, _ => new MemoryStream());
        buf.Position = buf.Length;
        buf.Write(chunk, 0, chunk.Length);

        // Inspect partial wrappers in place. A multi-frame reply must not be recopied on each DATA frame.
        var raw = buf.GetBuffer().AsSpan(0, (int)buf.Length);
        int offset = 0;
        while (offset < raw.Length && XpcSerializer.TryParseWrapper(raw[offset..], out XpcMessage msg, out int consumed))
        {
            offset += consumed;
            trace?.Invoke($"XPC RX stream={streamId} flags=0x{(uint)msg.Flags:X8} msgId={msg.MessageId} bodyType={msg.Body?.GetType().Name ?? "null"}");
            if (msg.Body == null)
            {
                continue;
            }

            if (msg.MessageId != 0 && pendingReplies.TryRemove(msg.MessageId, out var waiter))
            {
                waiter.TrySetResult(msg);
            }
            else if (!orderedInbox && (streamId == ReplyStreamId || (msg.Flags & XpcWrapperFlags.Reply) != 0))
            {
                replyInbox.Writer.TryWrite(msg);
            }
            else
            {
                rootInbox.Writer.TryWrite(msg);
            }
        }

        if (offset > 0)
        {
            int remaining = raw.Length - offset;
            raw[offset..].CopyTo(raw);
            buf.SetLength(remaining);
            if (remaining == 0 && buf.Capacity > 1024 * 1024) buf.Capacity = 0;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        readerCts.Cancel();
        await stream.DisposeAsync().ConfigureAwait(false);
        try
        {
            await readerTask.ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown errors.
        }

        readerCts.Dispose();
    }
}
