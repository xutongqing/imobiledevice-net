namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using iMobileDevice.Managed.Dvt;

internal static class MemoryDiagnosticsCommands
{
    private static readonly JsonSerializerOptions JsonFields = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal static async Task RunAsync(Arguments args, DvtClient dvt, CancellationToken token)
    {
        if (args.Command == "developer dvt allocations")
        {
            await RecordAllocationsAsync(args, dvt, token);
            return;
        }
        int pid = int.Parse(args[0], CultureInfo.InvariantCulture);
        if (args.Command == "developer dvt vm-regions")
        {
            var snapshot = await dvt.CaptureMemoryRegionsAsync(pid, token);
            Console.WriteLine(JsonSerializer.Serialize(snapshot.Regions, JsonFields));
            return;
        }
        var graph = await dvt.CaptureMemoryGraphAsync(pid, args.Has("--leaked-only"), token);
        if (graph.Data == null) Console.Error.WriteLine($"Instruments returned no graph to write to {args[1]}.");
        else await File.WriteAllBytesAsync(args[1], graph.Data, token);
        Program.Json(new { leaked_count = graph.LeakedCount, leaked_addresses = graph.LeakedAddresses });
    }

    private sealed class Category(string name)
    {
        public string Name { get; } = name;
        public long PersistentCount { get; set; }
        public ulong PersistentBytes { get; set; }
        public long TransientCount { get; set; }
        public ulong TotalBytes { get; set; }
    }

    private static async Task RecordAllocationsAsync(Arguments args, DvtClient dvt, CancellationToken token)
    {
        AllocationKinds mask = 0;
        foreach (var kind in args.Values("--kind").DefaultIfEmpty("heap"))
            mask |= kind switch { "heap" => AllocationKinds.Heap, "reference-counts" => AllocationKinds.ReferenceCounts,
                "vm" => AllocationKinds.VirtualMemory, "zombies" => AllocationKinds.Zombies, _ => throw new ArgumentException($"Unknown allocation kind {kind}.") };
        var duration = args.Value("--duration") is string seconds ? TimeSpan.FromSeconds(double.Parse(seconds, CultureInfo.InvariantCulture)) : (TimeSpan?)null;
        if (duration < TimeSpan.Zero || duration?.TotalMilliseconds > uint.MaxValue - 1) throw new ArgumentOutOfRangeException("--duration");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool printEvents = args.Has("--events");
        var live = new Dictionary<ulong, (ulong Size, string? Name)>();
        var categories = new Dictionary<string, Category>();
        int pid = 0;
        var images = new ImageLookup();
        try
        {
            await foreach (var item in dvt.WatchAllocationsAsync(args[0], mask, attached: id =>
            {
                pid = id;
                if (duration.HasValue) deadline.CancelAfter(duration.Value);
            }, token: deadline.Token))
            {
                if (printEvents)
                {
                    var frames = await images.FormatAsync(dvt, pid, item.Backtrace, deadline.Token);
                    string type = JsonNamingPolicy.SnakeCaseUpper.ConvertName(item.Type.ToString());
                    Program.Json(new { timestamp = item.Timestamp, type, address = item.Address, argument = item.Argument,
                        thread = item.Thread, size = item.Size, backtrace = frames, name = item.Name });
                    continue;
                }
                switch (item.Type)
                {
                    case AllocationEventType.Malloc: live[item.Address] = (item.Size, null); break;
                    case AllocationEventType.ClassName when live.TryGetValue(item.Address, out var entry):
                        live[item.Address] = (entry.Size, item.Name); break;
                    case AllocationEventType.Realloc:
                        if (live.Remove(item.Argument, out var moved)) Freed(moved);
                        live[item.Address] = (item.Size, moved.Name); break;
                    case AllocationEventType.Free when live.Remove(item.Address, out var freed): Freed(freed); break;
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            if (!printEvents && pid != 0)
            {
                foreach (var item in live.Values)
                {
                    var category = GetCategory(item);
                    category.PersistentCount++;
                    category.PersistentBytes += item.Size;
                    category.TotalBytes += item.Size;
                }
                Console.WriteLine(JsonSerializer.Serialize(categories.Values.OrderByDescending(c => c.PersistentBytes), JsonFields));
            }
        }

        Category GetCategory((ulong Size, string? Name) item)
        {
            string name = item.Name ?? $"Malloc {item.Size} Bytes";
            if (!categories.TryGetValue(name, out var category)) categories[name] = category = new(name);
            return category;
        }

        void Freed((ulong Size, string? Name) item)
        {
            var category = GetCategory(item);
            category.TransientCount++;
            category.TotalBytes += item.Size;
        }
    }

    private sealed class ImageLookup
    {
        private readonly Stopwatch age = new();
        private DvtMemoryRegion[] regions = [];
        private ulong[] starts = [];

        internal async Task<string[]> FormatAsync(DvtClient dvt, int pid, IReadOnlyList<ulong> frames, CancellationToken token)
        {
            if ((!age.IsRunning || age.Elapsed >= TimeSpan.FromSeconds(2)) && frames.Any(address => Find(address) == null))
            {
                var snapshot = await dvt.CaptureMemoryRegionsAsync(pid, token);
                regions = snapshot.Regions.Where(r => r.Type == "__TEXT" && r.Path != null).OrderBy(r => r.Start).ThenBy(r => r.Size).ToArray();
                starts = regions.Select(r => r.Start).ToArray();
                age.Restart();
            }
            return frames.Select(address => Find(address) is { } r ? $"{Path.GetFileName(r.Path)}+0x{address - r.Start:x}" : $"0x{address:x}").ToArray();
        }

        private DvtMemoryRegion? Find(ulong address)
        {
            int index = Array.BinarySearch(starts, address);
            if (index < 0) index = ~index - 1;
            else while (index + 1 < starts.Length && starts[index + 1] == address) index++;
            return index >= 0 && address - starts[index] < regions[index].Size ? regions[index] : null;
        }
    }
}
