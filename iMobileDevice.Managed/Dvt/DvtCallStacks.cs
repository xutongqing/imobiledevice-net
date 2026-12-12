namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Runtime.CompilerServices;

public sealed record KernelStackFrame(ulong Address, Guid? ImageId, ulong? Offset);
public sealed record KernelUserStack(ulong Timestamp, ulong Thread, long? ProcessId, string? Process, IReadOnlyList<KernelStackFrame> Frames)
{
    public DateTimeOffset? WallTime { get; init; }
}

public sealed partial class DvtClient
{
    private sealed class StackSample(KernelTraceEvent start)
    {
        public KernelTraceEvent Start { get; } = start;
        public int? Count { get; set; }
        public List<ulong> Addresses { get; } = [];
    }

    /// <summary>Reassembles kperf user stack samples and resolves load addresses from dyld events in the same process.</summary>
    public async IAsyncEnumerable<KernelUserStack> WatchCallStacksAsync(ulong? thread = null, string? process = null,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var samples = new Dictionary<ulong, StackSample>();
        var images = new Dictionary<long, SortedList<ulong, Guid>>();
        await foreach (var e in ReadKernelEventsAsync([], [], null, true, token).ConfigureAwait(false))
        {
            if (e.EventId == 0x07020008) { samples.Clear(); images.Clear(); continue; }
            if (e.EventId is 0x1f050000 or 0x1f050014 && e.Pid is long imagePid)
            {
                if (!images.TryGetValue(imagePid, out var map)) images[imagePid] = map = new();
                var address = BinaryPrimitives.ReadUInt64LittleEndian(e.Arguments.AsSpan(16));
                if (e.EventId == 0x1f050014) map.Remove(address);
                else map[address] = new Guid(e.Arguments.AsSpan(0, 16), bigEndian: true);
                continue;
            }
            if (e.EventId == 0x07000008 && e.Pid.HasValue) images.Remove(e.Pid.Value);
            if (thread.HasValue && e.Thread != thread) continue;
            if (e.EventId == 0x25000000 && e.Qualifier == 1)
            {
                samples.Remove(e.Thread);
                if ((e.Arguments[0] & 8) != 0 && (process == null || process == e.Process || process == e.Pid?.ToString()))
                    samples[e.Thread] = new(e);
                continue;
            }
            if (!samples.TryGetValue(e.Thread, out var sample)) continue;
            if (e.EventId == 0x25020018)
            {
                ulong count = BinaryPrimitives.ReadUInt64LittleEndian(e.Arguments.AsSpan(8));
                if (count > 65535) throw new InvalidDataException("Invalid kperf stack frame count.");
                sample.Count = (int)count;
            }
            else if (e.EventId == 0x25020010 && sample.Count.HasValue)
            {
                for (int at = 0; at < e.Arguments.Length && sample.Addresses.Count < sample.Count.Value; at += 8)
                    sample.Addresses.Add(BinaryPrimitives.ReadUInt64LittleEndian(e.Arguments.AsSpan(at)));
            }
            else if (e.EventId == 0x25000000 && e.Qualifier == 2)
            {
                samples.Remove(e.Thread);
                if (!sample.Count.HasValue || sample.Count != sample.Addresses.Count) continue;
                var map = e.Pid is long pid ? images.GetValueOrDefault(pid) : null;
                var frames = sample.Addresses.Select(address => ResolveFrame(map, address)).ToArray();
                var start = sample.Start;
                yield return new(start.Timestamp, start.Thread, start.Pid, start.Process, frames) { WallTime = start.WallTime };
            }
        }
    }

    private static KernelStackFrame ResolveFrame(SortedList<ulong, Guid>? images, ulong address)
    {
        if (images == null || images.Count == 0) return new(address, null, null);
        int low = 0, high = images.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (images.Keys[mid] <= address) low = mid + 1;
            else high = mid;
        }
        return low == 0 ? new(address, null, null) : new(address, images.Values[low - 1], address - images.Keys[low - 1]);
    }
}
