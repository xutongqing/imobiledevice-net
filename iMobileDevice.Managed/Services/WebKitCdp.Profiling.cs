namespace iMobileDevice.Managed.Services;

using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed partial class WebKitCdp
{
    private sealed class Capture
    {
        internal readonly TaskCompletionSource<JsonObject> End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal double? Started;
    }

    private volatile Capture? cpu, heap, timeline;
    private static JsonObject Success() => new() { ["result"] = new JsonObject() };
    private Task Publish(string method, JsonObject data) => emit?.Invoke(new() { ["method"] = method, ["params"] = data }) ?? Task.CompletedTask;

    internal async Task<bool> ProfileEventAsync(JsonObject item)
    {
        var data = item["params"] as JsonObject ?? new();
        switch ((string?)item["method"])
        {
            case "ScriptProfiler.trackingStart":
                if (cpu is { } current) current.Started = (double?)data["timestamp"];
                break;
            case "ScriptProfiler.trackingComplete": cpu?.End.TrySetResult(data); break;
            case "Heap.trackingComplete": heap?.End.TrySetResult(data); break;
            case "Timeline.recordingStopped": timeline?.End.TrySetResult(data); break;
            case "Timeline.eventRecorded":
                if (timeline != null && data["record"] is JsonObject record)
                {
                    var events = new JsonArray();
                    AppendTrace(record, events);
                    await Publish("Tracing.dataCollected", new() { ["value"] = events });
                }
                break;
            case "Heap.trackingStart": case "ScriptProfiler.trackingUpdate": case "Timeline.recordingStarted": break;
            default: return false;
        }
        return true;
    }

    private static long Micros(double seconds) => checked((long)Math.Round(seconds * 1_000_000d));

    private static void AppendTrace(JsonObject record, JsonArray result)
    {
        double start = (double?)record["startTime"] ?? 0;
        result.Add(new JsonObject
        {
            ["name"] = record["type"]?.ToString() ?? "Event", ["cat"] = "devtools.timeline", ["ph"] = "X",
            ["pid"] = 1, ["tid"] = 1, ["ts"] = Micros(start), ["dur"] = Math.Max(0, Micros(((double?)record["endTime"] ?? start) - start)),
            ["args"] = new JsonObject { ["data"] = record["data"]?.DeepClone() ?? new JsonObject() }
        });
        if (record["children"] is JsonArray list) foreach (var child in list.OfType<JsonObject>()) AppendTrace(child, result);
    }

    private async Task<JsonObject> ProfileCommandAsync(string method, JsonObject args, CancellationToken token)
    {
        async Task<JsonObject> Begin(string command, JsonObject request, Action<Capture?> assign)
        {
            assign(new());
            try
            {
                var reply = await send(command, request, token);
                if (reply["error"] != null) assign(null);
                return reply;
            }
            catch { assign(null); throw; }
        }
        async Task<JsonObject> Finish(string command, Capture state, Func<JsonObject, Task<JsonObject>> convert)
        {
            var reply = await send(command, new JsonObject(), token);
            if (reply["error"] != null) return reply;
            try { return await convert(await state.End.Task.WaitAsync(TimeSpan.FromSeconds(10), token)); }
            catch (TimeoutException) { return Error("The target did not supply the final profiling event."); }
        }
        async Task<JsonObject> Snapshot(JsonObject response)
        {
            if (response["snapshotData"] is not JsonValue node || !node.TryGetValue<string>(out var raw))
                return Error("Missing heap snapshot.");
            string json;
            int count;
            try { (json, count) = await Task.Run(() => ConvertHeap(raw, token), token); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException
                or ArgumentException or IndexOutOfRangeException or FormatException or OverflowException)
            { return Error("Invalid WebKit heap snapshot."); }
            if ((bool?)args["reportProgress"] == true)
            {
                await Publish("HeapProfiler.reportHeapSnapshotProgress", new() { ["done"] = 0, ["total"] = count });
                await Publish("HeapProfiler.reportHeapSnapshotProgress", new() { ["done"] = count, ["total"] = count, ["finished"] = true });
            }
            for (int offset = 0; offset < json.Length; offset += 128000)
            {
                token.ThrowIfCancellationRequested();
                await Publish("HeapProfiler.addHeapSnapshotChunk", new() { ["chunk"] = json.Substring(offset, Math.Min(128000, json.Length - offset)) });
            }
            return Success();
        }
        switch (method)
        {
            case "Profiler.start":
                if (cpu != null) return Error("A profile is already running.");
                return await Begin("ScriptProfiler.startTracking", new() { ["includeSamples"] = true }, value => cpu = value);
            case "Profiler.stop":
                if (cpu is not { } active) return Error("No active CPU profile.");
                try
                {
                    return await Finish("ScriptProfiler.stopTracking", active, data =>
                        Task.FromResult(new JsonObject { ["result"] = new JsonObject { ["profile"] = CpuProfile(data, active.Started) } }));
                }
                finally { cpu = null; }
            case "Tracing.start":
                if (timeline != null) return Error("A trace is already running.");
                if (args["transferMode"]?.ToString() is not (null or "ReportEvents")) return Error("Use ReportEvents for WebKit tracing.");
                var enabled = await send("Timeline.enable", new JsonObject(), token);
                if (enabled["error"] != null) return enabled;
                return await Begin("Timeline.start", new() { ["maxCallStackDepth"] = 32 }, value => timeline = value);
            case "Tracing.end":
                if (timeline is not { } trace) return Error("No active trace.");
                try
                {
                    return await Finish("Timeline.stop", trace, async _ =>
                    {
                        await send("Timeline.disable", new JsonObject(), token);
                        await Publish("Tracing.tracingComplete", new() { ["dataLossOccurred"] = false });
                        return Success();
                    });
                }
                finally { timeline = null; }
            case "HeapProfiler.startTrackingHeapObjects":
                if (heap != null) return Error("Heap tracking is already running.");
                return await Begin("Heap.startTracking", new(), value => heap = value);
            case "HeapProfiler.stopTrackingHeapObjects":
                if (heap is not { } tracking) return Error("No active heap tracking.");
                try { return await Finish("Heap.stopTracking", tracking, Snapshot); }
                finally { heap = null; }
            default:
                var result = await send("Heap.snapshot", new JsonObject(), token);
                return result["error"] != null ? result : await Snapshot(result["result"] as JsonObject ?? new());
        }
    }

    internal static JsonObject CpuProfile(JsonObject data, double? startTime)
    {
        var samples = data["samples"]?["stackTraces"] as JsonArray ?? [];
        double start = startTime ?? (samples.Count == 0 ? (double?)data["timestamp"] : (double?)samples[0]?["timestamp"]) ?? 0;
        var ids = new Dictionary<(int Parent, string Name, string Script, string Url, int Line, int Column), int>();
        var nodes = new JsonArray();
        int Child(int parent, string name, string script = "0", string url = "", int line = -1, int column = -1)
        {
            var key = (parent, name, script, url, line, column);
            if (ids.TryGetValue(key, out int id)) return id;
            ids[key] = id = nodes.Count + 1;
            var frame = new JsonObject { ["functionName"] = name, ["scriptId"] = script, ["url"] = url, ["lineNumber"] = line, ["columnNumber"] = column };
            nodes.Add(new JsonObject { ["id"] = id, ["callFrame"] = frame, ["children"] = new JsonArray(), ["hitCount"] = 0 });
            if (parent != 0) nodes[parent - 1]!["children"]!.AsArray().Add(id);
            return id;
        }
        int root = Child(0, "(root)");
        var deltas = new JsonArray();
        var hits = new JsonArray();
        double previous = start;
        foreach (var sample in samples.OfType<JsonObject>())
        {
            int current = root;
            if (sample["stackFrames"] is JsonArray frames)
                foreach (var f in frames.OfType<JsonObject>().Reverse())
                    current = Child(current, (string?)f["name"] is { Length: > 0 } name ? name : "(anonymous)",
                        f["sourceID"]?.ToString() ?? "0", (string?)f["url"] ?? "",
                        Math.Max(0, ((int?)f["line"] ?? 0) - 1), Math.Max(0, ((int?)f["column"] ?? 0) - 1));
            if (current == root) current = Child(root, "(idle)");
            var hit = nodes[current - 1]!;
            hit["hitCount"] = (int)hit["hitCount"]! + 1;
            hits.Add(current);
            double time = Math.Max(previous, (double?)sample["timestamp"] ?? previous);
            deltas.Add(Micros(time - previous));
            previous = time;
        }
        return new() { ["nodes"] = nodes, ["samples"] = hits, ["timeDeltas"] = deltas,
            ["startTime"] = Micros(start), ["endTime"] = Micros(Math.Max(previous, (double?)data["timestamp"] ?? previous)) };
    }

    private static (string Json, int Count) ConvertHeap(string input, CancellationToken token)
    {
        using var document = JsonDocument.Parse(input);
        var raw = document.RootElement;
        var nodes = raw.GetProperty("nodes");
        var edges = raw.GetProperty("edges");
        var names = raw.GetProperty("nodeClassNames");
        var types = raw.GetProperty("edgeTypes");
        var labels = raw.GetProperty("edgeNames");
        if (nodes.GetArrayLength() % 4 != 0 || edges.GetArrayLength() % 4 != 0) throw new InvalidDataException("Truncated WebKit heap snapshot.");
        var indexes = new Dictionary<long, int>();
        var strings = new Dictionary<string, int>(StringComparer.Ordinal);
        int Intern(string s)
        {
            if (!strings.TryGetValue(s, out int n)) strings[s] = n = strings.Count;
            return n;
        }
        const int width = 7;
        int count = nodes.GetArrayLength() / 4;
        if (count == 0) throw new InvalidDataException("Heap snapshot has no root.");
        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            indexes.Add(nodes[i * 4].GetInt64(), checked(i * width));
        }
        long root = nodes[0].GetInt64();
        var seen = new HashSet<(long Source, int Type, int Label, int Target)>();
        var bySource = new Dictionary<long, List<(int Kind, int Label, int Target)>>();
        for (int i = 0; i < edges.GetArrayLength(); i += 4)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long source = edges[i].GetInt64();
            if (!indexes.TryGetValue(edges[i + 1].GetInt64(), out int target) || !indexes.ContainsKey(source)) continue;
            int type = types[edges[i + 2].GetInt32()].GetString() switch { "Property" => 2, "Variable" => 0, "Index" => 1, _ => 3 };
            int extra = edges[i + 3].GetInt32();
            int label = type switch { 1 => extra, 3 => Intern("internal"), _ => Intern(labels[extra].GetString() ?? "") };
            // Repeated root edges can overflow the frontend's distance queue.
            if (!seen.Add(source == root ? (source, 0, 0, target) : (source, type, label, target))) continue;
            if (!bySource.TryGetValue(source, out var list)) bySource[source] = list = [];
            list.Add((type, label, target));
        }
        var flatNodes = new List<long>(checked(count * width));
        var flatEdges = new List<int>();
        for (int i = 0; i < nodes.GetArrayLength(); i += 4)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long id = nodes[i].GetInt64();
            string name = names[nodes[i + 2].GetInt32()].GetString() ?? "";
            int type = name switch { "<root>" => 4, "String" => 1, "Array" => 2, "Function" => 3, _ => 0 };
            var links = bySource.GetValueOrDefault(id);
            flatNodes.AddRange([type, Intern(name == "<root>" ? "(root)" : name), id, nodes[i + 1].GetInt64(), links?.Count ?? 0, 0, 0]);
            if (links != null) foreach (var edge in links) flatEdges.AddRange([edge.Kind, edge.Label, edge.Target]);
        }
        var meta = new
        {
            node_fields = new[] { "type", "name", "id", "self_size", "edge_count", "trace_node_id", "detachedness" },
            node_types = new object[] { new[] { "object", "string", "array", "closure", "synthetic" }, "string", "number", "number", "number", "number", "number" },
            edge_fields = new[] { "type", "name_or_index", "to_node" },
            edge_types = new object[] { new[] { "context", "element", "property", "internal" }, "string_or_number", "node" },
            trace_function_info_fields = new[] { "function_id", "name", "script_name", "script_id", "line", "column" },
            trace_node_fields = new[] { "id", "function_info_index", "count", "size", "children" },
            sample_fields = new[] { "timestamp_us", "last_assigned_id" }, location_fields = new[] { "object_index", "script_id", "line", "column" }
        };
        int[] none = [];
        return (JsonSerializer.Serialize(new
        {
            snapshot = new { meta, node_count = count, edge_count = flatEdges.Count / 3, trace_function_count = 0 },
            nodes = flatNodes, edges = flatEdges, strings = strings.Keys, trace_function_infos = none, trace_tree = none, samples = none, locations = none
        }), count);
    }
}
