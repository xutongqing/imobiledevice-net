namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using Instance = iMobileDevice.Managed.Dvt.NsKeyedArchiver.Instance;
using Map = System.Collections.Generic.Dictionary<string, object?>;

/// <summary>Testmanagerd control and test-plan channels for an already installed and signed UI test runner.</summary>
internal sealed class ManagedXCTest(Instance configuration, TextWriter? output)
{
    private const string Daemon = "dtxproxy:XCTestManager_IDEInterface:XCTestManager_DaemonConnectionInterface";
    private const string Driver = "dtxproxy:XCTestDriverInterface:XCTestManager_IDEInterface";
    private const int Protocol = 36;
    private readonly TaskCompletionSource<uint> driver = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool failed;

    internal static string DeviceFileUrl(string path)
    {
        if (!path.StartsWith('/') || path.Contains('\0')) throw new InvalidDataException("Expected an absolute iOS path.");
        return "file://" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
    }

    internal static Instance Configuration(Guid id, string module, string testPath, int version,
        string? targetBundle = null, string? targetPath = null)
    {
        var capabilities = new Map
        {
            ["test case run configurations"] = true, ["test iterations"] = true,
            ["XCTIssue capability"] = true, ["skipped test capability"] = true,
            ["daemon container sandbox extension"] = true, ["test timeout capability"] = true
        };
        return new("XCTestConfiguration", new()
        {
            ["sessionIdentifier"] = id, ["productModuleName"] = module,
            ["testBundleURL"] = new Instance("NSURL", new() { ["NS.base"] = null, ["NS.relative"] = DeviceFileUrl(testPath) }),
            ["automationFrameworkPath"] = (version >= 17 ? "/System" : "") + "/Developer/Library/PrivateFrameworks/XCTAutomationSupport.framework",
            ["IDECapabilities"] = new Instance("XCTCapabilities", new() { ["capabilities-dictionary"] = capabilities }),
            ["targetApplicationBundleID"] = targetBundle, ["targetApplicationPath"] = targetPath,
            ["targetApplicationArguments"] = Array.Empty<object>(), ["targetApplicationEnvironment"] = new Map(),
            ["testApplicationDependencies"] = null, ["testExecutionOrdering"] = 0, ["testsDrivenByIDE"] = false,
            ["testsToRun"] = null, ["testsToSkip"] = null, ["initializeForUITesting"] = true,
            ["testsMustRunOnMainThread"] = true, ["reportActivities"] = true, ["reportResultsToIDE"] = true,
            ["systemAttachmentLifetime"] = 2, ["userAttachmentLifetime"] = 0, ["preferredScreenCaptureFormat"] = 2
        });
    }

    internal object? Dispatch(DtxMessage request)
    {
        var args = request.Auxiliary;
        // Some testmanagerd versions send only the terminal case/suite status.
        // Failure is sticky across the control and execution channels.
        bool CountFailed(int index) => index >= args.Count ||
            !long.TryParse(args[index]?.ToString(), out var count) || count != 0;
        bool CaseFailed(int index) => index >= args.Count ||
            args[index]?.ToString()?.ToLowerInvariant() is not ("passed" or "skipped" or "expected failure" or "expectedfailure");
        switch (request.Payload)
        {
            case "_requestChannelWithCode:identifier:" when args.Count == 2 && args[1] is Driver:
                int id = Convert.ToInt32(args[0]);
                if (id <= 0) throw new InvalidDataException("Invalid XCTest driver channel.");
                driver.TrySetResult(unchecked((uint)-id));
                break;
            case "_XCT_testRunnerReadyWithCapabilities:": return configuration;
            case "_XCT_initializationForUITestingDidFailWithError:":
            case "_XCT_didFailToBootstrapWithError:":
                finished.TrySetException(new IOException($"XCTest failed to initialize ({request.Payload})."));
                break;
            case "_XCT_didFinishExecutingTestPlan":
                if (failed) finished.TrySetException(new IOException("XCTest reported test failures."));
                else finished.TrySetResult();
                break;
            case "_XCT_logMessage:": case "_XCT_logDebugMessage:":
                output?.WriteLine(args.FirstOrDefault());
                break;
            case "_XCT_testCaseDidFinishForTestClass:method:withStatus:duration:" when CaseFailed(2):
            case "_XCT_testCaseWithIdentifier:didFinishWithStatus:duration:" when CaseFailed(1):
            case "_XCT_testSuite:didFinishAt:runCount:withFailures:unexpected:testDuration:totalDuration:"
                when CountFailed(3) || CountFailed(4):
            case "_XCT_testSuiteWithIdentifier:didFinishAt:runCount:skipCount:failureCount:expectedFailureCount:uncaughtExceptionCount:testDuration:totalDuration:"
                when CountFailed(4) || CountFailed(6):
            case "_XCT_testCaseDidFailForTestClass:method:withMessage:file:line:":
            case "_XCT_testCaseWithIdentifier:didRecordIssue:":
                failed = true;
                output?.WriteLine(string.Join(" ", args));
                break;
        }
        return null;
    }

