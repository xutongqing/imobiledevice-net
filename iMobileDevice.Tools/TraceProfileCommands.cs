namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Dvt;

internal static class TraceProfileCommands
{
    internal static async Task StackshotAsync(Arguments args, DvtClient dvt, CancellationToken token)
    {
        var snapshot = await dvt.CaptureStackshotAsync(token);
        if (args.Value("--out") is string path)
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }), token);
            return;
        }
        if (args.Has("--json")) { Program.Json(snapshot); return; }
        if (snapshot.GetValueOrDefault("task_snapshots") is not Dictionary<string, object?> tasks) return;
        foreach (var task in tasks.Values.OfType<Dictionary<string, object?>>())
        {
            if (task.GetValueOrDefault("task_snapshot") is not Dictionary<string, object?> info) continue;
            string? name = info.GetValueOrDefault("ts_p_comm") as string, pid = info.GetValueOrDefault("ts_pid")?.ToString();
            if (args.Value("--process") is string filter && filter != name && filter != pid) continue;
            Console.WriteLine($"{name} ({pid})");
            if (task.GetValueOrDefault("thread_snapshots") is not Dictionary<string, object?> threads) continue;
            foreach (var (id, thread) in threads)
            {
                if (thread is not Dictionary<string, object?> fields) continue;
                Console.WriteLine($"  Thread {id} {fields.GetValueOrDefault("pth_name")}");
                foreach (var key in new[] { "user_stack_frames", "user_async_stack_lr", "kernel_stack_frames" })
                {
                    if (fields.GetValueOrDefault(key) is not object?[] frames || frames.Length == 0) continue;
                    Console.WriteLine($"    {key}");
                    foreach (var frame in frames.OfType<Dictionary<string, object?>>()) Console.WriteLine($"      0x{frame["lr"]:x}");
                }
            }
        }
    }

    internal static string TimeText(ulong ticks, KernelTraceClock? clock) =>
        clock?.ConvertTimestamp(ticks).ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) ?? ticks.ToString(CultureInfo.InvariantCulture);

    internal static async Task RunAsync(Arguments args, DvtClient dvt, KernelTraceClock? clock, CancellationToken token)
    {
        int remaining = args.Number("--count", -1);
        if (remaining < 0 && args.Has("--count")) throw new ArgumentException("Count must be nonnegative.");
        if (remaining == 0) return;
        ulong? tid = args.Value("--tid") is string value ? ulong.Parse(value, CultureInfo.InvariantCulture) : null;
        string? process = args.Value("--process");
        bool showTid = args.Toggle("--show-tid", false);
        if (args.Command.EndsWith(" callstacks-live", StringComparison.Ordinal))
        {
            await foreach (var stack in dvt.WatchCallStacksAsync(tid, process, token))
            {
                Console.WriteLine($"{TimeText(stack.Timestamp, clock)} {(showTid ? stack.Thread + " " : "")}{stack.Process}({stack.ProcessId})");
                for (int i = 0; i < stack.Frames.Count; i++)
                {
                    var frame = stack.Frames[i];
                    var address = frame.ImageId.HasValue ? $"{frame.ImageId}:0x{frame.Offset:x16}" : $"0x{frame.Address:x16}";
                    Console.WriteLine($"{new string(' ', i)}{address}");
                }
                if (remaining > 0 && --remaining == 0) break;
            }
            return;
        }

        string[] supported = ["read", "write", "pread", "pwrite", "sys_close", "fsync", "lseek", "ftruncate"];
        var names = KdebugEvents.TraceNames().Where(e => e.Value.StartsWith("BSC_", StringComparison.Ordinal))
            .Where(e => supported.Contains(BaseName(e.Value[4..]))).ToDictionary(e => e.Key, e => e.Value[4..]);
        var selected = new HashSet<string>();
        foreach (var name in args.Values("--syscall"))
        {
            if (!names.ContainsValue(name)) throw new NotSupportedException($"No syscall decoder for {name}.");
            selected.Add(name);
            if (!name.EndsWith("_nocancel", StringComparison.Ordinal)) selected.Add(name + "_nocancel");
        }
        foreach (var name in args.Values("--event"))
        {
            if (!name.StartsWith("BSC_", StringComparison.Ordinal) || !names.ContainsValue(name[4..]))
                throw new NotSupportedException($"No event decoder for {name}.");
            selected.Add(name[4..]);
        }
        var include = args.Values("--match");
        var exclude = args.Values("--invert-match");
        var includeI = args.Values("--match-insensitive");
        var excludeI = args.Values("--invert-match-insensitive");
        var expressions = args.Values("--regex").Select(p => Pattern(p, false))
            .Concat(args.Values("--insensitive-regex").Select(p => Pattern(p, true))).ToArray();
        var starts = new Dictionary<ulong, KernelTraceEvent>();
        await foreach (var e in dvt.WatchKernelEventsAsync([], [0x040c], tid, token))
        {
            if (!names.TryGetValue(e.EventId, out var name) || (!args.Has("--bsc") && selected.Count > 0 && !selected.Contains(name))) continue;
            if (e.Qualifier == 1) { starts[e.Thread] = e; continue; }
            if (e.Qualifier != 2 || !starts.Remove(e.Thread, out var start) || start.EventId != e.EventId) continue;
            if (process != null && process != start.Process && process != start.Pid?.ToString(CultureInfo.InvariantCulture)) continue;
            var (fields, text) = Describe(name, start.Arguments, e.Arguments);
            string line = $"{TimeText(start.Timestamp, clock)} {(showTid ? start.Thread + " " : "")}{start.Process}({start.Pid}) {text}";
            if (include.Any(p => !line.Contains(p, StringComparison.Ordinal)) || exclude.Any(p => line.Contains(p, StringComparison.Ordinal))
                || includeI.Any(p => !line.Contains(p, StringComparison.OrdinalIgnoreCase)) || excludeI.Any(p => line.Contains(p, StringComparison.OrdinalIgnoreCase))
                || expressions.Length > 0 && !expressions.Any(p => p.IsMatch(line))) continue;
            if (args.Has("--json")) Program.Json(new { timestamp = start.Timestamp, time = clock?.ConvertTimestamp(start.Timestamp),
                tid = start.Thread, pid = start.Pid, process = start.Process ?? "", @event = "BSC_" + name, fields, text });
            else Console.WriteLine(line);
            if (remaining > 0 && --remaining == 0) break;
        }
    }

    private static Regex Pattern(string pattern, bool ignoreCase) => new(pattern,
        RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(1));

    private static string BaseName(string name) => name.EndsWith("_nocancel", StringComparison.Ordinal) ? name[..^9] : name;

    private static (Dictionary<string, object> Fields, string Text) Describe(string name, byte[] input, byte[] output)
    {
        ulong Arg(int i) => BinaryPrimitives.ReadUInt64LittleEndian(input.AsSpan(i * 8));
        ulong error = BinaryPrimitives.ReadUInt64LittleEndian(output);
        ulong returned = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(8));
        var fields = new Dictionary<string, object>();
        string op = BaseName(name);
        if (op == "sys_close") { op = "close"; name = name[4..]; }
        ulong fd = Arg(0);
        var args = new List<string> { fd.ToString(CultureInfo.InvariantCulture) };
        string result = "";
        if (op is "read" or "write" or "pread" or "pwrite")
        {
            fields["fd"] = fd; fields["address"] = Arg(1); fields["size"] = Arg(2);
            args.Add($"0x{Arg(1):x}"); args.Add(Arg(2).ToString(CultureInfo.InvariantCulture));
            if (op is "pread" or "pwrite") { fields["offset"] = Arg(3); args.Add($"0x{Arg(3):x}"); }
            result = $"count: {returned}";
        }
        else
        {
            fields[op == "close" ? "fd" : "fildes"] = fd;
            if (op == "ftruncate") { fields["length"] = Arg(1); args.Add(Arg(1).ToString(CultureInfo.InvariantCulture)); }
            if (op == "lseek")
            {
                fields["offset"] = unchecked((long)Arg(1)); fields["whence"] = Arg(2);
                args.Add(unchecked((long)Arg(1)).ToString(CultureInfo.InvariantCulture)); args.Add(Arg(2).ToString(CultureInfo.InvariantCulture));
                result = $"count: {unchecked((long)returned)}";
            }
        }
        if (op is not ("lseek" or "ftruncate")) fields["no_cancel"] = op != name;
        if (error != 0) result = $"errno: {unchecked((long)error)}";
        fields["result"] = result;
        return (fields, $"{name}({string.Join(", ", args)})" + (result.Length != 0 ? ", " + result : ""));
    }
}
