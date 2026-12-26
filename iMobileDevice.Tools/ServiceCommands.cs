namespace iMobileDevice.Tools;

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using static DeviceCommands;

internal static class ServiceCommands
{
    // Local disk errors must not look like transport failures to --reconnect.
    internal sealed class LogDestination : IAsyncDisposable
    {
        private readonly StreamWriter? file;

        internal LogDestination(string? path, bool append)
        {
            if (path == null) return;
            try { file = new StreamWriter(path, append); }
            catch (IOException ex) { throw new InvalidOperationException("Cannot open local log output.", ex); }
        }

        internal async Task WriteAsync(string line)
        {
            try
            {
                await (file ?? Console.Out).WriteLineAsync(line);
                if (file != null) await file.FlushAsync();
            }
            catch (IOException ex) { throw new InvalidOperationException("Cannot write local log output.", ex); }
        }

        public async ValueTask DisposeAsync()
        {
            try { if (file != null) await file.DisposeAsync(); }
            catch (IOException ex) { throw new InvalidOperationException("Cannot close local log output.", ex); }
        }
    }

    internal static Func<string, string, bool> LogLabelFilter(Arguments args)
    {
        var subsystems = args.Values("--subsystem").Select(Glob).ToArray();
        var categories = args.Values("--category").Select(Glob).ToArray();
        return (subsystem, category) =>
            (subsystems.Length == 0 && categories.Length == 0) ||
            ((subsystems.Length == 0 || !string.IsNullOrEmpty(subsystem) && subsystems.Any(r => r.IsMatch(subsystem))) &&
             (categories.Length == 0 || !string.IsNullOrEmpty(category) && categories.Any(r => r.IsMatch(category))));

        static Regex Glob(string glob)
        {
            var pattern = new System.Text.StringBuilder(@"\A");
            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                if (c == '[' && i + 1 < glob.Length)
                {
                    int start = i + 1;
                    bool negate = glob[start] == '!';
                    if (negate) start++;
                    int end = glob.IndexOf(']', Math.Min(start + 1, glob.Length));
                    if (end > start)
                    {
                        pattern.Append(negate ? "[^" : "[");
                        for (int j = start; j < end; j++)
                        {
                            if (glob[j] is '\\' or ']' or '^' or '[') pattern.Append('\\');
                            pattern.Append(glob[j]);
                        }
                        pattern.Append(']');
                        i = end;
                        continue;
                    }
                }
                pattern.Append(c switch { '*' => ".*", '?' => ".", _ => Regex.Escape(c.ToString()) });
            }
            return new Regex(pattern.Append(@"\z").ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
                RegexOptions.Singleline | RegexOptions.NonBacktracking);
        }
    }

    internal static async Task DiagnosticsAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        await using var diagnostics = await DiagnosticsRelayClient.ConnectAsync(device, token);
        await DiagnosticsAsync(a, diagnostics, token);
    }

    internal static async Task DiagnosticsAsync(Arguments a, DiagnosticsRelayClient d, CancellationToken token)
    {
        bool wait = a.Has("--wait-for-disconnect"), pass = a.Has("--display-pass");
        switch (a.Command)
        {
            case "diagnostics restart": await d.RestartAsync(wait, pass, token); break;
            case "diagnostics shutdown": await d.ShutdownAsync(wait, pass, token); break;
            case "diagnostics sleep": await d.SleepAsync(token); break;
            case "diagnostics info": Print(await d.QueryDiagnosticsAsync(a.Optional ?? "All", token)); break;
            case "diagnostics ioregistry": Print(await d.QueryIoRegistryAsync(a.Value("--plane"), a.Value("--entry-name"), a.Value("--entry-class"), token)); break;
            case "diagnostics mg": Print(await d.QueryMobileGestaltAsync(a.Positionals, token)); break;
            case "diagnostics battery single": Print((await d.GetBatteryInfoAsync(token)).RawProperties); break;
            case "diagnostics battery wifi":
                var wifi = await d.QueryIoRegistryAsync("AppleBCMWLANSkywalkInterface", cancellationToken: token);
                Print(wifi.Count > 0 ? wifi : await d.QueryIoRegistryAsync(entryClass: "IO80211Interface", cancellationToken: token));
                break;
            default: throw new ArgumentException(a.Command);
        }
    }

    internal static async Task SpringBoardAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        await using var sb = await SpringBoardServicesClient.ConnectAsync(device, token);
        switch (a.Command)
        {
            case "springboard icon": await File.WriteAllBytesAsync(a[1], await sb.GetIconPngDataAsync(a[0], token), token); break;
            case "springboard orientation": Print((await sb.GetInterfaceOrientationAsync(token)).ToString()); break;
            case "springboard wallpaper-home-screen": await File.WriteAllBytesAsync(a[0], await sb.GetHomeScreenWallpaperPngDataAsync(token), token); break;
            case "springboard wallpaper-preview-image": await File.WriteAllBytesAsync(a[1], await sb.GetWallpaperPreviewImageAsync(a[0], token), token); break;
            case "springboard homescreen-icon-metrics": Print(await sb.GetHomeScreenIconMetricsAsync(token)); break;
            case "springboard state get": Print(await sb.GetIconStateAsync(cancellationToken: token)); break;
            default: throw new ArgumentException(a.Command);
        }
    }

    internal static async Task NotifyAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        await using var proxy = await NotificationProxyClient.ConnectAsync(device, a.Has("--insecure"), token);
        if (a.Command == "notification post")
        {
            foreach (var name in a.Positionals) await proxy.PostAsync(name, token);
            return;
        }
        await proxy.ObserveAsync(await NotificationNamesAsync(a, token), token);
        await foreach (var name in proxy.WatchAsync(token)) Console.WriteLine(name);
    }

    internal static async Task<string[]> NotificationNamesAsync(Arguments a, CancellationToken token)
    {
        IEnumerable<string> names = a.Positionals;
        if (a.Command == "notification observe-all")
        {
            names = typeof(NotificationProxyNames).GetFields().Select(f => (string)f.GetRawConstantValue()!);
            if (a.Value("--names") is { } path) names = names.Concat(await File.ReadAllLinesAsync(path, token));
        }
        return names.Select(x => x.Trim()).Where(x => x.Length != 0).Distinct().ToArray();
    }

    internal static async Task ProvisionAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        await using var agent = await MisagentClient.ConnectAsync(device, token);
        switch (a.Command)
        {
            case "provision install": await agent.InstallFileAsync(a[0], token); break;
            case "provision remove": await agent.RemoveAsync(a[0], token); break;
            case "provision clear": Print(await agent.ClearAsync(cancellationToken: token)); break;
            case "provision list": Print((await agent.ListAsync(cancellationToken: token)).Select(x => Value(x.Plist))); break;
            case "provision dump": Print(await agent.DumpAsync(a[0], a.Value("--uuid"), cancellationToken: token)); break;
            default: throw new ArgumentException(a.Command);
        }
    }

    internal static async Task ProfileAsync(Arguments a, MobileConfigClient mc, X509Certificate2? identity, CancellationToken token)
    {
        if (a.Command is "profile request-unlock-token" or "profile clear-passcode" or "profile clear-restrictions-password"
            or "profile security-info" or "profile set-wallpaper")
            await mc.EscalateAsync(identity ?? throw new ArgumentException("This operation requires a supervision identity (--keybag PEM)."), token);

        switch (a.Command)
        {
            case "profile list": Print((await mc.GetProfileListAsync(token)).RawReply); break;
            case "profile install":
                foreach (string path in a.Positionals)
                {
                    if (identity == null) await mc.InstallProfileFileAsync(path, token);
                    else await mc.InstallSupervisedAsync(await File.ReadAllBytesAsync(path, token), identity, token);
                }
                break;
            case "profile cloud-configuration":
                if (a.Optional == null) Print(await mc.GetCloudConfigurationAsync(token));
                else await mc.SetCloudConfigurationAsync(PlistSerializer.Parse(await File.ReadAllBytesAsync(a[0], token)).AsDictionary(), token);
                break;
            case "profile download-cloud-configuration":
                await mc.DownloadAndApplyCloudConfigurationAsync(a.Value("--username") ?? "", a.Value("--password") ?? "", token);
                break;
            case "profile store":
                foreach (string path in a.Positionals) await mc.StoreProfileAsync("PostSetupInstallation", await File.ReadAllBytesAsync(path, token), token);
                break;
            case "profile remove": await mc.RemoveProfileAsync(a[0], token); break;
            case "profile set-wifi-power": await mc.SetWiFiPowerStateAsync(OnOff(a[0]), token); break;
            case "profile erase-device": await mc.EraseDeviceAsync(a.Has("--preserve-data-plan"), a.Has("--disallow-proximity-setup"), token); break;
            case "profile request-unlock-token":
                var data = await mc.RequestUnlockTokenAsync(token);
                if (data is not { Length: > 0 }) throw new InvalidDataException("The supervised device returned no unlock token.");
                await PairRecord.WriteFileAsync(a[0], data, token);
                break;
            case "profile clear-passcode": await mc.ClearPasscodeAsync(await File.ReadAllBytesAsync(a[0], token), token); break;
            case "profile clear-restrictions-password": await mc.ClearRestrictionsPasswordAsync(token); break;
            case "profile security-info": Print(await mc.GetSecurityInfoAsync(token)); break;
            case "profile set-wallpaper":
                var target = a.Value("--screen") switch
                {
                    null or "home" => MobileConfigWallpaperTarget.HomeScreen,
                    "lock" => MobileConfigWallpaperTarget.LockScreen,
                    "both" => MobileConfigWallpaperTarget.Both,
                    _ => throw new ArgumentException("Expected --screen home, lock or both.")
                };
                await mc.SetWallpaperAsync(await File.ReadAllBytesAsync(a[0], token), target, token);
                break;
            default: throw new ArgumentException(a.Command);
        }
    }

    internal static async Task TraceAsync(Arguments a, LockdownClient device, CancellationToken token)
    {
        if (a.Command == "syslog live-old")
        {
            await using var legacy = await SyslogRelayClient.ConnectAsync(device, token);
            await foreach (var line in legacy.WatchLinesAsync(token)) Console.WriteLine(line);
            return;
        }
        await using var trace = await OsTraceClient.ConnectAsync(device, token);
        ulong? Number(string key) => a.Value(key) is { } text ? ulong.Parse(text) : null;
        switch (a.Command)
        {
            case "processes ps": Print((await trace.GetPidListAsync(token)).ToDictionary(p => p.Pid, p => Value(p.RawProperties))); break;
            case "processes pgrep":
                Print((await trace.FindProcessesAsync(a[0], StringComparison.Ordinal, token)).Select(p => new { pid = p.Pid, name = p.ProcessName }));
                break;
            case "syslog collect":
                Print(await trace.CreateArchiveToFileAsync(a[0], new OsTraceArchiveOptions
                {
                    StartTime = Number("--start-time"), SizeLimit = Number("--size-limit"), AgeLimit = Number("--age-limit")
                }, cancellationToken: token));
                break;
            case "syslog sandbox":
                var style = a.Value("--format") ?? "text";
                if (style is not ("text" or "json" or "jsonl")) throw new ArgumentException("Expected text or json.");
                await foreach (var denial in SandboxViolation.WatchAsync(trace, a.Has("--pid") ? a.Number("--pid", -1) : null, a.Value("--process-name"), token))
                {
                    var name = KdebugEvents.SandboxArgument(denial.Operation, denial.Argument);
                    string repeats = denial.Duplicates == 0 ? "" : $"{denial.Duplicates} duplicate report(s) for ";
                    Console.WriteLine(style == "text" ? $"{denial.Timestamp:O} {repeats}{denial.Policy}: {denial.Process}({denial.Pid}) deny({denial.Code}) {denial.Operation} {denial.Argument}" +
                        (name == null ? "" : $" ({name})") : JsonSerializer.Serialize(denial with { ArgumentName = name }));
                }
                break;
            case "syslog live":
                string format = a.Value("--format") ?? "text";
                if (format is not ("text" or "json" or "jsonl")) throw new ArgumentException("Expected text or json.");
                bool activities = a.Has("--activities");
                string? startAfter = a.Value("--start-after");
                if (a.Optional != null && a.Has("--out")) throw new ArgumentException("Specify only one output file.");
                var options = new OsTraceStreamOptions { MessageFilter = activities ? 5u : 4u, Pid = a.Has("--pid") ? a.Number("--pid", 0) : null };
                var symbolDirectory = a.Value("--symbols");
                if (symbolDirectory == null && a.Has("--symbolicate"))
                {
                    symbolDirectory = Path.Combine(DeviceSupport.DefaultPath(
                        await device.GetStringValueAsync("ProductType", cancellationToken: token),
                        await device.GetStringValueAsync("ProductVersion", cancellationToken: token),
                        await device.GetStringValueAsync("BuildVersion", cancellationToken: token)), "Symbols");
                    if (!Directory.Exists(symbolDirectory))
                    {
                        Console.Error.WriteLine("No local device symbols found. Showing image offsets.");
                        symbolDirectory = null;
                    }
                }
                var symbols = symbolDirectory == null ? null : new TraceSymbols(symbolDirectory);
                bool showOffset = a.Has("--image-offset") || a.Has("--symbolicate") || symbols != null;
                var matches = TraceProfileCommands.LineFilter(a);
                var keepLabel = LogLabelFilter(a);
                await using (var destination = new LogDestination(a.Optional ?? a.Value("--out"), a.AppendOutput))
                await foreach (var e in trace.WatchSyslogAsync(options, token))
                {
                    if (e.IsActivity && !activities) continue;
                    if ((a.Has("--process-name") && !a.Values("--process-name").Contains(e.ProcessName)) || !keepLabel(e.Subsystem, e.Category) ||
                        (a.Has("--no-debug") && e.Level == OsTraceLogLevel.Debug) || (a.Has("--no-info") && e.Level == OsTraceLogLevel.Info)) continue;
                    var symbol = symbols?.ResolveLog(e.ImageUuid, e.ImageOffset);
                    string location = symbol is { } resolved ? $" {e.ImageName} {resolved.Name}+0x{resolved.Offset:x}"
                        : showOffset ? $" {e.ImageName}+0x{e.ImageOffset:x}" : "";
                    var label = a.Has("--label") && e.Subsystem.Length > 0 ? $" {e.Subsystem}:{e.Category}" : "";
                    var activity = activities ? $" [activity 0x{e.ActivityId:x}]" : "";
                    var level = e.IsActivity ? e.RecordType.ToString() : e.Level.ToString();
                    var line = $"{e.Timestamp:O} {e.ProcessName}[{e.Pid}] {level}{location}{label} {e.Message}{activity}";
                    if (startAfter != null && !line.Contains(startAfter, StringComparison.Ordinal)) continue;
                    startAfter = null;
                    if (!matches(line)) continue;
                    if (format != "text")
                    {
                        var value = JsonSerializer.SerializeToNode(e)!.AsObject();
                        if (symbol is { } match)
                        {
                            value["Symbol"] = match.Name;
                            value["SymbolOffset"] = match.Offset;
                        }
                        line = value.ToJsonString();
                    }
                    await destination.WriteAsync(line);
                }
                break;
            default: throw new ArgumentException(a.Command);
        }
    }
}
