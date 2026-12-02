using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using iMobileDevice.Managed.Dvt;

namespace iMobileDevice.Tools;

internal static class Sysmon
{
    internal static async Task RunAsync(Arguments args, DvtClient client, CancellationToken token)
    {
        if (args.Command == "developer dvt sysmon system")
        {
            var fields = args.Value("--fields")?.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            foreach (var (key, value) in await client.GetSystemMetricsAsync(token))
                if (fields == null || fields.Contains(key)) Console.WriteLine($"{key}: {value}");
            return;
        }
        double? threshold = args.Command.EndsWith(" threshold") ? double.Parse(args[0], CultureInfo.InvariantCulture) : null;
        var keys = args.Values("--key");
        var groups = args.Values("--filter").Select(f => f.Split('=', 2)).Select(f =>
            f.Length == 2 && f[0].Length > 0 ? f : throw new ArgumentException("Expected --filter KEY=VALUE."))
            .ToLookup(f => f[0], f => f[1]);
        bool single = args.Command.EndsWith(" single"), keep = args.Has("--keep-monitoring");
        string mode = args.Value("--choose") ?? "prompt";
        if (mode is not ("prompt" or "first" or "last") || (keep && mode == "prompt"))
            throw new ArgumentException("Choose first or last for repeated selection.");
        int interval = args.Number("--interval", 1000), duration = args.Number("--duration", int.MaxValue);
        if (interval < 1 || duration < 0) throw new ArgumentException("Invalid interval or duration.");
        using var file = args.Value("--output") is { } path ? new StreamWriter(path) { AutoFlush = true } : null;
        TextWriter output = file ?? Console.Out;
        (string Key, object? Value)? selected = null;
        uint? info = null;
        Stopwatch? elapsed = null;
        await foreach (var batch in client.WatchProcessAttributesAsync(interval, threshold.HasValue || keys.Length == 0 || keys.Contains("cpuUsage"), token))
        {
            elapsed ??= Stopwatch.StartNew();
            if (!single && args.Has("--duration") && elapsed.ElapsedMilliseconds >= duration) break;
            foreach (var row in batch)
                if (row.GetValueOrDefault("procAge") is long age && age > 0 && row.GetValueOrDefault("cpuTotalUser") is long user &&
                    row.GetValueOrDefault("cpuTotalSystem") is long system) row["cpuUsageLifetime"] = (user + (double)system) / age * 100;
            if (batch.Count != 0)
                foreach (var g in groups)
                    if (!batch[0].ContainsKey(g.Key)) throw new ArgumentException($"Unknown filter key {g.Key}.");
            if (threshold.HasValue)
            {
                if (batch.Count > 0 && keys.FirstOrDefault(k => !batch[0].ContainsKey(k)) is { } missing)
                    throw new ArgumentException($"Unknown process attribute {missing}.");
                foreach (var row in batch)
                    if (row.GetValueOrDefault("cpuUsage") is { } cpu && Convert.ToDouble(cpu, CultureInfo.InvariantCulture) >= threshold.Value)
                        await output.WriteLineAsync(JsonSerializer.Serialize(Project(row)));
                continue;
            }
            var matches = batch.Where(r => groups.All(g => g.Contains(Convert.ToString(r[g.Key], CultureInfo.InvariantCulture) ?? "None"))).ToList();
            if (single)
            {
                if (matches.Count == 0) throw new InvalidOperationException("No matching process in the snapshot.");
                info ??= await client.OpenChannelAsync("com.apple.instruments.server.services.deviceinfo", token);
                foreach (var row in matches)
                {
                    var reply = await client.Connection.InvokeAsync(info.Value, "execnameForPid:", [DtxAuxArg.Archived(row["pid"])], cancellationToken: token);
                    row["execName"] = reply.Payload;
                }
                await output.WriteLineAsync(JsonSerializer.Serialize(matches.Select(Project)));
                return;
            }
            if (batch.Count == 0) continue;
            Dictionary<string,object?> chosen;
            if (selected.HasValue && !keep)
            {
                var id = selected.Value;
                var existing = batch.SingleOrDefault(r => Equals(r.GetValueOrDefault(id.Key), id.Value));
                if (existing == null) { Console.Error.WriteLine("Selected process exited."); break; }
                chosen = existing;
            }
            else
            {
                if (matches.Count == 0)
                {
                    if (keep) continue;
                    throw new InvalidOperationException("No matching process in the snapshot.");
                }
                var ordered = matches.OrderBy(r => r.GetValueOrDefault("startAbsTime") as long? ?? -1)
                    .ThenBy(r => r["pid"] as long?).ThenBy(r => r.GetValueOrDefault("name") as string, StringComparer.Ordinal).ToList();
                if (ordered.Count > 1 && mode == "prompt")
                {
                    if (Console.IsInputRedirected) throw new ArgumentException("Multiple matches. Specify --choose first or last.");
                    for (int i = 0; i < ordered.Count; i++) Console.Error.WriteLine($"{i+1}. {ordered[i].GetValueOrDefault("name")} ({ordered[i]["pid"]})");
                    Console.Error.Write("Choose process number: ");
                    chosen = ordered[int.Parse(await Console.In.ReadLineAsync(token) ?? "") - 1];
                }
                else chosen = mode == "last" ? ordered[^1] : ordered[0];
                var key = new[] { "uniqueID", "startAbsTime", "pid" }.First(k => chosen.GetValueOrDefault(k) != null);
                if (!selected.HasValue || selected.Value.Key != key || !Equals(selected.Value.Value, chosen[key])) Console.Error.WriteLine($"Monitoring {chosen.GetValueOrDefault("name")} ({chosen["pid"]})");
                selected = (key, chosen[key]);
            }
            await output.WriteLineAsync(JsonSerializer.Serialize(Project(chosen)));
        }

        Dictionary<string,object?> Project(Dictionary<string,object?> row)
        {
            var result = (keys.Length == 0 ? row.Keys.AsEnumerable() : keys.Distinct()).ToDictionary(k => k,
                k => row.TryGetValue(k, out var v) ? v : throw new ArgumentException($"Unknown process attribute {k}."));
            if (args.Has("--human"))
                foreach (var key in result.Keys.ToArray())
                    if (result[key] is long value) result[key] = Human(key, value);
            result["timestamp"] = DateTimeOffset.UtcNow;
            return result;
        }
    }

    private static object Human(string key, long value)
    {
        if (key is "cpuTotalSystem" or "cpuTotalUser" or "procAge" or "threadsSystem" or "threadsUser")
        {
            long seconds = value / 1_000_000_000;
            if (seconds == 0) return $"{value / 1_000_000}ms";
            var parts = new List<string>();
            foreach (var (suffix, unit) in new[] { ("d", 86400), ("h", 3600), ("m", 60), ("s", 1) })
            {
                if (seconds >= unit) parts.Add($"{seconds / unit}{suffix}");
                seconds %= unit;
            }
            return string.Join(' ', parts);
        }
        if (key is "anonMemoryUsage" or "diskBytesRead" or "diskBytesWritten" or "memAnon" or "memAnonPeak"
            or "memCompressed" or "memPurgeable" or "memRPrvt" or "memRShrd" or "memResidentSize" or "memVirtualSize"
            or "physFootprint" or "purgeableMemory" or "wiredMemory" or "wiredSize")
        {
            string[] units = ["B","KB","MB","GB","TB","PB"];
            int i = 0;
            double n = value;
            while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
            return n.ToString(i == 0 || n >= 10 ? "F0" : "F1", CultureInfo.InvariantCulture) + units[i];
        }
        return value;
    }
}
