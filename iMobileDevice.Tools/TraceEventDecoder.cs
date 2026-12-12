namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Dvt;

// State belongs to one recording. Never join records across a dropped packet or a skipped interval.
internal sealed class TraceEventDecoder
{
    private static readonly Dictionary<string, string[]> Layouts = LoadLayouts();
    private readonly Dictionary<(ulong Thread, uint Code), KernelTraceEvent> starts = [];
    private readonly Dictionary<ulong, KernelTraceEvent> disk = [];
    private readonly Dictionary<(ulong Thread, uint Code), List<byte>> fragments = [];
    private readonly Dictionary<ulong, List<string>> paths = [];
    private readonly Dictionary<ulong, string> strings = [];
    private readonly Dictionary<ulong, ulong> imageAddresses = [];

    private static Dictionary<string, string[]> LoadLayouts()
    {
        using var reader = new StreamReader(typeof(TraceEventDecoder).Assembly.GetManifestResourceStream("KdebugFields.tsv")!);
        var layouts = new Dictionary<string, string[]>(StringComparer.Ordinal);
        while (reader.ReadLine() is string line)
        {
            if (line.StartsWith('#')) continue;
            var items = line.Split('\t');
            layouts.Add(items[0], items[1..]);
        }
        return layouts;
    }

    internal static string[]? Layout(string name) => Layouts.GetValueOrDefault(name);
    internal bool Full => starts.Count + disk.Count + fragments.Count + paths.Count + imageAddresses.Count > 65536;
    internal void Clear()
    {
        starts.Clear();
        disk.Clear();
        paths.Clear();
        fragments.Clear();
        strings.Clear();
        imageAddresses.Clear();
    }

    internal sealed record Decoded(KernelTraceEvent Start, string Name, Dictionary<string, object> Fields, string Text);

