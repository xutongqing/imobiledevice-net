namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

public sealed record InstrumentLogArgument(string Type, object? Value);
public sealed record InstrumentLogEntry(DateTimeOffset Timestamp, ulong ProcessId, string MessageType, string Subsystem,
    string Category, string ImageName, string Message, string? FormatString, IReadOnlyList<InstrumentLogArgument> Arguments);

public sealed partial class DvtClient
{
    public async IAsyncEnumerable<InstrumentLogEntry> WatchActivityLogAsync(int? pid = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        var decoder = new ActivityRowDecoder();
        await foreach (var message in WatchActivityMessagesAsync(false, token).ConfigureAwait(false))
        {
            object? payload = message.Payload;
            if (payload is byte[] raw && raw.AsSpan().StartsWith("bplist"u8)) payload = NsKeyedArchiver.Unarchive(raw);
            if (payload is Dictionary<string, object?> notice) decoder.SetTimeMapping(notice);
            else if (payload is byte[] bytes)
                foreach (var entry in decoder.Feed(bytes))
                    if (pid == null || (long)entry.ProcessId == pid) yield return entry;
        }
    }

    /// <summary>Keeps HTTP archive logging enabled on the device for the lifetime of this Instruments session.</summary>
    public async Task EnableHttpArchiveLoggingAsync(CancellationToken token = default)
    {
        await foreach (var _ in WatchActivityMessagesAsync(true, token).ConfigureAwait(false)) { }
    }

    private async IAsyncEnumerable<DtxMessage> WatchActivityMessagesAsync(bool httpArchive, [EnumeratorCancellation] CancellationToken token)
    {
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.activitytracetap", token).ConfigureAwait(false);
        int dropped = 0;
        var events = dtx.Subscribe(channel, _ => Interlocked.Exchange(ref dropped, 1), capacity: 128);
        var config = new Dictionary<string, object?> { ["bm"] = 0, ["combineDataScope"] = 0, ["machTimebaseDenom"] = 3,
            ["machTimebaseNumer"] = 125, ["onlySignposts"] = 0, ["pidToInjectCombineDYLIB"] = "-1", ["signpostsAndLogs"] = 1, ["trackPidToExecNameMapping"] = true,
            ["predicate"] = "(messageType == info OR messageType == debug OR messageType == default OR messageType == error OR messageType == fault)",
            ["targetPID"] = -3, ["trackExpiredPIDs"] = 1, ["ur"] = 500, ["enableHTTPArchiveLogging"] = httpArchive };
        try
        {
            await dtx.InvokeAsync(channel, "setConfig:", [DtxAuxArg.Archived(config)], false, token).ConfigureAwait(false);
            await dtx.InvokeAsync(channel, "start", expectsReply: false, cancellationToken: token).ConfigureAwait(false);
            await foreach (var msg in events.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref dropped) != 0) throw new IOException("Activity trace lost a frame. Reopen the stream to resynchronize.");
                yield return msg;
            }
        }
        finally
        {
            dtx.Unsubscribe(channel);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await dtx.InvokeAsync(channel, "stop", expectsReply: false, cancellationToken: deadline.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
            finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
        }
    }
}

internal sealed class ActivityRowDecoder
{
    private readonly List<object?> stack = [];
    private readonly List<string[]> tables = [];
    private double continuousTime, epochSeconds, secondsPerTick;
    // Accumulate the 14-bit immediates directly into bytes, preserving partial words and opcodes across frames.
    private readonly List<byte> pushed = [];
    private int partialBits, bitCount, lowByte = -1;

    internal void SetTimeMapping(Dictionary<string, object?> notice)
    {
        if (notice.GetValueOrDefault("notice") as string != "Time Mapping" || notice.GetValueOrDefault("info") is not Dictionary<string, object?> info) return;
        if (!info.TryGetValue("DTActivityTraceTapDeviceMachContinuousTimeKey", out var time) ||
            !info.TryGetValue("DTActivityTraceTapDeviceTimeIntervalSince1970Key", out var epoch) ||
            !info.TryGetValue("DTActivityTraceTapDeviceMachTimebaseNumeratorKey", out var n) ||
            !info.TryGetValue("DTActivityTraceTapDeviceMachTimebaseDenominatorKey", out var d) || Convert.ToDouble(d) <= 0) return;
        continuousTime = Convert.ToDouble(time); epochSeconds = Convert.ToDouble(epoch);
        secondsPerTick = Convert.ToDouble(n) / Convert.ToDouble(d) / 1e9;
    }