    internal async Task RunAsync(DvtClient control, DvtClient test, Guid id, int major,
        Func<CancellationToken,Task<int>> launch, CancellationToken token)
    {
        uint ctrl = await control.OpenChannelAsync(Daemon, token).ConfigureAwait(false);
        uint main = await test.OpenChannelAsync(Daemon, token).ConfigureAwait(false);
        static DtxAuxArg Arg(object value) => DtxAuxArg.Archived(value);
        Task<DtxMessage> Control(string method, params DtxAuxArg[] args) =>
            control.Connection.InvokeAsync(ctrl, method, args, cancellationToken: token);
        if (major >= 17)
        {
            await Control("_IDE_initiateControlSessionWithCapabilities:", Arg(new Instance("XCTCapabilities",
                new() { ["capabilities-dictionary"] = new Map() }))).ConfigureAwait(false);
            await test.Connection.InvokeAsync(main, "_IDE_initiateSessionWithIdentifier:capabilities:",
                [Arg(id), Arg(configuration.Fields["IDECapabilities"]!)], cancellationToken: token).ConfigureAwait(false);
        }
        else
        {
            await Control("_IDE_initiateControlSessionWithProtocolVersion:", Arg(Protocol)).ConfigureAwait(false);
            await test.Connection.InvokeAsync(main, "_IDE_initiateSessionWithIdentifier:forClient:atPath:protocolVersion:",
                [Arg(id), Arg("iMobileDevice"), Arg("/Applications/Xcode.app/Contents/Developer/usr/bin/xcodebuild"), Arg(Protocol)],
                cancellationToken: token).ConfigureAwait(false);
        }
        int pid = await launch(token).ConfigureAwait(false);
        if (major < 17) await Task.Delay(1000, token).ConfigureAwait(false);
        var auth = major >= 12 ? await Control("_IDE_authorizeTestSessionWithProcessID:", Arg(pid)).ConfigureAwait(false) :
            await Control("_IDE_initiateControlSessionForTestProcessID:protocolVersion:", Arg(pid), Arg(Protocol)).ConfigureAwait(false);
        if (auth.Payload is false or 0L or 0UL) throw new IOException("Device declined the XCTest session.");
        async Task WaitAsync(Task target)
        {
            var winner = await Task.WhenAny(target, finished.Task, test.Connection.Completion, control.Connection.Completion)
                .WaitAsync(token).ConfigureAwait(false);
            if (finished.Task.IsCompleted) await finished.Task.ConfigureAwait(false);
            else if (winner != target)
                throw new IOException("XCTest disconnected before finishing.", test.Connection.TerminalError ?? control.Connection.TerminalError);
        }
        await WaitAsync(driver.Task).WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        if (!finished.Task.IsCompleted)
        {
            await test.Connection.InvokeAsync(await driver.Task.ConfigureAwait(false), "_IDE_startExecutingTestPlanWithProtocolVersion:",
                [Arg(Protocol)], false, token).ConfigureAwait(false);
            await WaitAsync(finished.Task).ConfigureAwait(false);
        }
    }
}

