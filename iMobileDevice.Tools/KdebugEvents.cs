namespace iMobileDevice.Tools;

using System.Globalization;
using System.IO.Compression;

internal static class KdebugEvents
{
    private sealed record Event(uint Code, string Name, bool Decoded, string[] Groups);

    private static List<Event> LoadCatalog()
    {
        // Trace codes, decoder membership and groups from pykdebugparser 1.10.0 (MIT).
        using var resource = typeof(KdebugEvents).Assembly.GetManifestResourceStream("KdebugEvents.tsv.gz")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var catalog = new List<Event>();
        while (reader.ReadLine() is string line)
        {
            var fields = line.Split('\t');
            catalog.Add(new(uint.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture), fields[1], fields[2] == "1",
                fields[3].Split(',', StringSplitOptions.RemoveEmptyEntries)));
        }
        return catalog;
    }

    internal static Dictionary<ulong, string> TraceNames() => LoadCatalog().ToDictionary(e => (ulong)e.Code, e => e.Name);

    private static readonly Lazy<Dictionary<ulong, string>> Catalog = new(TraceNames);

    internal static string? SandboxArgument(string operation, string argument)
    {
        if (operation != "syscall" || !uint.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ||
            id > 0x3fff || !Catalog.Value.TryGetValue(0x040c0000u | (id << 2), out var name) ||
            !name.StartsWith("BSC_", StringComparison.Ordinal)) return null;
        return name[4..];
    }

    internal static string[] ResolveSyscall(string name, ISet<string> catalog)
    {
        var stems = name.StartsWith("sys_", StringComparison.Ordinal) ? new[] { name } : [name, "sys_" + name];
        var matches = stems.SelectMany(stem => new[] { "BSC_" + stem, "BSC_" + stem + "_nocancel", "BSC_" + stem + "_dprotected_np" })
            .Where(catalog.Contains).ToArray();
        return matches.Length > 0 ? matches : throw new ArgumentException($"Unknown syscall: {name}");
    }

    internal static void List(Arguments args)
    {
        var catalog = LoadCatalog();
        var byName = catalog.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in args.Values("--event"))
        {
            if (!byName.Contains(name)) throw new ArgumentException($"Unknown event: {name}");
            selected.Add(name);
        }
        foreach (string syscall in args.Values("--syscall")) selected.UnionWith(ResolveSyscall(syscall, byName));
        var classes = args.Values("--class-filters").Select(Program.TraceFilter).ToHashSet();
        var subclasses = args.Values("--subclass-filters").Select(Program.TraceFilter).ToHashSet();
        if (args.Has("--dyld")) classes.Add(0x1f);
        if (args.Has("--bsc")) subclasses.Add(0x40c);
        var groups = new[] { "fs", "net", "proc", "io", "mem", "signal", "cred", "sync", "mach", "xpc", "dispatch", "runloop" }
            .Where(g => args.Has("--" + g)).ToHashSet();
        bool all = selected.Count == 0 && groups.Count == 0 && classes.Count == 0 && subclasses.Count == 0;
        foreach (string name in catalog.Where(e => all || selected.Contains(e.Name) || e.Groups.Any(groups.Contains) ||
                     (e.Decoded && (classes.Contains((int)(e.Code >> 24)) || subclasses.Contains((int)(e.Code >> 16)))))
                 .Select(e => e.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            if (args.Optional == null || name.Contains(args.Optional, StringComparison.OrdinalIgnoreCase)) Console.WriteLine(name);
    }
}
