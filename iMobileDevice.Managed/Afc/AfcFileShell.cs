namespace iMobileDevice.Managed.Afc;

using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Services;

/// <summary>File commands for a borrowed AFC or House Arrest session. Use trusted input only.
/// The SDK never executes host programs or interprets shell redirection.</summary>
public sealed class AfcFileShell
{
    private readonly AfcClient afc;
    private readonly CrashReportsClient? crash;
    private string cwd;
    public string WorkingDirectory => cwd;

    public AfcFileShell(AfcClient afc, string directory = "/", CrashReportsClient? crash = null)
    {
        this.afc = afc ?? throw new ArgumentNullException(nameof(afc));
        this.crash = crash;
        cwd = Resolve("/", directory);
    }

    public async Task RunAsync(TextReader input, Stream output, TextWriter errors, CancellationToken token = default)
    {
        while (await input.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            try
            {
                var args = Tokens(line).Select(t => t.Operator
                    ? throw new ArgumentException("Pipes and redirection require the CLI.") : t.Word).ToList();
                if (args.Count > 0 && await ExecuteAsync(args, output, errors, token).ConfigureAwait(false)) return;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or AfcException or FileNotFoundException)
            {
                await errors.WriteLineAsync(ex.Message).ConfigureAwait(false);
            }
        }
    }

    internal async Task<bool> ExecuteAsync(List<string> args, Stream output, TextWriter errors, CancellationToken token)
    {
        const string commands = "pwd cd ls walk stat info mkdir mv rm link hardlink cat head hexdump touch truncate sha1sum pull push exit";
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        string Arg(int i) => i < args.Count ? args[i] : throw new ArgumentException("Missing argument.");
        string Remote(string path) => Resolve(cwd, path);
        string Location() => args.Count > 1 ? Remote(Arg(1)) : cwd;
        switch (args[0])
        {
            case "quit": case "exit": return true;
            case "help": writer.WriteLine(commands + (crash == null ? "" : " parse parse-latest clear\nparse FILE | parse-latest [DIR] [--match REGEX] [--count N]\n--process NAME_OR_PID --running --all --symbols DIR --kernelcache FILE --kernel-signatures DIR --symbol-server URL --raw")); break;
            case "pwd": writer.WriteLine(cwd); break;
            case "cd":
                var next = args.Count == 1 ? "/" : Remote(Arg(1));
                if (!(await afc.GetFileInfoAsync(next, token)).IsDirectory) throw new IOException("Expected a directory.");
                cwd = next;
                break;
            case "walk":
                await foreach (var entry in afc.EnumerateDirectoryAsync(Location(), true, token)) writer.WriteLine(entry.Path);
                break;
            case "ls":
                var flags = string.Concat(args.Skip(1).Where(s => s.StartsWith('-')).Select(s => s.TrimStart('-')));
                if (flags.Any(c => !"laA1RtSrhdF".Contains(c))) throw new ArgumentException("Unsupported ls option.");
                var paths = args.Skip(1).Where(s => !s.StartsWith('-')).Select(Remote).DefaultIfEmpty(cwd);
                foreach (var path in paths)
                {
                    var stat = await afc.GetFileInfoAsync(path, token);
                    var entries = stat.IsDirectory && !flags.Contains('d')
                        ? await afc.ListDirectoryAsync(path, flags.Contains('R'), token)
                        : new[] { new AfcDirectoryEntry(path, path, path, stat) };
                    var visible = entries.Where(e => flags.Contains('a') || flags.Contains('A') || !e.Name.StartsWith('.'));
                    var sorted = flags.Contains('S') ? visible.OrderByDescending(e => e.Size) : flags.Contains('t')
                        ? visible.OrderByDescending(e => e.Info.ModifyTime) : visible.OrderBy(e => e.RelativePath, StringComparer.Ordinal);
                    foreach (var entry in flags.Contains('r') ? sorted.Reverse() : sorted)
                    {
                        if (flags.Contains('l')) writer.Write($"{entry.Info.FileType} {entry.Size,12} {entry.Info.ModifyTime:yyyy-MM-dd HH:mm} ");
                        writer.WriteLine(entry.RelativePath + (flags.Contains('F') && entry.IsDirectory ? "/" : ""));
                    }
                }
                break;
            case "stat": writer.WriteLine(JsonSerializer.Serialize((await afc.GetFileInfoAsync(Remote(Arg(1)), token)).RawProperties)); break;
            case "info": writer.WriteLine(JsonSerializer.Serialize(await afc.GetDeviceInfoAsync(token))); break;
            case "mkdir":
                string directory = "";
                foreach (string part in Remote(Arg(1)).Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    directory += "/" + part;
                    if (!await afc.ExistsAsync(directory, token)) await afc.MakeDirectoryAsync(directory, token);
                }
                break;
            case "mv": await afc.RenamePathAsync(Remote(Arg(1)), Remote(Arg(2)), token); break;
            case "hardlink": await afc.CreateHardLinkAsync(Remote(Arg(1)), Remote(Arg(2)), token); break;
            case "link": await afc.CreateSymbolicLinkAsync(Remote(Arg(1)), Remote(Arg(2)), token); break;
            case "rm": foreach (var path in args.Skip(1)) await afc.RemovePathAndContentsAsync(Remote(path), token); break;
            case "cat": await afc.CopyFileToAsync(Remote(Arg(1)), output, token); break;
            case "hexdump": writer.WriteLine(Convert.ToHexString(await afc.ReadAllBytesAsync(Remote(Arg(1)), token))); break;
            case "head":
                int lines = IntegerOption(args, "-n", 10);
                writer.WriteLine(string.Join("\n", Encoding.UTF8.GetString(await afc.ReadAllBytesAsync(Remote(Arg(1)), token)).Split('\n').Take(lines)));
                break;
            case "touch":
                foreach (var file in args.Skip(1).Select(Remote))
                {
                    if (await afc.ExistsAsync(file, token)) await afc.SetModifiedTimeAsync(file, DateTimeOffset.UtcNow, token);
                    else await afc.WriteAllBytesAsync(file, Array.Empty<byte>(), token);
                }
                break;
            case "truncate":
                int length = IntegerOption(args, "-s", -1);
                if (length < 0) throw new ArgumentException("Expected -s SIZE.");
                foreach (var file in args.Skip(1)) await afc.TruncateAsync(Remote(file), length, token);
                break;
            case "sha1sum":
                foreach (var file in args.Skip(1)) writer.WriteLine($"{Convert.ToHexString(await afc.GetFileHashAsync(Remote(file), token)).ToLowerInvariant()}  {file}");
                break;
            case "pull":
                bool ignoreErrors = args.Remove("--ignore-errors"), progress = args.Remove("--progress-bar");
                await afc.PullAsync(Remote(Arg(1)), Arg(2), new AfcPullOptions { IgnoreErrors = ignoreErrors },
                    progress ? new Progress<AfcTransferProgress>(p => errors.WriteLine(p)) : null, token);
                break;
            case "push": await afc.PushAsync(Arg(1), Remote(Arg(2)), cancellationToken: token); break;
            case "parse" or "parse-latest" or "parse_latest" when crash != null:
                bool latest = args[0] != "parse";
                var (query, reportPath) = CrashReportQuery.FromShell(args.Skip(1), latest);
                await query.RenderAsync(crash, reportPath == null ? cwd : Remote(reportPath), latest, writer, token);
                break;
            case "clear" when crash != null:
                string root = args.Count == 1 ? "/" : Remote(Arg(1));
                if (root == "/") await crash.ClearAsync(token);
                else foreach (var child in await afc.ReadDirectoryAsync(root, token))
                    if (child is not ("." or "..")) await afc.RemovePathAndContentsAsync(Resolve(root, child), token);
                break;
            default: throw new ArgumentException("Unknown shell command. Enter help for commands.");
        }
        return false;
    }

