namespace iMobileDevice.Tools;

using System.Text.RegularExpressions;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Services;

internal static class FileCommands
{
    internal static string RemotePath(string path, bool documents, bool removing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(x => x != ".").ToList();
        if (parts.Any(x => x == ".." || x.Contains('\0') || x.Contains('\\')))
            throw new ArgumentException("Expected a path inside the selected file service.");
        if (documents && parts.FirstOrDefault() == "Documents") parts.RemoveAt(0);
        if (removing && parts.Count == 0) throw new ArgumentException("Refusing to remove the service root.");
        return (documents ? "/Documents/" : "/") + string.Join('/', parts);
    }

    internal static async Task TransferAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        bool app = a.Command.StartsWith("apps "), docs = a.Has("--documents");
        await using var afc = app ? await AppContainer.OpenAsync(device, a[0],
            docs ? AppContainerScope.Documents : AppContainerScope.Container, token) : await AfcClient.ConnectAsync(device, token);
        await TransferAsync(a, afc, app ? 1 : 0, docs, token);
    }

    internal static async Task TransferAsync(Arguments a, AfcClient afc, int index, bool docs, CancellationToken token)
    {
        AfcTransferResult result;
        switch (a.Command)
        {
            case "afc ls" or "crash ls":
                var options = new AfcListOptions
                {
                    MaxDepth = a.Number("--depth", a.Has("--recursive") ? -1 : 1),
                    OnEntryError = (path, code) => Console.Error.WriteLine($"AFC {code}: {path}")
                };
                await foreach (var entry in afc.EnumerateDirectoryAsync(a.Optional ?? "/", options, token))
                    Console.WriteLine(entry.Path);
                return;
            case "afc rm" or "apps rm":
                await afc.RemovePathAndContentsAsync(RemotePath(a[index], docs, true), token);
                return;
            case "afc push" or "apps push":
                result = await afc.PushAsync(a[index], RemotePath(a[index + 1], docs, false), cancellationToken: token);
                break;
            case "afc pull" or "apps pull":
                result = await afc.PullAsync(RemotePath(a[index], docs, false), a[index + 1], PullOptions(a), cancellationToken: token);
                break;
            default: throw new ArgumentException(a.Command);
        }
        PrintResult(result);
    }

    private static AfcPullOptions PullOptions(Arguments a, Predicate<string>? filter = null) =>
        new() { IgnoreErrors = a.Has("--ignore-errors"), FileFilter = filter };

    private static void PrintResult(AfcTransferResult result) => Program.Json(new
    {
        result.TotalBytesTransferred, Files = result.CompletedFiles.Count, Directories = result.CompletedDirectories.Count,
        Failures = result.Failures.Select(f => new { f.RemotePath, f.LocalPath, f.Exception.Message })
    });

    internal static async Task AppsAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        if (a.Command == "apps install")
        {
            if (a.Has("--streaming"))
            {
                if (a.Has("--upgrade")) throw new ArgumentException("--upgrade cannot be combined with --streaming.");
                await using var conduit = await StreamingZipConduitClient.ConnectAsync(device, token);
                await conduit.InstallAsync(a[0], a.Has("--developer"), token: token);
                return;
            }
            await InstallationProxyClient.InstallAsync(device, a[0], a.Has("--upgrade"),
                a.Has("--developer") ? new AppInstallOptions { PackageType = "Developer" } : null, cancellationToken: token);
            return;
        }
        await using var apps = await InstallationProxyClient.ConnectAsync(device, token);
        if (a.Command == "apps uninstall") { await apps.UninstallAsync(a[0], cancellationToken: token); return; }
        bool sizes = a.Has("--calculate-sizes");
        var entries = a.Command == "apps query" ? await apps.QueryAsync(a.Positionals, sizes, token)
            : await apps.ListAsync(Enum.Parse<AppListType>(a.Value("--type") ?? "Any", true), sizes, a.Has("--show-placeholders"), token);
        DeviceCommands.Print(entries.ToDictionary(x => x.BundleIdentifier, x => DeviceCommands.Value(x.Properties)));
    }

    internal static async Task CrashAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        if (a.Command == "crash flush") { await CrashReportsClient.TriggerCrashReportMoverAsync(device, token); return; }
        await using var crash = await CrashReportsClient.ConnectAsync(device, a.Has("--flush"), token);
        var patterns = a.Values("--match").Select(p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            .Concat(a.Values("--match-insensitive").Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))).ToArray();
        bool Matches(string name) => patterns.All(p => p.IsMatch(name));
        async Task PrintReportAsync(string path)
        {
            var report = await crash.ParseReportAsync(path, token);
            if (!new[] { "--process", "--running", "--all", "--symbols", "--kernelcache", "--kernel-signatures", "--symbol-server" }.Any(a.Has))
            {
                Program.Json(report);
                return;
            }
            var analysis = CrashAnalysis.Parse(report, a.Values("--process"), a.Has("--running"), a.Has("--all"));
            Program.Json(await analysis.SymbolicateAsync(a.Value("--symbols"), a.Value("--kernelcache"), a.Value("--kernel-signatures"),
                a.Value("--symbol-server") is string url ? new Uri(url) : null, token));
        }
        switch (a.Command)
        {
            case "crash ls": await TransferAsync(a, crash.Afc, 0, false, token); break;
            case "crash parse": await PrintReportAsync(a[0]); break;
            case "crash parse-latest":
                int count = a.Number("--count", 1);
                if (count < 1) throw new ArgumentOutOfRangeException("--count");
                var latest = (await crash.ListAsync(a.Optional ?? "/", true, token))
                    .Where(e => e.IsRegularFile && CrashReportsClient.IsCrashReportFile(e.Name) && Matches(e.Name))
                    .OrderByDescending(e => e.Info.ModifyTime).ThenByDescending(e => e.Path, StringComparer.Ordinal).Take(count);
                foreach (var entry in latest) await PrintReportAsync(entry.Path);
                break;
            case "crash pull":
                if (a.Values("--match").Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Empty crash filter.");
                Directory.CreateDirectory(a[0]);
                var result = await crash.PullAsync(a.Positionals.ElementAtOrDefault(1) ?? "/", a[0], PullOptions(a, Matches), cancellationToken: token);
                PrintResult(result);
                if (a.Has("--erase") && !result.HasFailures)
                    foreach (var file in result.CompletedFiles)
                        await crash.Afc.RemovePathAsync(RemotePath(file.RemotePath, false, true), token);
                break;
            case "crash clear":
                if (a.Optional == "" || a.Values("--match").Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Empty crash filter.");
                if (a.Optional is null or "/" && patterns.Length == 0) await crash.ClearAsync(token);
                else if (patterns.Length == 0) await crash.Afc.RemovePathAndContentsAsync(RemotePath(a[0], false, true), token);
                else
                    foreach (var item in await crash.ListAsync(a.Optional ?? "/", true, token))
                        if (item.IsRegularFile && Matches(item.Name)) await crash.Afc.RemovePathAsync(RemotePath(item.Path, false, true), token);
                break;
        }
    }
}