    internal IEnumerable<InstrumentLogEntry> Feed(byte[] frame)
    {
        foreach (byte b in frame)
        {
            if (lowByte == -1) { lowByte = b; continue; }
            int word = lowByte | (b << 8);
            lowByte = -1;
            if ((word & 0x8000) != 0)
            {
                partialBits = (partialBits << 14) | (word & 0x3fff);
                bitCount += 14;
                while (bitCount >= 8)
                {
                    bitCount -= 8;
                    pushed.Add((byte)(partialBits >> bitCount));
                    partialBits &= (1 << bitCount) - 1;
                }
                if (pushed.Count > 16 * 1024 * 1024) throw new InvalidDataException("Activity log value is too large.");
                if ((word & 0x4000) != 0)
                {
                    pushed.Add((byte)(partialBits << (8 - bitCount)));
                    stack.Add(pushed.ToArray()); pushed.Clear(); bitCount = partialBits = 0;
                }
                continue;
            }
            if (pushed.Count != 0 || bitCount != 0) throw new InvalidDataException("Unterminated activity log value.");
            int arg = word & 0xff;
            if (stack.Count > 65536) throw new InvalidDataException("Activity trace stack overflow.");
            switch (word >> 8)
            {
                case 0x64: stack.Clear(); break;
                case 0x68: stack.Add(null); break;
                case 0x69:
                    if (arg == 0xff) throw new NotSupportedException("Long activity-trace structs are unavailable.");
                    stack.Add(Pop(arg == 0 ? stack.Count : arg)); break;
                case 0x01:
                    var table = Pop(4);
                    if (table[3] is not object?[] columns) throw new InvalidDataException("Missing activity trace columns.");
                    tables.Add(columns.Select(col => Text(col).Replace('-', '_')).ToArray()); break;
                case 0x6b:
                    if (Number(Pop(1)[0]) != (ulong)stack.Count) throw new InvalidDataException("Invalid activity trace stack reference.");
                    break;
                case 0x65:
                    int index = arg == 0xff ? checked((int)Number(Pop(1)[0]) - 1) : stack.Count - arg - 1;
                    if ((uint)index >= stack.Count) throw new InvalidDataException("Invalid activity trace copy index.");
                    stack.Add(stack[index]); break;
                case 0x6a: Pop(arg); break;
                case 0x05: break;
                case 0x02:
                    if (arg >= tables.Count) throw new InvalidDataException("Unknown activity trace table.");
                    var header = tables[arg];
                    var values = Pop(header.Length);
                    if (header.Contains("message")) yield return Format(header.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second));
                    break;
                default: throw new InvalidDataException($"Unknown activity trace opcode 0x{word:x4}.");
            }
        }
    }

    private object?[] Pop(int count)
    {
        if (count < 0 || count > stack.Count) throw new InvalidDataException("Invalid activity trace stack distance.");
        int start = stack.Count - count;
        var values = stack.GetRange(start, count).ToArray();
        stack.RemoveRange(start, count);
        return values;
    }

    private static string Text(object? item)
    {
        if (item is not byte[] bytes) return "";
        int zero = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, zero == -1 ? bytes.Length : zero);
    }

    private static ulong Number(object? item)
    {
        if (item is object?[] { Length: > 0 } parts) item = parts[0];
        if (item is not byte[] bytes) return 0;
        Span<byte> padded = stackalloc byte[8];
        padded.Clear();
        bytes.AsSpan(0, Math.Min(8, bytes.Length)).CopyTo(padded);
        return BinaryPrimitives.ReadUInt64LittleEndian(padded);
    }

    private InstrumentLogEntry Format(Dictionary<string, object?> row)
    {
        var output = new StringBuilder();
        var args = new List<InstrumentLogArgument>();
        if (row.GetValueOrDefault("message") is object?[] items)
        {
            var format = new ActivityFormat(Text(row.GetValueOrDefault("format_string")),
                items.Count(item => item is object?[] { Length: 2 } p && Text(p[0]) != "narrative-text"));
            foreach (var item in items)
            {
                if (item is not object?[] { Length: 2 } pair) continue;
                string type = Text(pair[0]);
                object? data = pair[1];
                if (type == "narrative-text") { output.Append(Text(data).Replace("%%", "%")); continue; }
                object? value = data == null || type == "private" ? null : type switch {
                    "string" => Text(data), "data" or "uuid" => BinaryValue(type, data),
                    _ when type.Contains("decimal") => BitConverter.UInt64BitsToDouble(Number(data)),
                    _ => Number(data)
                };
                if (value is double d && !double.IsFinite(d)) value = d.ToString(CultureInfo.InvariantCulture);
                args.Add(new(type, value));
                output.Append(format.Render(type, value));
            }
        }
        var now = DateTimeOffset.Now;
        if (secondsPerTick > 0 && row.GetValueOrDefault("time") is byte[] time)
        {
            double milliseconds = (epochSeconds + ((double)Number(time) - continuousTime) * secondsPerTick) * 1000;
            if (milliseconds is >= -62135596800000 and <= 253402300799999) now = DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds).ToLocalTime();
        }
        string Field(string key) => Text(row.GetValueOrDefault(key));
        return new(now, Number(row.GetValueOrDefault("process")), Field(row.ContainsKey("message_type") ? "message_type" : "event_type"),
            Field("subsystem"), Field("category"), Path.GetFileName(Field("sender_image_path")), output.Length > 0 ? output.ToString().TrimEnd() : Field("name"),
            row.ContainsKey("format_string") ? Field("format_string") : null, args);
    }

    private static string BinaryValue(string type, object data)
    {
        if (data is not object?[] parts || parts.Length == 0) return "";
        using var bytes = new MemoryStream();
        var chunk = new byte[8];
        foreach (var part in parts.Skip(type == "data" ? 1 : 0))
        {
            BinaryPrimitives.WriteUInt64LittleEndian(chunk, Number(part));
            if (type == "uuid") Array.Reverse(chunk);
            bytes.Write(chunk);
        }
        var buffer = bytes.ToArray();
        if (type == "uuid") { Array.Resize(ref buffer, 16); return new Guid(buffer, bigEndian: true).ToString().ToUpperInvariant(); }
        return Convert.ToHexString(buffer, 0, (int)Math.Min((ulong)buffer.Length, Number(parts[0]))).ToLowerInvariant();
    }
}
