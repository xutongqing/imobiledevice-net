namespace iMobileDevice.Managed.Services;

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed record CrashFrame(Guid? ImageId, string? Image, ulong Offset, bool Kernel, string? Symbol)
{
    public ulong? UnslidAddress { get; init; }
}
public sealed record CrashThread(string Id, bool Running, IReadOnlyList<CrashFrame> Frames);
public sealed record CrashProcess(string Pid, string Name, IReadOnlyList<CrashThread> Threads);

/// <summary>Selected process stacks without the raw device report.</summary>
public sealed record CrashAnalysis(string? FileName, string? BugType, string? Product, string? Build, IReadOnlyList<CrashProcess> Processes)
{
    public string? ExceptionType { get; init; }
    public string? TerminationReason { get; init; }
    public string? Panic { get; init; }

    public static CrashAnalysis Parse(IpsCrashReport report, IEnumerable<string>? processes = null, bool running = false, bool all = false)
    {
        var requested = new HashSet<string>(processes ?? [], StringComparer.Ordinal);
        var found = new List<CrashProcess>();
        string? product = null, build = report.OsVersion, panic = null;
        bool Include(string pid, string name) => requested.Count == 0 || requested.Contains(name) || requested.Contains(pid);

        void Add(string pid, string name, IEnumerable<CrashThread> threads)
        {
            if (!Include(pid, name)) return;
            var subset = threads.Where(t => !running || t.Running).ToArray();
            if (!running || subset.Length > 0) found.Add(new(pid, name, subset));
        }

        var text = report.RawText.TrimStart();
        if (text.StartsWith('{'))
        {
            int line = text.IndexOf('\n');
            if (line > 0 && text[..line].TrimEnd().EndsWith('}')) text = text[(line + 1)..].TrimStart();
        }
        if (text.StartsWith('{'))
        {
            using var document = JsonDocument.Parse(text);
            var body = document.RootElement;
            panic = String(body, "panicString")?.Split('\n', 2)[0];
            product = String(body, "product") ?? String(body, "modelCode");
            build = String(Prop(body, "osVersion"), "build") ?? String(body, "build") ?? build;
            if (Prop(body, "stackshot") is { ValueKind: JsonValueKind.Object } nested) body = nested;
            var images = Prop(body, "binaryImages");
            if (images.ValueKind != JsonValueKind.Array) images = Prop(body, "usedImages");
            if (Prop(body, "processByPid") is { ValueKind: JsonValueKind.Object } map)
            {
                foreach (var p in map.EnumerateObject()) ReadProcess(p.Value, p.Name);
            }
            else if (Prop(body, "processes") is { ValueKind: JsonValueKind.Array } list)
            {
                foreach (var p in list.EnumerateArray()) ReadProcess(p, String(p, "pid") ?? "");
            }
            else ReadProcess(body, String(body, "pid") ?? report.Pid?.ToString() ?? "");

            void ReadProcess(JsonElement p, string pid)
            {
                string name = String(p, "procname") ?? String(p, "procName") ?? String(p, "name") ?? report.AppName ?? "";
                if (!Include(pid, name)) return;
                var threads = new List<CrashThread>();
                if (Prop(p, "threadById") is { ValueKind: JsonValueKind.Object } byId)
                    foreach (var t in byId.EnumerateObject()) ReadThread(t.Value, t.Name);
                if (Prop(p, "threads") is { ValueKind: JsonValueKind.Array } array)
                {
                    int index = 0;
                    foreach (var t in array.EnumerateArray())
                    {
                        if (all || running || requested.Count != 0 || report.FaultingThread == null || report.FaultingThread == index)
                            ReadThread(t, String(t, "id") ?? index.ToString());
                        index++;
                    }
                }
                Add(pid, name, threads);

                void ReadThread(JsonElement t, string id)
                {
                    var state = Prop(t, "state");
                    bool onCpu = Prop(t, "running").ValueKind == JsonValueKind.True || state.ToString() is "TH_RUN" or "running" ||
                        state.ValueKind == JsonValueKind.Array && state.EnumerateArray().Any(s => s.ToString() == "TH_RUN");
                    var frames = new List<CrashFrame>();
                    foreach (var kind in new[] { "kernelFrames", "userFrames", "frames" })
                    {
                        if (Prop(t, kind) is not { ValueKind: JsonValueKind.Array } stack) continue;
                        foreach (var frame in stack.EnumerateArray())
                        {
                            bool pair = frame.ValueKind == JsonValueKind.Array;
                            var index = pair ? At(frame, 0) : Prop(frame, "imageIndex");
                            var offset = pair ? At(frame, 1) : Prop(frame, "imageOffset");
                            if (!ulong.TryParse(offset.ToString(), out var delta)) continue;
                            var image = int.TryParse(index.ToString(), out int idx) ? At(images, idx) : default;
                            var type = At(image, 2).ToString();
                            string imageId = String(image, "uuid") ?? At(image, 0).ToString();
                            string? symbol = String(frame, "symbol");
                            if (symbol != null && String(frame, "symbolLocation") is string location) symbol += " + " + location;
                            var known = Guid.TryParse(imageId, out Guid uuid) && uuid != Guid.Empty;
                            ulong? address = type == "U" && ulong.TryParse(At(image, 1).ToString(), out ulong start) && start <= ulong.MaxValue - delta
                                ? start + delta : null;
                            frames.Add(new CrashFrame(known ? uuid : null, String(image, "name") ?? String(image, "path"), delta,
                                kind == "kernelFrames" || type is "K" or "T" or "U", symbol) { UnslidAddress = address });
                        }
                    }
                    threads.Add(new(id, onCpu, frames));
                }
            }
        }
        else
        {
            if (text.StartsWith("panic(", StringComparison.OrdinalIgnoreCase)) panic = text.Split('\n', 2)[0];
            foreach (var process in ReadText(text, report)) Add(process.Pid, process.Name, process.Threads);
        }
        if (requested.Count > 0 && !found.Any() && !running) throw new ArgumentException("No matching process in crash report.");
        if (build != null && Regex.Match(build, @"\(([^)]+)\)\s*$", RegexOptions.NonBacktracking) is { Success: true } match)
            build = match.Groups[1].Value;
        return new(report.FileName, report.BugType, product, build, found)
        { ExceptionType = report.ExceptionType, TerminationReason = report.TerminationReason, Panic = panic };
    }

