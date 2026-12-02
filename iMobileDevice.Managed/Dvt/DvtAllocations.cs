namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

[Flags]
public enum AllocationKinds : long
{
    Heap = 0x000d0b00, ReferenceCounts = 0x3040f008, VirtualMemory = 0x4f800000, Zombies = 0x00200000
}

public enum AllocationEventType : byte
{
    Autorelease = 3, ObjectInvalidated = 8, InvalidatedObjectMessaged = 9, IsaClassName = 10, ClassName = 11,
    Retain = 12, Release = 13, GcRetain = 14, GcRelease = 15, Malloc = 16, Realloc = 18, Free = 19,
    InstanceIsa = 20, Zombie = 21, VmAllocate = 23, VmReallocate = 25, VmDeallocate = 26, VmRegionName = 27,
    CfRetain = 28, CfRelease = 29
}

public sealed record DvtAllocationEvent(ulong Timestamp, AllocationEventType Type, ulong Address, ulong Argument, ulong Thread,
    ulong Size, IReadOnlyList<ulong> Backtrace, string? Name);

public sealed partial class DvtClient
{
    /// <summary>Launches a development-signed app using Instruments' recording environment and streams its allocation events.</summary>
    public async IAsyncEnumerable<DvtAllocationEvent> WatchAllocationsAsync(string bundleId, AllocationKinds kinds = AllocationKinds.Heap,
        Action<int>? attached = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.objectalloc", token).ConfigureAwait(false);
        int dropped = 0;
        var inbox = dtx.Subscribe(channel, _ => Interlocked.Exchange(ref dropped, 1), capacity: 128);
        try
        {
            var mask = DtxAuxArg.Archived((long)kinds);
            var prepared = await dtx.InvokeAsync(channel, "preparedEnvironmentForLaunch:eventsMask:",
                [DtxAuxArg.Archived(new Dictionary<string, object?>()), mask], cancellationToken: token).ConfigureAwait(false);
            if (prepared.Payload is not Dictionary<string, object?> values) throw new IOException("Instruments could not prepare an allocations recording.");
            var environment = values.ToDictionary(p => p.Key, p => p.Value as string ?? throw new InvalidDataException($"Invalid launch option {p.Key}."));
            int pid = await LaunchApplicationAsync(bundleId, [], environment, token: token).ConfigureAwait(false);
            var response = await dtx.InvokeAsync(channel, "attachToPid:eventsMask:", [DtxAuxArg.Archived(pid), mask], cancellationToken: token).ConfigureAwait(false);
            if (!Convert.ToBoolean(response.Payload)) throw new IOException($"Instruments could not attach the allocations recorder to process {pid}.");
            attached?.Invoke(pid);
            var parser = new AllocationDecoder();
            await foreach (var msg in inbox.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref dropped) != 0) throw new IOException("An allocations buffer was lost before it could be decoded.");
                if (msg.Payload is byte[] bytes)
                    foreach (var item in parser.Decode(bytes)) yield return item;
            }
            parser.EnsureComplete();
        }
        finally
        {
            dtx.Unsubscribe(channel);
            await CloseChannelAsync(channel).ConfigureAwait(false);
        }
    }
}

internal sealed class AllocationDecoder
{
    private const int HeaderSize = 48;
    private byte[] tail = [];
    private readonly Dictionary<(ulong, AllocationEventType), ulong[]> keyFrames = new();

    public IEnumerable<DvtAllocationEvent> Decode(byte[] buffer)
    {
        byte[] data = tail.Length == 0 ? buffer : [.. tail, .. buffer];
        int offset = 0;
        while (data.Length - offset >= HeaderSize)
        {
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8));
            uint frameWord = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12));
            bool delta = (flags & 0x800000) != 0;
            int frameCount = (int)(delta ? frameWord >> 16 : frameWord & 0xffff);
            int recordLength = HeaderSize + 8 * frameCount + 8;
            if (data.Length - offset < recordLength) break;
            var type = (AllocationEventType)(byte)flags;
            ulong address = Read(16) ^ 0x5555UL;
            ulong argument = Read(24);
            ulong thread = Read(32);
            ulong size = Read(40);
            var frames = new ulong[frameCount];
            for (int i = 0; i < frameCount; i++) frames[i] = Read(HeaderSize + i * 8);
            if ((flags & 0x400000) != 0)
            {
                var key = new ulong[Math.Max(512, frameCount)];
                frames.CopyTo(key, key.Length - frameCount);
                keyFrames[(thread, type)] = key;
            }
            else if (delta && keyFrames.TryGetValue((thread, type), out var key))
            {
                int start = Math.Min((int)(frameWord & 0xffff), key.Length);
                if (key.Length < start + frameCount)
                {
                    Array.Resize(ref key, start + frameCount);
                    keyFrames[(thread, type)] = key;
                }
                frames.CopyTo(key, start);
                frames = key[start..];
            }
            string? name = null;
            if (type is AllocationEventType.IsaClassName or AllocationEventType.ClassName or AllocationEventType.VmRegionName)
            {
                var bytes = new byte[frames.Length * 8];
                for (int i = 0; i < frames.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8), frames[i]);
                name = Encoding.UTF8.GetString(bytes, 0, (int)Math.Min(size, (ulong)bytes.Length));
                frames = [];
                size = 0;
            }
            if (type is AllocationEventType.Realloc or AllocationEventType.InstanceIsa) argument ^= 0x5555;
            double timestamp = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset));
            yield return new(checked((ulong)timestamp), type, address, argument, thread, size, frames, name);
            offset += recordLength;
            ulong Read(int position) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset + position));
        }
        tail = data[offset..];
    }

    public void EnsureComplete()
    {
        if (tail.Length != 0) throw new EndOfStreamException("The allocation stream ended inside an event.");
    }
}
