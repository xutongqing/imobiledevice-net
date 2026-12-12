namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed partial class DvtClient
{
    /// <summary>Captures a kernel stackshot and decodes the task, thread, image and stack-frame records.</summary>
    public async Task<Map> CaptureStackshotAsync(CancellationToken token = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await foreach (var block in ReadTraceBlocksAsync([], [], true, timeout.Token, stackshotOnly: true).ConfigureAwait(false))
                    return StackshotReader.Decode(block);
                throw new EndOfStreamException("Instruments closed before sending a stackshot.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException("Instruments did not send a stackshot within ten seconds."); }
            catch (IOException e) when (attempt < 5 && e.Message.Contains("could not lock kperf", StringComparison.OrdinalIgnoreCase))
            { await Task.Delay(500, token).ConfigureAwait(false); }
        }
    }
}

internal static class StackshotReader
{
    internal static Map Decode(ReadOnlySpan<byte> data)
    {
        Map root = new();
        var containers = new Stack<(ulong Id, Map Items)>();
        containers.Push((0, root));
        if (data.Length < 16 || U32(data) != 0x59a25807) throw new InvalidDataException("Invalid stackshot header.");
        while (data.Length >= 16)
        {
            uint type = U32(data), size = U32(data[4..]);
            ulong flags = U64(data[8..]);
            data = data[16..];
            if (size > data.Length) throw new InvalidDataException("Truncated stackshot item.");
            var item = data[..(int)size];
            data = data[(int)size..];
            var current = containers.Peek().Items;
            switch (type)
            {
                case 0x59a25807: break;
                case 0xf19158ed:
                    if (containers.Count != 1) throw new InvalidDataException("Unclosed stackshot container.");
                    return root;
                case 0x13:
                    string group = U32(item) switch { 0x903 => "task_snapshots", 0x904 => "thread_snapshots", 0x942 => "container_sharedcache",
                        0x949 => "container_exclaves", 0x94a => "exclave_scresult", 0x94c => "exclave_ipc_stack_entry",
                        0x94f => "exclave_address_space", 0x952 => "exclave_text_layout", _ => "unknown" };
                    if (!current.TryGetValue(group, out var collection)) current[group] = collection = new Map();
                    var child = new Map();
                    ((Map)collection!)[flags.ToString(CultureInfo.InvariantCulture)] = child;
                    containers.Push((flags, child)); break;
                case 0x14:
                    if (containers.Count == 1 || containers.Pop().Id != flags) throw new InvalidDataException("Mismatched stackshot container.");
                    break;
                case 2 or 3:
                    if (item.Length < (type == 2 ? 36 : 40)) throw new InvalidDataException("Truncated stackshot description.");
                    current[Text(item[..32])] = type == 2 ? U32(item[32..]) : U64(item[32..]); break;
                case >= 0x20 and <= 0x2f:
                    uint kind = (uint)(flags >> 32), count = (uint)flags;
                    if (Name(kind) is not string name) break;
                    int usable = item.Length - (int)(type & 15);
                    if (usable < 0 || count > usable || count != 0 && usable % count != 0) throw new InvalidDataException("Invalid stackshot array.");
                    int stride = count == 0 ? 0 : usable / (int)count;
                    var elements = new object?[count];
                    for (int i = 0; i < elements.Length; i++) elements[i] = Value(kind, item.Slice(i * stride, stride));
                    current[name] = elements;
                    break;
                default:
                    if (Name(type) is string key) current[key] = Value(type, item);
                    break;
            }
        }
        throw new InvalidDataException("Stackshot ended before the end marker.");
    }

    private static string? Name(uint kind) => kind switch
    {
        0x31 => "dyld_load_info", 0x32 => "mach_timebase_info", 0x33 => "mach_absolute_time", 0x35 => "usecs_since_epoch",
        0x905 => "task_snapshot", 0x906 => "thread_snapshot", 0x907 => "donating_pids", 0x908 => "shared_cache_dyld_load_info",
        0x909 => "pth_name", 0x90a or 0x90b => "kernel_stack_frames", 0x90c or 0x90d => "user_stack_frames",
        0x912 => "delta_since_timestamp", 0x917 => "nonrunnable_tids", 0x918 => "nonrunnable_tasks",
         0x90e => "boot_args", 0x90f => "osversion", 0x910 => "kernel_page_size", 0x911 => "jetsam_level",
        0x913 or 0x914 => "kernel_stack_frames", 0x915 or 0x916 => "user_stack_frames", 0x919 => "cpu_times", 0x91a => "stackshot_duration",
        0x91c => "kernelcache_load_info", 0x91f => "thread_group", 0x921 => "jetsam_coalition", 0x922 => "thread_policy_version",
        0x928 => "dispatch_queue_label", 0x92a => "task_cpu_architecture", 0x92e => "dyld_load_info_text_exec", 0x933 => "user_async_stack_lr",
        _ => null
    };

