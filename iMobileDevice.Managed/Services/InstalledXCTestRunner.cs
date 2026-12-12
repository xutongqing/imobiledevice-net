namespace iMobileDevice.Managed.Services;

using System.Diagnostics;
using System.Runtime.InteropServices;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

/// <summary>Runs an installed, signed XCTest bundle using the selected Xcode installation on macOS.</summary>
public static partial class InstalledXCTestRunner
{
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int signal);

    public static async Task RunAsync(LockdownClient lockdown, string runnerBundle, string? targetBundle = null,
        IReadOnlyDictionary<string,string>? environment = null, TextWriter? log = null, CancellationToken token = default)
    {
        if (!OperatingSystem.IsMacOS())
        {
            await RunManagedAsync(lockdown, runnerBundle, targetBundle, environment, log, token).ConfigureAwait(false);
            return;
        }
        await using var apps = await InstallationProxyClient.ConnectAsync(lockdown, token).ConfigureAwait(false);
        var installed = await apps.QueryAsync(targetBundle == null ? [runnerBundle] : [runnerBundle, targetBundle], cancellationToken: token).ConfigureAwait(false);
        var runner = installed.SingleOrDefault(app => app.BundleIdentifier == runnerBundle) ?? throw new IOException($"XCTest runner is not installed: {runnerBundle}");
        if (targetBundle != null && installed.All(app => app.BundleIdentifier != targetBundle)) throw new IOException($"Target app is not installed: {targetBundle}");
        var executable = runner.Properties.GetString("CFBundleExecutable");
        if (executable == null || !executable.EndsWith("-Runner", StringComparison.Ordinal) || executable.Contains('/') || executable.Length <= 7)
            throw new InvalidDataException("Expected the executable of an installed XCTest runner.");
        string module = executable[..^7];
        var env = new PlistDictionary();
        foreach (var (key, value) in environment ?? new Dictionary<string,string>()) env[key] = value;
        var suite = new PlistDictionary {
            ["UseDestinationArtifacts"] = true, ["TestHostBundleIdentifier"] = runnerBundle,
            ["TestBundleDestinationRelativePath"] = $"__TESTHOST__/PlugIns/{module}.xctest",
            ["IsUITestBundle"] = true, ["ProductModuleName"] = module, ["EnvironmentVariables"] = env,
            ["TestingEnvironmentVariables"] = new PlistDictionary(), ["CommandLineArguments"] = new PlistArray(),
        };
        // A runner such as WebDriverAgent chooses its target at runtime.
        if (targetBundle != null) suite["UITargetAppBundleIdentifier"] = targetBundle;
        string folder = Directory.CreateTempSubdirectory("imobiledevice-xctest-").FullName;
        try
        {
            var file = Path.Combine(folder, "runner.xctestrun");
            await File.WriteAllBytesAsync(file, PlistSerializer.Serialize(new PlistDictionary { [module] = suite }), token).ConfigureAwait(false);
            var start = new ProcessStartInfo("/usr/bin/xcrun") { WorkingDirectory = folder, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "xcodebuild", "test-without-building", "-xctestrun", file, "-destination",
                "id="+lockdown.Device.SerialNumber, "-parallel-testing-enabled", "NO", "-resultBundlePath", Path.Combine(folder, "run.xcresult") })
                start.ArgumentList.Add(arg);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new IOException("Could not start xcodebuild.");
            var writer = TextWriter.Synchronized(log ?? Console.Error);
            async Task Copy(StreamReader reader)
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line) await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            var logs = Task.WhenAll(Copy(process.StandardOutput), Copy(process.StandardError));
            try
            {
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                if (process.ExitCode != 0) throw new IOException($"xcodebuild exited with status {process.ExitCode}.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    kill(process.Id, 2); // Give XCTest the opportunity to stop its on-device runner.
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync().ConfigureAwait(false);
                    }
                }
                await logs.ConfigureAwait(false);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