    private static ulong Arg(byte[] data, int index) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(index * 8));
    internal Decoded? Feed(KernelTraceEvent current, string name)
    {
        var key = (current.Thread, current.EventId);
        var input = current.Arguments;
        var start = current;
        byte[]? output = null;
        bool syscall = name.StartsWith("BSC_", StringComparison.Ordinal);
        bool diskIo = current.EventId >> 16 == 0x0302;
        bool str = name.StartsWith("TRACE_STRING_", StringComparison.Ordinal) || name == "VFS_LOOKUP";
        if (diskIo)
        {
            // Completion may arrive on a different thread. DKIO_DONE is bit 0 of the code.
            if ((current.EventId & 4) == 0) { disk[Arg(input, 0)] = current; return null; }
            output = input;
            if (disk.Remove(Arg(input, 0), out var request)) start = request;
            if (name.EndsWith("Done", StringComparison.Ordinal)) name = name[..^4];
        }
        else if (str)
        {
            if ((current.Qualifier & 1) != 0)
            {
                starts[key] = current;
                fragments[key] = [];
            }
            if (fragments.TryGetValue(key, out var bytes))
            {
                if (bytes.Count > 4096) { fragments.Remove(key); starts.Remove(key); return null; }
                bytes.AddRange(input);
                if ((current.Qualifier & 2) == 0) return null;
                fragments.Remove(key);
                if (!starts.Remove(key, out var first)) return null;
                start = first;
                input = bytes.ToArray();
            }
            else if (name is "VFS_LOOKUP" or "TRACE_STRING_GLOBAL") return null;
        }
        else if (current.Qualifier == 1 && name is not ("BSC_exit" or "BSC_bsdthread_terminate"))
        {
            starts[key] = current;
            if (syscall) paths[current.Thread] = [];
            return null;
        }
        else if (current.Qualifier == 2)
        {
            if (!starts.Remove(key, out var first)) return null;
            start = first;
            output = input;
        }
        if (!str) input = start.Arguments;
        if (syscall && output != null)
        {
            var (data, text) = TraceProfileCommands.Describe(name[4..], input, output);
            if (paths.Remove(start.Thread, out var found) && found.Count > 0)
            {
                data["paths"] = found;
                text += $" paths={JsonSerializer.Serialize(found)}";
            }
            return new(start, name, data, text);
        }

        var fields = new Dictionary<string, object>();
        string[]? labels = Layout(name);
        if (name.EndsWith("_Exc_ARM", StringComparison.Ordinal)) labels = ["esr", "far", "pc"];
        if (labels != null)
        {
            for (int i = 0; i < labels.Length; i++)
            {
                var data = i < 4 ? input : output;
                if (data != null && labels[i] != "-") fields[labels[i]] = Arg(data, i % 4);
            }
        }
        if (str)
        {
            int offset = name switch { "VFS_LOOKUP" => 8, "TRACE_STRING_GLOBAL" => 16, _ => 0 };
            string value = Encoding.UTF8.GetString(input.AsSpan(offset)).Replace("\0", "");
            if (name == "VFS_LOOKUP")
            {
                fields["vnode"] = Arg(input, 0);
                fields["path"] = value;
                if (paths.TryGetValue(start.Thread, out var list) && list.Count < 8) list.Add(value);
            }
            else
            {
                fields["text"] = value;
                if (name == "TRACE_STRING_GLOBAL")
                {
                    fields["debugId"] = Arg(input, 0);
                    fields["stringId"] = Arg(input, 1);
                    if (strings.Count >= 4096) strings.Clear();
                    strings[Arg(input, 1)] = value;
                }
            }
        }
        else if (diskIo)
        {
            fields["buffer"] = Arg(input, 0);
            if (start != current)
            {
                fields["device"] = Arg(input, 1) & uint.MaxValue;
                fields["block"] = Arg(input, 2);
                fields["size"] = Arg(input, 3);
            }
            fields["vnode"] = Arg(output!, 1);
            fields["residual"] = Arg(output!, 2);
            fields["error"] = Arg(output!, 3);
        }
        else if (name.StartsWith("DYLD_uuid_", StringComparison.Ordinal))
        {
            if (name.EndsWith("_a", StringComparison.Ordinal))
            {
                fields["uuid"] = new Guid(input.AsSpan(0, 16), bigEndian: true);
                fields["loadAddress"] = imageAddresses[start.Thread] = Arg(input, 2);
                fields["fsid"] = Arg(input, 3);
            }
            else
            {
                fields["object"] = Arg(input, 0) & uint.MaxValue;
                fields["generation"] = Arg(input, 0) >> 32;
                fields["pathId"] = Arg(input, 1);
                if (imageAddresses.Remove(start.Thread, out var address)) fields["loadAddress"] = address;
            }
        }
        else if (name.StartsWith("RealFaultAddress", StringComparison.Ordinal))
        {
            fields["vaddr"] = Arg(input, 0);
            fields["userTag"] = Arg(input, 1) >> 16;
            fields["protection"] = (Arg(input, 1) >> 8) & 255;
            fields["faultType"] = Arg(input, 1) & 255;
            fields["offset"] = Arg(input, 2);
            fields["pid"] = Arg(input, 3);
        }
        if (fields.GetValueOrDefault("pathId") is ulong path && strings.TryGetValue(path, out var image)) fields["path"] = image;
        if (fields.GetValueOrDefault("symbolId") is ulong symbol && strings.TryGetValue(symbol, out var label)) fields["symbol"] = label;
        bool rawOnly = fields.Count == 0 && !name.StartsWith("DBG_DYLD_TIMING_", StringComparison.Ordinal);
        if (current.Timestamp >= start.Timestamp && output != null) fields["durationTicks"] = current.Timestamp - start.Timestamp;
        static string Value(object value) => value is ulong number ? $"0x{number:x}" : JsonSerializer.Serialize(value);
        string description = string.Join(", ", fields.Select(p => $"{p.Key}={Value(p.Value)}"));
        static ulong[] Values(byte[] data) => [Arg(data, 0), Arg(data, 1), Arg(data, 2), Arg(data, 3)];
        var raw = Values(input);
        fields["arguments"] = raw;
        if (output != null) fields["output"] = Values(output);
        if (rawOnly)
            description = string.Join(", ", raw.Select(x => $"0x{x:x}")) + (output == null ? "" : " -> " + string.Join(", ", Values(output).Select(x => $"0x{x:x}")));
        return new(start, name, fields, $"{name}({description})");
    }
}
