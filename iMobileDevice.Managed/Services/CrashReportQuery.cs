namespace iMobileDevice.Managed.Services;

using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed class CrashReportQuery
{
    internal bool Raw, Running, All;
    internal string? Symbols, KernelCache, Signatures, Server;
    internal int Count = 1;
    internal IReadOnlyList<string> Processes = [];
    internal IReadOnlyList<Regex> Patterns = [];

    internal static (CrashReportQuery Query, string? Path) FromShell(IEnumerable<string> words, bool latest)
    {
        var query = new CrashReportQuery();
        var names = new List<string>();
        var patterns = new List<Regex>();
        string? path = null;
        using var args = words.GetEnumerator();
        while (args.MoveNext())
        {
            var value = args.Current;
            var pair = value.StartsWith('-') ? value.Split('=', 2) : [value];
            string Take() => pair.Length == 2 ? pair[1] : args.MoveNext() ? args.Current :
                throw new ArgumentException($"Missing value for {pair[0]}.");
            switch (pair[0])
            {
                case "-p" or "--process": names.Add(Take()); break;
                case "-r" or "--running" when pair.Length == 1: query.Running = true; break;
                case "-a" or "--all" when pair.Length == 1: query.All = true; break;
                case "--raw" when pair.Length == 1: query.Raw = true; break;
                case "--symbols": query.Symbols = Take(); break;
                case "--kernelcache": query.KernelCache = Take(); break;
                case "--kernel-signatures": query.Signatures = Take(); break;
                case "--symbol-server": query.Server = Take(); break;
                case "-n" or "--count" when latest: query.Count = int.Parse(Take()); break;
                case "-m" or "-mi" or "--match" or "--match-insensitive" when latest:
                    var flags = pair[0] is "-mi" or "--match-insensitive" ? RegexOptions.IgnoreCase : RegexOptions.None;
                    patterns.Add(new Regex(Take(), RegexOptions.CultureInvariant | flags, TimeSpan.FromSeconds(1)));
                    break;
                default:
                    if (path != null || value.StartsWith('-')) throw new ArgumentException($"Unexpected argument {value}.");
                    path = value;
                    break;
            }
        }
        if (!latest && path == null) throw new ArgumentException("Expected a report path.");
        query.Processes = names;
        query.Patterns = patterns;
        return (query, path);
    }

    internal async Task<string> FormatAsync(IpsCrashReport report, CancellationToken token)
    {
        if (Raw)
        {
            if (Running || All || Processes.Count != 0 || Symbols != null || KernelCache != null || Signatures != null || Server != null)
                throw new ArgumentException("--raw cannot be combined with analysis options.");
            return JsonSerializer.Serialize(report);
        }
        var analysis = CrashAnalysis.Parse(report, Processes, Running, All);
        return JsonSerializer.Serialize(await analysis.SymbolicateAsync(Symbols, KernelCache, Signatures,
            Server == null ? null : new Uri(Server), token).ConfigureAwait(false));
    }

    internal async Task RenderAsync(CrashReportsClient client, string path, bool latest, TextWriter output, CancellationToken token)
    {
        if (Count < 1) throw new ArgumentOutOfRangeException("--count");
        IEnumerable<string> paths = [path];
        if (latest)
        {
            var entries = await client.ListAsync(path, true, token).ConfigureAwait(false);
            paths = entries.Where(e => e.IsRegularFile && CrashReportsClient.IsCrashReportFile(e.Name)
                    && Patterns.All(p => p.IsMatch(e.Name)))
                .OrderByDescending(e => e.Info.ModifyTime).ThenByDescending(e => e.Path, StringComparer.Ordinal)
                .Take(Count).Select(e => e.Path);
        }
        foreach (var file in paths)
        {
            var report = await client.ParseReportAsync(file, token).ConfigureAwait(false);
            await output.WriteLineAsync(await FormatAsync(report, token).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }
}
