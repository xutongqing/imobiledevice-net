namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Dvt;

internal static class TraceProfileCommands
{
    private static TraceSymbols LoadSymbols(Arguments args) => new(args.Value("--symbols"),
        args.Value("--cache-slide") is string hex ? Convert.ToUInt64(hex, 16) : null);

    internal static async Task StackshotAsync(Arguments args, DvtClient dvt, CancellationToken token)
    {
        var snapshot = await dvt.CaptureStackshotAsync(token);
        LoadSymbols(args).Annotate(snapshot, args.Value("--process"));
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
                    foreach (var frame in frames.OfType<Dictionary<string, object?>>()) Console.WriteLine($"      0x{frame["lr"]:x} {frame.GetValueOrDefault("symbol")}");
                }
            }
        }
    }

    internal static string TimeText(ulong ticks, KernelTraceClock? clock, DateTimeOffset? wall = null) =>
        (wall ?? clock?.ConvertTimestamp(ticks))?.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) ?? ticks.ToString(CultureInfo.InvariantCulture);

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
            var symbols = LoadSymbols(args);
            await foreach (var stack in dvt.WatchCallStacksAsync(tid, process, token))
            {
                Console.WriteLine($"{TimeText(stack.Timestamp, clock, stack.WallTime)} {(showTid ? stack.Thread + " " : "")}{stack.Process}({stack.ProcessId})");
                for (int i = 0; i < stack.Frames.Count; i++)
                {
                    var frame = stack.Frames[i];
                    var address = frame.ImageId.HasValue ? $"{frame.ImageId}:0x{frame.Offset:x16}" : $"0x{frame.Address:x16}";
                    Console.WriteLine($"{new string(' ', i)}{address} {symbols.Resolve(frame)}");
                }
                if (remaining > 0 && --remaining == 0) break;
            }
            return;
        }

        var names = KdebugEvents.TraceNames();
        var catalog = names.Values.ToHashSet(StringComparer.Ordinal);
        var selected = new HashSet<string>();
        foreach (var name in args.Values("--syscall"))
        {
            var matches = new[] { "BSC_" + name, "BSC_" + name + "_nocancel", "BSC_" + name + "_dprotected_np" }.Where(catalog.Contains).ToArray();
            if (matches.Length == 0) throw new ArgumentException($"Unknown syscall {name}.");
            selected.UnionWith(matches);
        }
        foreach (var name in args.Values("--event"))
        {
            if (!catalog.Contains(name)) throw new ArgumentException($"Unknown event {name}.");
            selected.Add(name);
        }
        bool bsc = selected.Count == 0 || args.Has("--bsc");
        bool color = args.Toggle("--color", !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") == null);
        var classes = names.Where(x => selected.Contains(x.Value)).Select(x => (int)(x.Key >> 16)).ToHashSet();
        if (bsc) classes.Add(0x040c);
        classes.Add(0x0702);
        var include = args.Values("--match");
        var exclude = args.Values("--invert-match");
        var includeI = args.Values("--match-insensitive");
        var excludeI = args.Values("--invert-match-insensitive");
        var expressions = args.Values("--regex").Select(p => Pattern(p, false))
            .Concat(args.Values("--insensitive-regex").Select(p => Pattern(p, true))).ToArray();
        double? maxLag = args.Value("--max-lag") is string limit ? double.Parse(limit, CultureInfo.InvariantCulture) : null;
        if (maxLag.HasValue && (!double.IsFinite(maxLag.Value) || maxLag <= 0)) throw new ArgumentOutOfRangeException("--max-lag");
        bool skip = args.Toggle("--skip-behind", true);
        long skipped = 0;
        var starts = new Dictionary<(ulong, uint), KernelTraceEvent>();
        await foreach (var e in dvt.WatchKernelEventsAsync([], classes, null, token))
        {
            if (maxLag.HasValue)
            {
                var stamp = e.WallTime ?? clock?.ConvertTimestamp(e.Timestamp) ?? throw new IOException("Cannot measure lag without a trace clock.");
                double lag = (DateTimeOffset.UtcNow - stamp).TotalSeconds;
                if (lag > maxLag.Value)
                {
                    if (!skip) throw new IOException($"Trace stream is {lag:F1}s behind.");
                    if (skipped++ == 0) starts.Clear();
                    continue;
                }
                if (skipped > 0) { Console.Error.WriteLine($"Skipped {skipped} late events."); skipped = 0; }
            }
            if (e.EventId == 0x07020008 || starts.Count > 65536)
            {
                starts.Clear();
                Console.Error.WriteLine("Trace gap. Discarded unfinished events.");
                if (e.EventId == 0x07020008) continue;
            }
            if (tid.HasValue && tid != e.Thread || !names.TryGetValue(e.EventId, out var name)) continue;
            bool syscall = name.StartsWith("BSC_", StringComparison.Ordinal);
            if (!(bsc && syscall) && !selected.Contains(name)) continue;
            var key = (e.Thread, e.EventId);
            if (e.Qualifier == 1) { starts[key] = e; continue; }
            KernelTraceEvent start = e;
            if (e.Qualifier == 2)
            {
                if (!starts.Remove(key, out var entered)) continue;
                start = entered;
            }
            if (process != null && process != start.Process && process != start.Pid?.ToString(CultureInfo.InvariantCulture)) continue;
            var (fields, text) = syscall && e.Qualifier == 2 ? Describe(name[4..], start.Arguments, e.Arguments)
                : DescribeEvent(name, start.Arguments, e.Qualifier == 2 ? e.Arguments : null);
            string line = $"{TimeText(start.Timestamp, clock, start.WallTime)} {(showTid ? start.Thread + " " : "")}{start.Process}({start.Pid}) {text}";
            if (include.Any(p => !line.Contains(p, StringComparison.Ordinal)) || exclude.Any(p => line.Contains(p, StringComparison.Ordinal))
                || includeI.Any(p => !line.Contains(p, StringComparison.OrdinalIgnoreCase)) || excludeI.Any(p => line.Contains(p, StringComparison.OrdinalIgnoreCase))
                || expressions.Length > 0 && !expressions.Any(p => p.IsMatch(line))) continue;
            if (args.Has("--json")) Program.Json(new { timestamp = start.Timestamp, time = start.WallTime ?? clock?.ConvertTimestamp(start.Timestamp),
                tid = start.Thread, pid = start.Pid, process = start.Process ?? "", @event = name, fields, text });
            else Console.WriteLine(color ? $"\u001b[36m{line[..^text.Length]}\u001b[0m{text}" : line);
            if (remaining > 0 && --remaining == 0) break;
        }
    }

    private static Regex Pattern(string pattern, bool ignoreCase) => new(pattern,
        RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(1));

    private static string BaseName(string name) => name.EndsWith("_nocancel", StringComparison.Ordinal) ? name[..^9] : name;

    private static (Dictionary<string, object> Fields, string Text) DescribeEvent(string name, byte[] input, byte[]? output)
    {
        static ulong[] Values(byte[] data) => Enumerable.Range(0, 4).Select(i => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8 * i))).ToArray();
        static string Format(ulong[] values) => string.Join(", ", values.Select(v => $"0x{v:x}"));
        var args = Values(input);
        var fields = new Dictionary<string, object> { ["arguments"] = args };
        string text = $"{name}({Format(args)})";
        if (output != null)
        {
            var result = Values(output);
            fields["output"] = result;
            text += $" -> {Format(result)}";
        }
        return (fields, text);
    }

    internal static (Dictionary<string, object> Fields, string Text) Describe(string name, byte[] input, byte[] output)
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
        else if (op is "close" or "lseek" or "ftruncate" or "fsync")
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
        else
        {
            string[] labels = op switch
            {
                "open" => ["path", "flags", "mode"], "openat" => ["fd", "path", "flags", "mode"],
                "socket" => ["domain", "type", "protocol"], "bind" or "connect" => ["fd", "address", "length"],
                "listen" => ["fd", "backlog"], "accept" => ["fd", "address", "lengthPointer"],
                "kill" => ["pid", "signal"], "dup" => ["fd"], "dup2" => ["fd", "newFd"],
                "getpid" or "getppid" or "fork" => [], "ioctl" => ["fd", "request", "data"],
                _ => ["arg1", "arg2", "arg3", "arg4"]
            };
            args.Clear();
            for (int i = 0; i < labels.Length; i++)
            {
                fields[labels[i]] = Arg(i);
                args.Add($"{labels[i]}=0x{Arg(i):x}");
            }
            fields["errno"] = error;
            fields["return"] = unchecked((long)returned);
            result = $"return: {unchecked((long)returned)}";
        }
        if (op is not ("lseek" or "ftruncate")) fields["no_cancel"] = op != name;
        if (error != 0) result = $"errno: {unchecked((long)error)}";
        fields["result"] = result;
        return (fields, $"{name}({string.Join(", ", args)})" + (result.Length != 0 ? ", " + result : ""));
    }
}
