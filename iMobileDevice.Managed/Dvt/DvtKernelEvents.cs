namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

public sealed record KernelTraceEvent(ulong Timestamp, ulong Thread, uint EventId, int Qualifier, byte[] Arguments, string? Process, long? Pid);

public sealed record KernelTraceClock(DateTimeOffset WallTime, ulong AbsoluteTime, uint Numerator, uint Denominator)
{
    public DateTimeOffset ConvertTimestamp(ulong timestamp) =>
        WallTime.AddTicks(checked((long)(((decimal)timestamp - AbsoluteTime) * Numerator / Denominator / 100)));
}

public sealed partial class DvtClient
{
    public async Task<KernelTraceClock> ReadTraceClockAsync(DateTimeOffset deviceTime, CancellationToken token = default)
    {
        var info = await QueryAsync<IReadOnlyList<object?>>(DeviceInfoService, "machTimeInfo", token).ConfigureAwait(false);
        if (info.Count < 3 || Convert.ToUInt32(info[2]) == 0) throw new InvalidDataException("Invalid Instruments timebase.");
        return new(deviceTime, Convert.ToUInt64(info[0]), Convert.ToUInt32(info[1]), Convert.ToUInt32(info[2]));
    }

    /// <summary>Streams 64-bit kdebug v2 events, tracking thread and process names as applications launch.</summary>
    public IAsyncEnumerable<KernelTraceEvent> WatchKernelEventsAsync(IReadOnlyCollection<int> classes, IReadOnlyCollection<int> subclasses,
        ulong? thread = null, CancellationToken token = default) => ReadKernelEventsAsync(classes, subclasses, thread, false, token);

    private async IAsyncEnumerable<KernelTraceEvent> ReadKernelEventsAsync(IReadOnlyCollection<int> classes, IReadOnlyCollection<int> subclasses,
        ulong? thread, bool sampleStacks, [EnumeratorCancellation] CancellationToken token)
    {
        using var initial = new MemoryStream();
        bool ready = false;
        var threads = new Dictionary<ulong, long>();
        var names = new Dictionary<long, string>();
        long? newThreadPid = null, execPid = null;
        await foreach (var block in ReadTraceBlocksAsync(classes, subclasses, sampleStacks, token).ConfigureAwait(false))
        {
            var bytes = block;
            int offset = 0;
            if (!ready)
            {
                initial.Write(bytes);
                if (initial.Length < 8) continue;
                var header = initial.GetBuffer();
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x55aa0200) throw new NotSupportedException("Expected a kdebug v2 trace.");
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                if (count > 1000000) throw new InvalidDataException("Invalid kdebug thread map size.");
                const int mapStart = 4 + 4 + 8 + 4 + 4 + 8 + 256;
                int recordsStart = checked((mapStart + (int)count * 32 + 4095) / 4096 * 4096);
                if (initial.Length < recordsStart) continue;
                for (int i = 0; i < count; i++)
                {
                    int at = mapStart + i * 32;
                    ulong tid = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(at));
                    long pid = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(at + 8));
                    string name = Encoding.UTF8.GetString(header, at + 12, 20).Split('\0')[0];
                    if (pid == 1 && name == "kernel_task") pid = 0;
                    threads[tid] = pid; names[pid] = name;
                }
                ready = true;
                bytes = initial.ToArray(); initial.SetLength(0); initial.Capacity = 0;
                offset = recordsStart;
            }
            // Each kperf block starts at a record boundary. A short tail is padding.
            for (; offset + 64 <= bytes.Length; offset += 64)
            {
                ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));
                ulong tid = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 40));
                uint debugId = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 48));
                uint id = debugId & ~3u;
                long first = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset + 8));
                switch (id)
                {
                    case 0x07000004:
                        newThreadPid = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset + 16));
                        threads[unchecked((ulong)first)] = newThreadPid.Value; break;
                    case 0x07000008: execPid = first; threads[tid] = first; break;
                    case 0x07000010: threads[tid] = first; break;
                    case 0x07010004 when newThreadPid.HasValue:
                        names[newThreadPid.Value] = Encoding.UTF8.GetString(bytes, offset + 8, 32).Replace("\0", ""); break;
                    case 0x07010008 when execPid.HasValue:
                        names[execPid.Value] = Encoding.UTF8.GetString(bytes, offset + 8, 32).Replace("\0", ""); break;
                }
                if (thread.HasValue && tid != thread.Value) continue;
                if ((classes.Count != 0 || subclasses.Count != 0) && !classes.Contains((int)(id >> 24)) && !subclasses.Contains((int)(id >> 16))) continue;
                long? pidValue = threads.TryGetValue(tid, out var process) ? process : null;
                yield return new(timestamp, tid, id, (int)(debugId & 3), bytes.AsSpan(offset + 8, 32).ToArray(),
                    pidValue.HasValue ? names.GetValueOrDefault(pidValue.Value) : null, pidValue);
            }
        }
    }
}
