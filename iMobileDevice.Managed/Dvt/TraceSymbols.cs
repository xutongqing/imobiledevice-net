namespace iMobileDevice.Managed.Dvt;

using System.Text;
using Map = System.Collections.Generic.Dictionary<string, object?>;

// Index UUIDs eagerly. Read nlist entries only for images that occur in a sample.
public sealed class TraceSymbols
{
    private sealed record Image(string Path, ulong Base, ulong Size, uint Offset, uint Count, uint Strings, uint Length)
    {
        public SortedList<ulong, string>? Symbols;
    }

    private readonly Dictionary<Guid, Image> images = [];
    private readonly SortedList<ulong, Guid> shared = [];
    private readonly ulong? slide;

    public TraceSymbols(string? directory, ulong? cacheSlide = null)
    {
        slide = cacheSlide;
        if (directory == null) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        if (File.Exists(directory)) Index(directory, true);
        else foreach (string path in Directory.EnumerateFiles(directory, "*", options)) Index(path, false);
    }

    private void Index(string path, bool kernel)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        var headers = new HashSet<long> { 0 };
        var pending = new Queue<long>();
        pending.Enqueue(0);
        while (pending.TryDequeue(out long header))
        {
            file.Position = header;
            if (file.Length - header < 32 || reader.ReadUInt32() != 0xfeedfacf) continue;
            file.Position = header + 16;
            uint count = reader.ReadUInt32(), bytes = reader.ReadUInt32();
            if (bytes > file.Length - header - 32 || count > 65536) continue;
            file.Position = header + 32;
            Guid uuid = default;
            ulong address = 0, size = 0, exec = 0, execSize = 0;
            uint offset = 0, entries = 0, strings = 0, length = 0;
            for (int i = 0; i < count && file.Position + 8 <= header + 32L + bytes; i++)
            {
                long start = file.Position;
                uint cmd = reader.ReadUInt32(), n = reader.ReadUInt32();
                if (n < 8 || start + n > header + 32L + bytes) break;
                if (cmd == 0x1b && n >= 24) uuid = new Guid(reader.ReadBytes(16), bigEndian: true);
                if (cmd == 0x19 && n >= 72)
                {
                    var segment = Encoding.ASCII.GetString(reader.ReadBytes(16)).TrimEnd('\0');
                    if (segment == "__TEXT") { address = reader.ReadUInt64(); size = reader.ReadUInt64(); }
                    if (kernel && segment == "__TEXT_EXEC") { exec = reader.ReadUInt64(); execSize = reader.ReadUInt64(); }
                }
                if (kernel && cmd == 0x80000035 && n >= 32) // LC_FILESET_ENTRY
                {
                    file.Position = start + 16;
                    long child = reader.ReadInt64();
                    if (child > 0 && child < file.Length && headers.Count < 8192 && headers.Add(child)) pending.Enqueue(child);
                }
                if (cmd == 2 && n >= 24)
                {
                    offset = reader.ReadUInt32(); entries = reader.ReadUInt32();
                    strings = reader.ReadUInt32(); length = reader.ReadUInt32();
                }
                file.Position = start + n;
            }
            if (execSize > 0) { address = exec; size = execSize; }
            if (uuid == default || size == 0) continue;
            images[uuid] = new(path, address, size, offset, entries, strings, length);
            if (address != 0) shared[address] = uuid;
        }
    }

    internal bool HasImages => images.Count > 0;

    internal string? ResolveCrash(Guid? id, ulong offset, ulong? unslid, SortedList<ulong, string>? signatures = null)
    {
        if (unslid is ulong pc)
        {
            int i = Floor(shared.Keys, pc);
            if (i < 0) return null;
            id = shared.Values[i];
            offset = pc - shared.Keys[i];
        }
        if (id == null || !images.TryGetValue(id.Value, out var image) || offset >= image.Size) return null;
        var names = image.Symbols ??= ReadSymbols(image);
        int index = Floor(names.Keys, offset);
        ulong start = index < 0 ? 0 : names.Keys[index];
        if (signatures != null && Floor(signatures.Keys, image.Base + offset) is int match && match >= 0 &&
            signatures.Keys[match] >= image.Base && (index < 0 || signatures.Keys[match] - image.Base > start))
            return $"{signatures.Values[match]} + {image.Base + offset - signatures.Keys[match]}";
        return index < 0 ? null : $"{names.Values[index]} + {offset - start}";
    }

    private static SortedList<ulong, string> ReadSymbols(Image image)
    {
        using var stream = File.OpenRead(image.Path);
        using var reader = new BinaryReader(stream);
        if (image.Count > 2000000 || image.Length > 128 * 1024 * 1024 || image.Offset + image.Count * 16L > stream.Length ||
            (long)image.Strings + image.Length > stream.Length) return [];
        stream.Position = image.Strings;
        var names = reader.ReadBytes((int)image.Length);
        stream.Position = image.Offset;
        var result = new Dictionary<ulong, string>();
        for (int i = 0; i < image.Count; i++)
        {
            uint at = reader.ReadUInt32(), type = reader.ReadUInt32();
            ulong value = reader.ReadUInt64();
            if ((type & 0xfe) != 0xe || at >= names.Length || value < image.Base || value - image.Base >= image.Size) continue;
            int end = Array.IndexOf(names, (byte)0, (int)at, Math.Min(4096, names.Length - (int)at));
            if (end > at) result[value - image.Base] = Encoding.UTF8.GetString(names, (int)at, end - (int)at);
        }
        return new(result);
    }

    private static int Floor(IList<ulong> addresses, ulong pc)
    {
        int left = 0, right = addresses.Count;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (addresses[mid] <= pc) left = mid + 1; else right = mid;
        }
        return left - 1;
    }

    /// <summary>Resolve the return address recorded in an os_trace log entry using its image UUID.</summary>
    public (string Name, ulong Offset)? ResolveLog(Guid uuid, uint imageOffset)
    {
        if (imageOffset == 0 || !images.TryGetValue(uuid, out var image) || imageOffset > image.Size) return null;
        var names = image.Symbols ??= ReadSymbols(image);
        int symbol = Floor(names.Keys, imageOffset - 1);
        return symbol < 0 ? null : (names.Values[symbol], imageOffset - names.Keys[symbol]);
    }

    public string? Resolve(KernelStackFrame frame, ulong? taskSlide = null)
    {
        ulong offset = frame.Offset ?? 0;
        if (!images.TryGetValue(frame.ImageId ?? default, out var image) || offset >= image.Size)
        {
            if ((slide ?? taskSlide) is not ulong delta || frame.Address < delta) return null;
            ulong pc = frame.Address - delta;
            int index = Floor(shared.Keys, pc);
            if (index < 0) return null;
            image = images[shared.Values[index]];
            offset = pc - image.Base;
            if (offset >= image.Size) return null;
        }
        var names = image.Symbols ??= ReadSymbols(image);
        int symbol = Floor(names.Keys, offset);
        return symbol < 0 ? $"{image.Path} + 0x{offset:x}" : $"{image.Path} {names.Values[symbol]} + 0x{offset - names.Keys[symbol]:x}";
    }

    public void Annotate(Map snapshot, string? process)
    {
        if (snapshot.GetValueOrDefault("task_snapshots") is not Map tasks) return;
        foreach (var (id, item) in tasks.ToArray())
        {
            if (item is not Map task || task.GetValueOrDefault("task_snapshot") is not Map info) continue;
            if (process != null && process != info.GetValueOrDefault("ts_p_comm") as string && process != info.GetValueOrDefault("ts_pid")?.ToString())
            { tasks.Remove(id); continue; }
            if (task.GetValueOrDefault("thread_snapshots") is not Map threads) continue;
            var cache = (task.GetValueOrDefault("shared_cache_dyld_load_info") ?? snapshot.GetValueOrDefault("shared_cache_dyld_load_info")) as Map;
            var loads = new SortedList<ulong, Guid>();
            foreach (var key in new[] { "dyld_load_info", "dyld_load_info_text_exec" })
                if (task.GetValueOrDefault(key) is object?[] list)
                    foreach (var load in list.OfType<Map>())
                        if (load.GetValueOrDefault("imageLoadAddress") is ulong addr && load.GetValueOrDefault("imageUUID") is Guid uuid)
                            loads[addr] = uuid;
            foreach (var thread in threads.Values.OfType<Map>())
                foreach (var key in new[] { "user_stack_frames", "user_async_stack_lr" })
                    if (thread.GetValueOrDefault(key) is object?[] frames)
                        foreach (var frame in frames.OfType<Map>())
                        {
                            if (frame.GetValueOrDefault("lr") is not ulong pc) continue;
                            int index = Floor(loads.Keys, pc);
                            var sample = index < 0 ? new KernelStackFrame(pc, null, null) : new(pc, loads.Values[index], pc - loads.Keys[index]);
                            if (Resolve(sample, cache?.GetValueOrDefault("imageLoadAddress") as ulong?) is string symbol) frame["symbol"] = symbol;
                        }
        }
    }
}
