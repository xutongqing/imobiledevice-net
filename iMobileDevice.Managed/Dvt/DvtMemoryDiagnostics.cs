namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed record DvtMemoryGraph(byte[]? Data, ulong LeakedCount, IReadOnlyList<ulong> LeakedAddresses);

public sealed record DvtMemoryRegion(ulong Start, ulong Size, ulong Protection, ulong MaxProtection, ulong ShareMode,
    ulong UserTag, bool IsSubmap, bool ExternalPager, ulong PagesResident, ulong PagesSharedNowPrivate,
    ulong PagesSwappedOut, ulong PagesDirtied, ulong RefCount, ulong PageShift, string? Path, string? Type);

public sealed record DvtMemorySnapshot(IReadOnlyList<DvtMemoryRegion> Regions, ulong TotalSize, ulong MachAbsoluteTime);

public sealed partial class DvtClient
{
    /// <summary>Collects the memory graph and leak summary of a running development-signed app.</summary>
    public async Task<DvtMemoryGraph> CaptureMemoryGraphAsync(int pid, bool leakedOnly = false, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.remoteleaks", token).ConfigureAwait(false);
        try
        {
            var options = new Map { ["LeakedCount"] = true, ["LeakedAddresses"] = true, ["LeakedGraphOnly"] = leakedOnly };
            var reply = await dtx.InvokeAsync(channel, "requestGraph:options:", [DtxAuxArg.Int64(pid), DtxAuxArg.Archived(options)],
                cancellationToken: token).ConfigureAwait(false);
            if (reply.Payload is not Map result) throw new IOException($"Instruments returned no memory graph for process {pid}.");
            var data = result.GetValueOrDefault("SerializedGraph") as byte[];
            if (data is not { Length: > 0 } && result.GetValueOrDefault("LeakedCount") == null)
                throw new IOException($"Instruments returned neither a graph nor a leak count for process {pid}.");
            var addresses = result.GetValueOrDefault("LeakedAddresses") as IReadOnlyList<object?>;
            return new(data is { Length: > 0 } ? data : null, Convert.ToUInt64(result.GetValueOrDefault("LeakedCount")),
                addresses?.Select(Convert.ToUInt64).ToArray() ?? []);
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    /// <summary>Takes an independent VM Tracker snapshot of a development-signed application.</summary>
    public async Task<DvtMemorySnapshot> CaptureMemoryRegionsAsync(int pid, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        // A new channel asks Instruments for a full snapshot rather than deltas from an earlier PID or capture.
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.vmtracking", token).ConfigureAwait(false);
        try
        {
            await dtx.InvokeAsync(channel, "setTargetPid:referenceDate:", [DtxAuxArg.Archived(pid), DtxAuxArg.Archived(null)],
                cancellationToken: token).ConfigureAwait(false);
            var reply = await dtx.InvokeAsync(channel, "requestVMSnapshot", cancellationToken: token).ConfigureAwait(false);
            if (reply.Payload is not Map state || state.GetValueOrDefault("VMStateRegions") is not IReadOnlyList<object?> { Count: > 0 } rows)
                throw new IOException($"Instruments returned no memory regions for process {pid}.");
            return new(rows.Select(DecodeMemoryRegion).ToArray(), Convert.ToUInt64(state["VMStateTotalSize"]), Convert.ToUInt64(state["VMStateMachAbsolute"]));
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    private static DvtMemoryRegion DecodeMemoryRegion(object? row)
    {
        if (row is not Map region || region.GetValueOrDefault("dataList") is not byte[] data || data.Length < 16)
            throw new InvalidDataException("Invalid VM region record.");
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
        if (length > (ulong)(data.Length - 16)) throw new InvalidDataException("Truncated VM region record.");
        var remaining = data.AsSpan(16, (int)length);
        var fields = new List<ulong>(11);
        while (!remaining.IsEmpty)
        {
            if (remaining.Length < 8) throw new InvalidDataException("Incomplete VM region field.");
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(remaining);
            if (type == 3)
            {
                fields.Add(BinaryPrimitives.ReadUInt32LittleEndian(remaining[4..]));
                remaining = remaining[8..];
            }
            else if (type == 6 && remaining.Length >= 12)
            {
                fields.Add(BinaryPrimitives.ReadUInt64LittleEndian(remaining[4..]));
                remaining = remaining[12..];
            }
            else throw new InvalidDataException($"Invalid VM region field of type {type}.");
        }
        if (fields.Count < 10) throw new InvalidDataException("VM region record is missing page accounting fields.");
        ulong packed = fields[4];
        return new(fields[0], fields[1], fields[2], fields[3], (packed >> 16) & 255, (packed >> 8) & 255,
            (packed & 255) != 0, ((packed >> 24) & 255) != 0, fields[5], fields[6], fields[7], fields[8], fields[9],
            fields.Count > 10 ? fields[10] : 14, region.GetValueOrDefault("path") as string, region.GetValueOrDefault("type") as string);
    }
}
