using System.Diagnostics;
using System.Text;

namespace iMobileDevice.Tools;

internal sealed class ShellPipeline
{
    private readonly Dictionary<string,string> host = new();
    internal ShellPipeline(string[] additional)
    {
        string[] defaults = ["grep","egrep","sed","awk","sort","uniq","cut","tr","tail","wc","less","yes"];
        foreach (var name in defaults.Concat(additional))
        {
            var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            string? file = paths.Select(dir => Path.Combine(dir, name)).SelectMany(path =>
                OperatingSystem.IsWindows() ? new[] { path, path + ".exe" } : [path]).FirstOrDefault(File.Exists);
            if (file != null) host[name] = file;
            else if (additional.Contains(name)) throw new FileNotFoundException($"Unknown host tool {name}.");
        }
    }

    internal async Task RunAsync(string line, Func<List<string>,Stream,Task> builtin, CancellationToken token)
    {
        var stages = new List<List<string>> { new() };
        string? target = null, redirect = null;
        foreach (var (word, op) in iMobileDevice.Managed.Afc.AfcFileShell.Tokens(line))
        {
            if (target != null) throw new ArgumentException("Unexpected argument after redirection.");
            if (redirect != null && !op) target = word;
            else if (!op) stages[^1].Add(word);
            else if (stages[^1].Count == 0 || redirect != null) throw new ArgumentException("Expected a command.");
            else if (word == "|") stages.Add([]);
            else redirect = word;
        }
        if (stages.Count == 1 && stages[0].Count == 0) return;
        if (stages[^1].Count == 0 || (redirect != null && target == null)) throw new ArgumentException("Incomplete shell command.");
        foreach (var stage in stages.Skip(1))
            if (!host.ContainsKey(stage[0])) throw new ArgumentException($"Expected a host tool after '|': {stage[0]}");

        using var file = target == null ? null : new FileStream(target, redirect == ">>" ? FileMode.Append : FileMode.Create, FileAccess.Write);
        Stream sink = file ?? Console.OpenStandardOutput();
        var children = new List<Process>();
        var pumps = new List<Task>();
        try
        {
            for (int index = stages.Count - 1; index >= 0; index--)
            {
                var stage = stages[index];
                if (!host.TryGetValue(stage[0], out var executable)) { await builtin(stage, sink); break; }
                var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = index > 0, RedirectStandardOutput = true };
                foreach (var argument in stage.Skip(1)) start.ArgumentList.Add(argument);
                var child = Process.Start(start) ?? throw new IOException($"Failed to start {stage[0]}.");
                children.Add(child);
                pumps.Add(PumpAsync(child, sink, children.Count > 1, token));
                if (index > 0) sink = child.StandardInput.BaseStream;
            }
            if (children.Count > 0 && !host.ContainsKey(stages[0][0])) sink.Close();
            await Task.WhenAll(pumps);
        }
        finally
        {
            foreach (var child in children)
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                finally { child.Dispose(); }
            }
        }
    }

    private static async Task PumpAsync(Process child, Stream sink, bool closeSink, CancellationToken token)
    {
        try { await child.StandardOutput.BaseStream.CopyToAsync(sink, token); }
        catch (IOException) when (closeSink) { if (!child.HasExited) child.Kill(); }
        finally { if (closeSink) sink.Close(); }
        await child.WaitForExitAsync(token);
    }

}
