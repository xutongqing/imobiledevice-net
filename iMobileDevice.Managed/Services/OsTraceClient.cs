namespace iMobileDevice.Managed.Services;

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

/// <summary>
/// Unified logging severity levels reported in <c>com.apple.os_trace_relay</c> activity packets.
/// </summary>
public enum OsTraceLogLevel : byte
{
    Notice = 0x00,
    Info = 0x01,
    Debug = 0x02,
    Error = 0x10,
    Fault = 0x11,
}

/// <summary>
/// A running process entry returned by <c>os_trace_relay</c> <c>PidList</c>.
/// </summary>
public sealed record OsTraceProcessInfo(
    int Pid,
    string ProcessName,
    PlistDictionary RawProperties);

/// <summary>
/// A decoded unified logging entry streamed from <c>com.apple.os_trace_relay</c> <c>StartActivity</c>.
/// </summary>
public sealed record OsTraceLogEntry(
    uint Pid,
    ulong ProcessId,
    Guid ProcessUuid,
    string ProcessPath,
    string ProcessName,
    ulong ActivityId,
    ulong ParentActivityId,
    DateTimeOffset Timestamp,
    OsTraceLogLevel Level,
    uint ThreadId,
    Guid ImageUuid,
    string ImagePath,
    string ImageName,
    string Message,
    string Subsystem,
    string Category);

/// <summary>
/// Filtering and stream options for <see cref="OsTraceClient.WatchSyslogAsync"/>.
/// </summary>
public sealed class OsTraceStreamOptions
{
    /// <summary>
    /// Optional PID to filter on. <c>null</c> streams logs from all processes (<c>0xFFFFFFFF</c>).
    /// </summary>
    public int? Pid { get; set; }

    /// <summary>
    /// Message filter bitmask (default <c>0xFFFF</c>).
    /// </summary>
    public uint MessageFilter { get; set; } = 0xFFFF;

    /// <summary>
    /// Stream flags bitmask (default <c>0x3C</c>).
    /// </summary>
    public uint StreamFlags { get; set; } = 0x3C;
}

/// <summary>
/// Options for <see cref="OsTraceClient.CreateArchiveAsync"/>.
/// </summary>
public sealed class OsTraceArchiveOptions
{
    /// <summary>Optional Unix timestamp (seconds) for the earliest logs to include.</summary>
    public ulong? StartTime { get; set; }

    /// <summary>Optional maximum archive size in megabytes.</summary>
    public ulong? SizeLimit { get; set; }

    /// <summary>Optional maximum age limit in days.</summary>
    public ulong? AgeLimit { get; set; }
}

public sealed class OsTraceException : Exception
{
    public OsTraceException(string message, string? status = null, PlistDictionary? reply = null)
        : base(message)
    {
        Status = status;
        Reply = reply;
    }

    public string? Status { get; }
    public PlistDictionary? Reply { get; }
}

