using System.Globalization;
using iMobileDevice.Collect;
using iMobileDevice.Managed.Collection;

const string usage = """
    imobile-collect collect UDID OUTPUT [--afc /path]... [--apps] [--documents BUNDLE]... [--crashes] [--backup | --incremental-from PREVIOUS] [--observe SECONDS [--app BUNDLE]]
    imobile-collect verify OUTPUT
    imobile-collect timeline OUTPUT [--password-env NAME]
    """;
if (args is ["--help"] or ["-h"]) { Console.WriteLine(usage); return 0; }
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (args is ["verify", var root])
    {
        var result = await CollectionBundle.VerifyAsync(root, Console.Error.WriteLine, stop.Token);
        Console.WriteLine($"{result.CollectionStatus}: checked {result.CheckedFiles} files, {result.IntegrityErrors} integrity errors.");
        return result.IntegrityErrors > 0 ? 1 : result.CollectionStatus == "complete" ? 0 : 2;
    }
    if (args is ["timeline", _] or ["timeline", _, "--password-env", _])
    {
        string? password = args.Length == 4 ? Environment.GetEnvironmentVariable(args[3]) : null;
        return await Timeline.WriteAsync(args[1], Console.Out, Console.Error, password, stop.Token);
    }
    if (args is ["collect", var udid, var output, ..])
    {
        var options = new CollectionRequest(udid);
        var paths = new List<string>();
        var bundles = new List<string>();
        for (int i = 3; i < args.Length; i++)
        {
            string Value()
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Missing option value.");
                return args[i];
            }
            switch (args[i])
            {
                case "--afc": paths.Add(Value()); break;
                case "--documents": bundles.Add(Value()); break;
                case "--apps": options = options with { Apps = true }; break;
                case "--crashes": options = options with { CrashReports = true }; break;
                case "--backup": options = options with { Backup = true }; break;
                case "--incremental-from": options = options with { IncrementalFrom = Value() }; break;
                case "--app": options = options with { MonitorBundle = Value() }; break;
                case "--observe":
                    if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
                        throw new ArgumentException("Observation duration must be a positive number of seconds.");
                    options = options with { ObserveSeconds = seconds };
                    break;
                default: throw new ArgumentException($"Unknown option '{args[i]}'.");
            }
        }
        var result = await DeviceCollection.CollectAsync(options with { AfcPaths = paths.ToArray(), DocumentBundles = bundles.ToArray() }, output, stop.Token);
        Console.WriteLine($"{result.Status}: {result.Entries} entries in {Path.GetFullPath(output)}");
        if (result.Status == "complete") return 0;
        foreach (var error in CollectionBundle.ReadEntries(output).Where(e => e.Error != null))
            Console.Error.WriteLine($"{error.Service} {error.BundleId} {error.Source}: {error.Error}");
        return 2;
    }
    Console.Error.WriteLine(usage);
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 2; }
catch (Exception e) when (e is not OutOfMemoryException) { Console.Error.WriteLine(e.Message); return 1; }