    internal static IEnumerable<(string Word,bool Operator)> Tokens(string line)
    {
        var word = new StringBuilder();
        char quote = '\0';
        bool started = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && !OperatingSystem.IsWindows() && quote != '\'' && i + 1 < line.Length)
            { word.Append(line[++i]); started = true; continue; }
            if (quote != '\0') { if (c == quote) quote = '\0'; else word.Append(c); continue; }
            if (c is '\'' or '"') { quote = c; started = true; continue; }
            if (c is not ('|' or '>') && !char.IsWhiteSpace(c)) { word.Append(c); started = true; continue; }
            if (started) { yield return (word.ToString(), false); word.Clear(); started = false; }
            if (c == '|') yield return ("|", true);
            if (c == '>')
            {
                bool append = i + 1 < line.Length && line[i+1] == '>';
                if (append) i++;
                yield return (append ? ">>" : ">", true);
            }
        }
        if (quote != '\0') throw new ArgumentException("Unterminated quote.");
        if (started) yield return (word.ToString(), false);
    }
    private static int IntegerOption(List<string> args, string option, int fallback)
    {
        int index = args.IndexOf(option);
        if (index < 0) return fallback;
        int value = int.Parse(args[index + 1]);
        args.RemoveRange(index, 2);
        return value;
    }

    private static string Resolve(string cwd, string path)
    {
        var parts = new List<string>();
        foreach (var part in (path.StartsWith('/') ? path : cwd + "/" + path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..") { if (parts.Count != 0) parts.RemoveAt(parts.Count - 1); }
            else if (part != ".") parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

}
