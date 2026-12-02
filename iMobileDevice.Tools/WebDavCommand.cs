namespace iMobileDevice.Tools;

using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Services;

internal static class WebDavCommand
{
    private sealed record Mount(string Target, string[] Unmount, string? Directory = null);
    private static string MountTool => OperatingSystem.IsMacOS() ? "mount_webdav" : OperatingSystem.IsWindows() ? "net" : "gio";

    private static string? FindTool(string name)
    {
        string executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, executable)).FirstOrDefault(File.Exists);
    }

    internal static bool MountSupported => FindTool(MountTool) != null;

    internal static async Task RunAsync(Arguments a, Func<string, Task<Stream>> openService, string? deviceId, CancellationToken token)
    {
        bool app = a.Command == "apps webdav";
        string scope = app ? a[0] : a.Command.Split(' ')[0];
        string path = a.Positionals.ElementAtOrDefault(app ? 1 : 0) ?? "/";
        string serviceName = a.Command switch
        {
            "afc webdav" => AfcClient.ServiceName,
            "crash webdav" => CrashReportsClient.CopyServiceName,
            "apps webdav" => AppContainer.ServiceName,
            _ => throw new ArgumentException(a.Command)
        };
        var stream = await openService(serviceName);
        await using var afc = app
            ? await AppContainer.OpenAsync(stream, scope, a.Has("--documents") ? AppContainerScope.Documents : AppContainerScope.Container, token)
            : new AfcClient(stream);
        await using var server = await AfcWebDavServer.StartAsync(afc, path, a.Value("--host") ?? "127.0.0.1",
            a.Number("--bind-port", 0), a.Has("--readonly"), token);
        Console.WriteLine($"WebDAV server serving '{path}' at {server.Url}");
        Mount? mounted = null;
        try
        {
            if (a.Has("--mount"))
            {
                mounted = await MountAsync(server.Url, $"pmd-{deviceId ?? "device"}-{scope}", token);
                if (mounted == null) Console.Error.WriteLine("Automatic mounting failed. The WebDAV URL is available for manual mounting.");
                else
                {
                    var opener = OperatingSystem.IsMacOS() ? "open" : OperatingSystem.IsWindows() ? "explorer" :
                        FindTool("xdg-open") != null ? "xdg-open" : "gio";
                    await RunToolAsync(opener == "gio" ? ["gio", "open", mounted.Target] : [opener, mounted.Target], token);
                    Console.WriteLine($"Mounted at {mounted.Target}");
                }
            }
            await server.Completion.WaitAsync(token);
        }
        finally
        {
            if (mounted != null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    if ((await RunToolAsync(mounted.Unmount, cleanup.Token)).Code == 0 && mounted.Directory != null)
                        Directory.Delete(mounted.Directory);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { Console.Error.WriteLine(ex.Message); }
            }
        }
    }

    private static async Task<Mount?> MountAsync(Uri url, string label, CancellationToken token)
    {
        if (OperatingSystem.IsMacOS())
        {
            string safe = Regex.Replace(label, "[^A-Za-z0-9._-]+", "-").Trim('.', '-', '_');
            string dir = Directory.CreateTempSubdirectory(safe[..Math.Min(100, safe.Length)] + "-").FullName;
            try
            {
                if ((await RunToolAsync(["mount_webdav", "-S", url.AbsoluteUri, dir], token)).Code == 0)
                    return new(dir, ["umount", dir], dir);
            }
            catch (OperationCanceledException)
            {
                // The OS may have finished mounting just as the command was interrupted.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await RunToolAsync(["umount", dir], cleanup.Token);
                try { Directory.Delete(dir); } catch (IOException) { }
                throw;
            }
            Directory.Delete(dir);
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            var result = await RunToolAsync(["net", "use", "*", url.AbsoluteUri], token);
            var drive = Regex.Match(result.Output, @"\b[A-Za-z]:");
            return result.Code == 0 && drive.Success ? new(drive.Value, ["net", "use", drive.Value, "/delete", "/y"]) : null;
        }
        var dav = new UriBuilder(url) { Scheme = "dav" }.Uri.AbsoluteUri;
        return (await RunToolAsync(["gio", "mount", dav], token)).Code == 0 ? new(dav, ["gio", "mount", "-u", dav]) : null;
    }

    private static async Task<(int Code, string Output)> RunToolAsync(string[] argv, CancellationToken token)
    {
        string? tool = FindTool(argv[0]);
        if (tool == null) return (-1, "");
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in argv.Skip(1)) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            return (process.ExitCode, await output + await error);
        }
        catch (Win32Exception) { return (-1, ""); }
    }
}
