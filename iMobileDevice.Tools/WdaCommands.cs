namespace iMobileDevice.Tools;

using System.Globalization;
using iMobileDevice.Managed.Lockdown;
using System.Xml;
using iMobileDevice.Managed.RemoteXpc;
using System.Xml.Linq;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;

internal static class WdaCommands
{
    internal static async Task RunAsync(Arguments a, UsbmuxdClient mux, UsbmuxdDeviceInfo device, CancellationToken token, RemoteServiceDiscoveryClient? rsd = null)
    {
        if (a.Command == "developer dvt xcuitest" || a.Value("--xctrunner") != null)
        {
            await using var lockdown = await LockdownClient.ConnectAsync(mux, device, cancellationToken: token);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task Start(string bundle, string? target = null, Dictionary<string,string>? environment = null, TextWriter? output = null)
            {
                string mode = a.Value("--runner") ?? (OperatingSystem.IsMacOS() && rsd == null ? "xcode" : "managed");
                return mode switch
                {
                    "managed" => InstalledXCTestRunner.RunManagedAsync(lockdown, bundle, target, environment, output, lifetime.Token, rsd),
                    "xcode" when OperatingSystem.IsMacOS() => InstalledXCTestRunner.RunAsync(lockdown, bundle, target, environment, output, lifetime.Token),
                    _ => throw new ArgumentException("Select --runner managed or, on macOS, --runner xcode.")
                };
            }
            if (a.Command == "developer dvt xcuitest")
            {
                if (a.Value("--timeout") is { } duration) lifetime.CancelAfter(TimeSpan.FromSeconds(double.Parse(duration, CultureInfo.InvariantCulture)));
                var env = new Dictionary<string,string>();
                foreach (var entry in a.Values("--env"))
                {
                    var pair = entry.Split('=', 2);
                    if (pair.Length != 2) throw new ArgumentException("Expected --env KEY=VALUE.");
                    env[pair[0]] = pair[1];
                }
                using var log = a.Value("--output-log") is { } file ? new StreamWriter(file) { AutoFlush = true } : null;
                await Start(a[0], a.Value("--target-bundle-id"), env, log);
                return;
            }
            var runner = Start(a.Value("--xctrunner")!);
            try
            {
                using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
                ready.CancelAfter(TimeSpan.FromSeconds(30));
                var started = WaitForPortAsync(mux, device.DeviceId, checked((ushort)a.Number("--port", 8100)), ready.Token);
                try
                {
                    if (await Task.WhenAny(runner, started) == runner)
                    {
                        await runner;
                        throw new IOException("XCTest exited before WDA became reachable.");
                    }
                    await started;
                }
                finally
                {
                    ready.Cancel();
                    await started.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                var command = ExecuteAsync(a, mux, device, lifetime.Token);
                try
                {
                    if (await Task.WhenAny(command, runner) == runner)
                    {
                        await runner;
                        throw new IOException("XCTest exited during the WebDriverAgent request.");
                    }
                    await command;
                }
                finally { lifetime.Cancel(); await command.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            }
            finally { lifetime.Cancel(); await runner.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            return;
        }
        await ExecuteAsync(a, mux, device, token);
    }

    private static async Task WaitForPortAsync(UsbmuxdClient mux, int device, ushort port, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { await using var stream = await mux.ConnectAsync(device, port, token); return; }
            catch (UsbmuxdException e) when (e.ResultCode == UsbmuxdResultCode.ConnectionRefused) { await Task.Delay(100, token); }
        }
    }

    private static async Task ExecuteAsync(Arguments a, UsbmuxdClient mux, UsbmuxdDeviceInfo device, CancellationToken token)
    {
        using var wda = new WebDriverAgentClient(mux, device, checked((ushort)a.Number("--port", 8100)),
            TimeSpan.FromSeconds(double.Parse(a.Value("--timeout") ?? "10", CultureInfo.InvariantCulture)));
        wda.SessionId = a.Value("--session-id");
        if (wda.SessionId == null && a.Command is "developer wda tap" or "developer wda type" or "developer wda swipe" or "developer wda window-size" or "developer wda press")
            await wda.StartSessionAsync(a.Value("--bundle-id"), token);
        switch (a.Command)
        {
            case "developer wda launch": Console.WriteLine(await wda.StartSessionAsync(a[0], token)); break;
            case "developer wda status": Program.Json(await wda.GetStatusAsync(token)); break;
            case "developer wda window-size": Program.Json(await wda.GetWindowSizeAsync(token)); break;
            case "developer wda tap": await wda.ClickAsync(await wda.FindElementAsync(a.Value("--using") ?? "accessibility id", a[0], token), token); break;
            case "developer wda type": await wda.SendKeysAsync(a[0], token); break;
            case "developer wda press": foreach (var name in a.Positionals) await wda.PressButtonAsync(name, token); break;
            case "developer wda unlock": await wda.UnlockAsync(token); break;
            case "developer wda swipe":
                await wda.SwipeAsync(int.Parse(a[0]), int.Parse(a[1]), int.Parse(a[2]), int.Parse(a[3]),
                    double.Parse(a.Value("--duration") ?? "0.2", CultureInfo.InvariantCulture), token); break;
            case "developer wda screenshot": await File.WriteAllBytesAsync(a[0], await wda.GetScreenshotAsync(token), token); break;
            case "developer wda list-items": Program.Json(Items(await wda.GetSourceAsync(token), a)); break;
            default: throw new ArgumentException(a.Command);
        }
    }

    private static IEnumerable<object> Items(string source, Arguments a)
    {
        var types = a.Values("--types").SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToArray();
        if (types.Length == 0) types = ["Button", "Icon", "Cell", "Link", "Switch", "TextField", "SecureTextField", "Image"];
        var clickable = types.Select(t => t.StartsWith("XCUIElementType", StringComparison.Ordinal) ? t : "XCUIElementType"+t).ToHashSet();
        using var reader = XmlReader.Create(new StringReader(source), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        foreach (var el in XDocument.Load(reader).Descendants())
        {
            string type = el.Name.LocalName;
            string? Attr(string key) => (string?)el.Attribute(key);
            if (a.Has("--hittable-only") && Attr("hittable") != "true") continue;
            if (a.Has("--clickable") && (!clickable.Contains(type) || Attr("enabled") != "true" || Attr("visible") != "true")) continue;
            var bounds = new[] { "x", "y", "width", "height" }.ToDictionary(k => k, Attr);
            var rect = a.Has("--with-rect") && bounds.Values.Any(v => v != null) ? bounds : null;
            if (!(new[] { "name", "label", "value" }.Any(k => !string.IsNullOrEmpty(Attr(k)))) && rect == null) continue;
            var item = new[] { "name", "label", "value", "enabled", "visible", "hittable" }.ToDictionary(k => k, k => (object?)Attr(k));
            item["type"] = type;
            if (a.Has("--with-rect")) item["rect"] = rect;
            yield return item;
        }
    }
}