/// <summary>
/// Pure managed client for <c>com.apple.os_trace_relay</c> (process list, structured unified syslog stream, and log archive export).
/// </summary>
public sealed class OsTraceClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.os_trace_relay";
    private const uint MaxPacketLength = 64U * 1024 * 1024;
    private const int MinHeaderSize = 0x81;

    private readonly Stream stream;
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private int streamingStarted;
    private int closed;

    public OsTraceClient(Stream stream)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public static async Task<OsTraceClient> ConnectAsync(LockdownClient lockdown, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockdown);
        Stream serviceStream = await lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new OsTraceClient(serviceStream);
    }

    /// <summary>
    /// Queries the device for all currently running processes (<c>PidList</c>).
    /// </summary>
    public async Task<IReadOnlyList<OsTraceProcessInfo>> GetPidListAsync(CancellationToken cancellationToken = default)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRequestReady();
            await SendPlistAsync(new PlistDictionary { ["Request"] = "PidList" }, cancellationToken).ConfigureAwait(false);
            PlistDictionary reply = await ReceivePlistDictionaryAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccess(reply, "PidList");

            PlistDictionary? payload = reply.GetDictionary("Payload");
            if (payload is null)
            {
                throw new OsTraceException("os_trace_relay PidList reply is missing Payload.", reply.GetString("Status"), reply);
            }

            var processes = new List<OsTraceProcessInfo>(payload.Count);
            foreach ((string pidKey, PlistNode value) in payload)
            {
                if (!int.TryParse(pidKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
                {
                    continue;
                }

                PlistDictionary props = value as PlistDictionary ?? new PlistDictionary();
                string processName = props.GetString("ProcessName") ?? string.Empty;
                processes.Add(new OsTraceProcessInfo(pid, processName, props));
            }

            processes.Sort(static (a, b) => a.Pid.CompareTo(b.Pid));
            return processes;
        }
        finally
        {
            ioLock.Release();
        }
    }

    /// <summary>
    /// Finds running processes whose name contains <paramref name="nameFilter"/>.
    /// </summary>
    public async Task<IReadOnlyList<OsTraceProcessInfo>> FindProcessesAsync(
        string nameFilter,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameFilter);
        IReadOnlyList<OsTraceProcessInfo> all = await GetPidListAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(p => p.ProcessName.Contains(nameFilter, comparison)).ToList();
    }

    /// <summary>
    /// Starts a live unified logging stream (<c>StartActivity</c>) and yields decoded log entries until cancelled or EOF.
    /// Once started, this connection is dedicated to the stream and cannot be reused for other requests.
    /// </summary>
    public async IAsyncEnumerable<OsTraceLogEntry> WatchSyslogAsync(
        OsTraceStreamOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options ??= new OsTraceStreamOptions();

        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRequestReady();
            ulong pidValue = options.Pid.HasValue ? unchecked((uint)options.Pid.Value) : 0xFFFFFFFFUL;
            var request = new PlistDictionary
            {
                ["Request"] = "StartActivity",
                ["Pid"] = pidValue,
                ["MessageFilter"] = (ulong)options.MessageFilter,
                ["StreamFlags"] = (ulong)options.StreamFlags,
            };

            await SendPlistAsync(request, cancellationToken).ConfigureAwait(false);
            PlistDictionary reply = await ReceivePlistDictionaryAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccess(reply, "StartActivity");
            Volatile.Write(ref streamingStarted, 1);
        }
        finally
        {
            ioLock.Release();
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            int msgType = await ReadByteOrEofAsync(cancellationToken).ConfigureAwait(false);
            if (msgType < 0)
            {
                yield break;
            }

            uint length = await ReadFrameLengthAsync((byte)msgType, cancellationToken).ConfigureAwait(false);
            if (length == 0 || length > MaxPacketLength)
            {
                throw new InvalidDataException($"Invalid os_trace_relay packet length {length} (type {msgType}).");
            }

            byte[] payload = new byte[length];
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);

            if (payload.Length >= MinHeaderSize)
            {
                yield return ParseLogPacket(payload);
            }
        }
    }

    /// <summary>
    /// Requests a unified log archive (<c>CreateArchive</c>) and writes the raw pax/logarchive stream to <paramref name="destination"/>.
    /// The device closes the connection when the archive finishes.
    /// </summary>
    public async Task<long> CreateArchiveAsync(
        Stream destination,
        OsTraceArchiveOptions? options = null,
        IProgress<long>? bytesTransferred = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);

        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRequestReady();
            var request = new PlistDictionary
            {
                ["Request"] = "CreateArchive",
            };

            if (options?.StartTime is ulong startTime)
            {
                request["StartTime"] = startTime;
            }

            if (options?.SizeLimit is ulong sizeLimit)
            {
                request["SizeLimit"] = sizeLimit;
            }

            if (options?.AgeLimit is ulong ageLimit)
            {
                request["AgeLimit"] = ageLimit;
            }

            await SendPlistAsync(request, cancellationToken).ConfigureAwait(false);
            PlistDictionary reply = await ReceivePlistDictionaryAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccess(reply, "CreateArchive");
            Volatile.Write(ref streamingStarted, 1);
        }
        finally
        {
            ioLock.Release();
        }

        long totalBytes = 0;
        byte[] lengthHeader = new byte[4];

        while (true)
        {
            int msgType = await ReadByteOrEofAsync(cancellationToken).ConfigureAwait(false);
            if (msgType < 0)
            {
                break;
            }

            if (msgType != 3)
            {
                throw new OsTraceException($"Unexpected os_trace_relay archive chunk type {msgType} (expected 3).");
            }

            await stream.ReadExactlyAsync(lengthHeader, cancellationToken).ConfigureAwait(false);
            uint chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthHeader);
            if (chunkLength > MaxPacketLength)
            {
                throw new InvalidDataException($"Invalid os_trace_relay archive chunk length {chunkLength}.");
            }

            if (chunkLength == 0)
            {
                continue;
            }

            byte[] chunk = new byte[chunkLength];
            await stream.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            totalBytes += chunk.Length;
            bytesTransferred?.Report(totalBytes);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        return totalBytes;
    }

    /// <summary>
    /// Requests a unified log archive (<c>CreateArchive</c>) and writes it to a local file.
    /// </summary>
    public async Task<long> CreateArchiveToFileAsync(
        string outputPath,
        OsTraceArchiveOptions? options = null,
        IProgress<long>? bytesTransferred = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var file = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        return await CreateArchiveAsync(file, options, bytesTransferred, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses a binary <c>os_trace_relay</c> activity packet into a structured <see cref="OsTraceLogEntry"/>.
    /// </summary>
    public static OsTraceLogEntry ParseLogPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < MinHeaderSize)
        {
            throw new InvalidDataException($"os_trace_relay packet too short ({packet.Length} bytes, expected at least {MinHeaderSize}).");
        }

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(5, 4));
        if (headerSize < MinHeaderSize || headerSize > packet.Length)
        {
            throw new InvalidDataException($"Invalid os_trace_relay packet header size {headerSize} for packet length {packet.Length}.");
        }

        uint pid = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(9, 4));
        ulong procId = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(13, 8));
        Guid procUuid = new(packet.Slice(21, 16), bigEndian: true);
        ushort procPathLen = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(37, 2));
        ulong activityId = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(39, 8));
        ulong parentActivityId = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(47, 8));
        long timeSec = BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(55, 8));
        uint timeUsec = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(63, 4));
        var level = (OsTraceLogLevel)packet[68];
        uint threadId = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(83, 4));
        Guid imageUuid = new(packet.Slice(91, 16), bigEndian: true);
        ushort imagePathLen = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(107, 2));
        uint messageLen = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(109, 4));
        ushort subsystemLen = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(117, 2));
        ushort categoryLen = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(121, 2));

        DateTimeOffset timestamp = DateTimeOffset.UnixEpoch
            .AddSeconds(timeSec)
            .AddTicks((long)timeUsec * 10L);

        int cursor = checked((int)headerSize);
        string processPath = ReadNullTrimmedUtf8(packet, ref cursor, procPathLen);
        string imagePath = ReadNullTrimmedUtf8(packet, ref cursor, imagePathLen);
        string message = ReadNullTrimmedUtf8(packet, ref cursor, (int)Math.Min(messageLen, (uint)Math.Max(0, packet.Length - cursor)));
        string subsystem = ReadNullTrimmedUtf8(packet, ref cursor, subsystemLen);
        string category = ReadNullTrimmedUtf8(packet, ref cursor, categoryLen);

        return new OsTraceLogEntry(
            Pid: pid,
            ProcessId: procId,
            ProcessUuid: procUuid,
            ProcessPath: processPath,
            ProcessName: ExtractBasename(processPath),
            ActivityId: activityId,
            ParentActivityId: parentActivityId,
            Timestamp: timestamp,
            Level: level,
            ThreadId: threadId,
            ImageUuid: imageUuid,
            ImagePath: imagePath,
            ImageName: ExtractBasename(imagePath),
            Message: message,
            Subsystem: subsystem,
            Category: category);
    }

    private void EnsureRequestReady()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        if (Volatile.Read(ref streamingStarted) != 0)
        {
            throw new InvalidOperationException("This OsTraceClient connection is already in streaming mode; open a new connection.");
        }
    }

    private async Task SendPlistAsync(PlistNode value, CancellationToken cancellationToken)
    {
        byte[] body = PlistSerializer.WriteBinary(value);
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlistDictionary> ReceivePlistDictionaryAsync(CancellationToken cancellationToken)
    {
        byte[] typeBuf = new byte[1];
        await stream.ReadExactlyAsync(typeBuf, cancellationToken).ConfigureAwait(false);
        uint length = await ReadFrameLengthAsync(typeBuf[0], cancellationToken).ConfigureAwait(false);
        if (length == 0 || length > MaxPacketLength)
        {
            throw new InvalidDataException($"Invalid os_trace_relay plist reply length {length}.");
        }

        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        PlistNode node = PlistSerializer.Parse(body);
        if (node is not PlistDictionary dict)
        {
            throw new InvalidDataException($"Expected dictionary reply from os_trace_relay, received {node.Kind}.");
        }

        return dict;
    }

    private async Task<uint> ReadFrameLengthAsync(byte msgType, CancellationToken cancellationToken)
    {
        byte[] lenBuf = new byte[4];
        await stream.ReadExactlyAsync(lenBuf, cancellationToken).ConfigureAwait(false);
        return msgType switch
        {
            1 => BinaryPrimitives.ReadUInt32BigEndian(lenBuf),
            2 => BinaryPrimitives.ReadUInt32LittleEndian(lenBuf),
            _ => throw new InvalidDataException($"Unexpected os_trace_relay message type {msgType}."),
        };
    }

    private async Task<int> ReadByteOrEofAsync(CancellationToken cancellationToken)
    {
        byte[] buf = new byte[1];
        int n = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
        return n == 0 ? -1 : buf[0];
    }

    private static void EnsureSuccess(PlistDictionary reply, string requestName)
    {
        string? status = reply.GetString("Status");
        if (!string.Equals(status, "RequestSuccessful", StringComparison.Ordinal))
        {
            throw new OsTraceException($"os_trace_relay '{requestName}' failed with status '{status ?? "missing"}'.", status, reply);
        }
    }

    private static string ReadNullTrimmedUtf8(ReadOnlySpan<byte> packet, ref int cursor, int requestedLength)
    {
        if (requestedLength <= 0 || cursor >= packet.Length)
        {
            return string.Empty;
        }

        int available = Math.Min(requestedLength, packet.Length - cursor);
        ReadOnlySpan<byte> slice = packet.Slice(cursor, available);
        cursor += available;

        while (slice.Length > 0 && slice[^1] == 0)
        {
            slice = slice[..^1];
        }

        return slice.IsEmpty ? string.Empty : Encoding.UTF8.GetString(slice);
    }

    private static string ExtractBasename(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        int idx = path.LastIndexOf('/');
        return idx >= 0 && idx + 1 < path.Length ? path[(idx + 1)..] : path;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