    private static JsonElement Prop(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : default;
    private static string? String(JsonElement value, string key) =>
        Prop(value, key) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } child ? child.ToString() : null;
    private static JsonElement At(JsonElement value, int index) =>
        value.ValueKind == JsonValueKind.Array && index >= 0 && index < value.GetArrayLength() ? value[index] : default;

    private static IEnumerable<CrashProcess> ReadText(string text, IpsCrashReport report)
    {
        var process = new Regex(@"^Process:\s+(.+?)\s+\[(\d+)\]", RegexOptions.NonBacktracking);
        var thread = new Regex(@"^Thread\s+(\w+)", RegexOptions.NonBacktracking);
        var frame = new Regex(@"^[\s+!|]*\d+\s+(.+)", RegexOptions.NonBacktracking);
        string pid = report.Pid?.ToString() ?? "", name = report.AppName ?? "";
        var threads = new List<CrashThread>();
        List<CrashFrame>? frames = null;
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            if (process.Match(line) is { Success: true } p)
            {
                if (threads.Count != 0) yield return new(pid, name, threads);
                threads = [];
                frames = null;
                name = p.Groups[1].Value; pid = p.Groups[2].Value;
            }
            else if (thread.Match(line.TrimStart()) is { Success: true } t)
            {
                frames = [];
                threads.Add(new(t.Groups[1].Value, line.Contains("running", StringComparison.OrdinalIgnoreCase), frames));
            }
            else if (frames != null && frame.Match(line) is { Success: true } f)
            {
                var parts = f.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                ulong address = 0;
                if (parts.Length > 1 && parts[1].StartsWith("0x"))
                    ulong.TryParse(parts[1].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
                frames.Add(new(null, parts.FirstOrDefault(), address, false, f.Groups[1].Value));
                if (line.Contains("running", StringComparison.OrdinalIgnoreCase)) threads[^1] = threads[^1] with { Running = true };
            }
        }
        yield return new(pid, name, threads);
    }
}