public static partial class InstalledXCTestRunner
{
    public static async Task RunManagedAsync(LockdownClient lockdown, string runnerBundle, string? targetBundle = null,
        IReadOnlyDictionary<string, string>? environment = null, TextWriter? log = null, CancellationToken token = default,
        RemoteServiceDiscoveryClient? rsd = null)
    {
        if (targetBundle == runnerBundle) throw new ArgumentException("Choose a distinct test target.");
        if (!int.TryParse((await lockdown.GetStringValueAsync("ProductVersion", cancellationToken: token).ConfigureAwait(false))?.Split('.')[0],
            out int major) || major < 11) throw new NotSupportedException("Managed XCTest requires iOS 11 or later.");
        await using var apps = await InstallationProxyClient.ConnectAsync(lockdown, token).ConfigureAwait(false);
        var installed = await apps.QueryAsync(targetBundle == null ? [runnerBundle] : [runnerBundle, targetBundle],
            cancellationToken: token).ConfigureAwait(false);
        string Property(string bundle, string key) => installed.SingleOrDefault(a => a.BundleIdentifier == bundle)?.Properties.GetString(key)
            ?? throw new IOException($"Missing {key} for installed test application {bundle}.");
        string executable = Property(runnerBundle, "CFBundleExecutable");
        if (!executable.EndsWith("-Runner", StringComparison.Ordinal) || executable.Length <= 7 || executable.Contains('/'))
            throw new InvalidDataException("Expected an installed XCTest runner.");
        string module = executable[..^7], path = Property(runnerBundle, "Path");
        string testPath = $"{path}/PlugIns/{module}.xctest";
        var id = Guid.NewGuid();
        string name = id.ToString().ToUpperInvariant();
        string file = $"/tmp/{name}.xctestconfiguration";
        var config = ManagedXCTest.Configuration(id, module, testPath, major, targetBundle,
            targetBundle == null ? null : Property(targetBundle, "Path"));
        var run = new ManagedXCTest(config, log);
        var env = new Dictionary<string,string>
        {
            ["XCTestBundlePath"] = testPath, ["XCTestSessionIdentifier"] = name,
            ["NSUnbufferedIO"] = "YES", ["OS_ACTIVITY_DT_MODE"] = "YES",
            ["DYLD_FRAMEWORK_PATH"] = path + "/Frameworks:" + (major >= 17 ? "/System/Developer/Library/Frameworks:" : ""),
            ["DYLD_LIBRARY_PATH"] = path + "/Frameworks" + (major >= 17 ? ":/System/Developer/usr/lib" : ""),
            ["XCTestConfigurationFilePath"] = major >= 17 ? "" : Property(runnerBundle, "Container") + file
        };
        if (major >= 17) env["XCTestManagerVariant"] = "DDI";
        if (environment != null) foreach (var (k,v) in environment) env[k] = v;
        await using var instruments = rsd == null ? await DvtClient.ConnectAsync(lockdown, token).ConfigureAwait(false)
            : await DvtClient.ConnectAsync(rsd, token).ConfigureAwait(false);
        rsd ??= instruments.SessionRsd;
        async Task<DvtClient> OpenAsync()
        {
            var stream = rsd == null ? await lockdown.OpenServiceAsync(major < 14 ? "com.apple.testmanagerd.lockdown" :
                "com.apple.testmanagerd.lockdown.secure", false, major < 14, token).ConfigureAwait(false) :
                await rsd.ConnectToServiceAsync("com.apple.dt.testmanagerd.remote", token).ConfigureAwait(false);
            return await DvtClient.OpenAsync(stream, token, run.Dispatch).ConfigureAwait(false);
        }
        await using var control = await OpenAsync().ConfigureAwait(false);
        await using var test = await OpenAsync().ConfigureAwait(false);
        await using var container = major >= 17 ? null : await AppContainer.OpenAsync(lockdown, runnerBundle, AppContainerScope.Container, token).ConfigureAwait(false);
        int? existing = await instruments.GetApplicationProcessIdAsync(runnerBundle, token).ConfigureAwait(false);
        int pid = 0;
        bool completed = false;
        async Task<int> Launch(CancellationToken ct) => pid = await instruments.LaunchApplicationAsync(runnerBundle,
            ["-NSTreatUnknownArgumentsAsOpen", "NO", "-ApplePersistenceIgnoreState", "YES"], env, killExisting: false, token: ct).ConfigureAwait(false);
        try
        {
            if (container != null) await container.WriteAllBytesAsync(file, NsKeyedArchiver.Archive(config), token).ConfigureAwait(false);
            await run.RunAsync(control, test, id, major, Launch, token).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if (pid > 0 && pid != existing && !completed)
            {
                try
                {
                    if (await instruments.GetApplicationProcessIdAsync(runnerBundle, cleanup.Token).ConfigureAwait(false) == pid)
                        await instruments.SignalProcessAsync(pid, 15, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { log?.WriteLine(e.Message); }
            }
            if (container != null)
            {
                try { await container.RemovePathAsync(file, cleanup.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { log?.WriteLine(e.Message); }
            }
        }
    }
}