    private static object Value(uint type, ReadOnlySpan<byte> raw)
    {
        var r = new Fields(raw);
        var map = new Map();
        switch (type)
        {
            case 0x905:
                r.Longs(map, ["ts_unique_pid", "ts_ss_flags", "ts_user_time_in_terminated_thre", "ts_system_time_in_terminated_th",
                    "ts_p_start_sec", "ts_task_size", "ts_max_resident_size"]);
                r.Ints(map, ["ts_suspend_count", "ts_faults", "ts_pageins", "ts_cow_faults", "ts_was_throttled", "ts_did_throttle", "ts_latency_qos"]);
                map["ts_pid"] = unchecked((int)U32(r.Take(4))); map["ts_p_comm"] = Text(r.Take(32)); break;
            case 0x906:
                r.Longs(map, ["ths_thread_id", "ths_wait_event", "ths_continuation", "ths_total_syscalls", "ths_voucher_identifier", "ths_dqserialnum",
                    "ths_user_time", "ths_sys_time", "ths_ss_flags", "ths_last_run_time", "ths_last_made_runnable_time"]);
                r.Ints(map, ["ths_state", "ths_sched_flags"]);
                map["ths_base_priority"] = BinaryPrimitives.ReadInt16LittleEndian(r.Take(2));
                map["ths_sched_priority"] = BinaryPrimitives.ReadInt16LittleEndian(r.Take(2));
                foreach (var key in new[] { "ths_eqos", "ths_rqos", "ths_rqos_override", "ths_io_tier" }) map[key] = r.Take(1)[0];
                r.Longs(map, ["ths_thread_t", "ths_requested_policy", "ths_effective_policy"]); break;
            case 0x31 or 0x908 or 0x91c or 0x92e:
                map["imageLoadAddress"] = U64(r.Take(8)); map["imageUUID"] = new Guid(r.Take(16), bigEndian: true);
                if (type == 0x908 && raw.Length >= 32) map["imageSlidBaseAddress"] = U64(r.Take(8));
                break;
            case 0x32: r.Ints(map, ["numer", "denom"]); break;
            case 0x90a or 0x90c: map["lr"] = (ulong)U32(r.Take(4)); map["fp"] = (ulong)U32(r.Take(4)); break;
            case 0x90b or 0x90d: map["lr"] = U64(r.Take(8)); map["fp"] = U64(r.Take(8)); break;
            case 0x913 or 0x915: map["lr"] = (ulong)U32(raw); break;
            case 0x914 or 0x916 or 0x933: map["lr"] = U64(raw); break;
            case 0x919: r.Longs(map, ["user_usec", "system_usec", "runnable_usec"]); break;
            case 0x91a: r.Longs(map, ["stackshot_duration", "stackshot_duration_outer"]); break;
            case 0x92a: map["cputype"] = unchecked((int)U32(r.Take(4))); map["cpusubtype"] = unchecked((int)U32(r.Take(4))); break;
            case 0x907: return unchecked((int)U32(raw));
            case 0x909 or 0x90e or 0x90f or 0x928: return Text(raw);
            case 0x910 or 0x911 or 0x922: return U32(raw);
            default: return U64(raw);
        }
        return map;
    }

    private ref struct Fields(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        public ReadOnlySpan<byte> Take(int n)
        {
            if (remaining.Length < n) throw new InvalidDataException("Truncated stackshot field.");
            var field = remaining[..n]; remaining = remaining[n..]; return field;
        }
        public void Longs(Map map, string[] names) { foreach (var key in names) map[key] = U64(Take(8)); }
        public void Ints(Map map, string[] names) { foreach (var key in names) map[key] = U32(Take(4)); }
    }
    private static uint U32(ReadOnlySpan<byte> bytes) => bytes.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : throw new InvalidDataException("Missing stackshot word.");
    private static ulong U64(ReadOnlySpan<byte> bytes) => bytes.Length >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : throw new InvalidDataException("Missing stackshot word.");
    private static string Text(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? bytes[..end] : bytes);
    }
}
