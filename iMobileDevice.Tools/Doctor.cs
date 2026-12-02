using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Diagnostics;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

namespace iMobileDevice.Tools;

internal static class Doctor
{
    private sealed record Check(string scope, string title, string status, string detail);
    internal static async Task<bool> IsImageMountedAsync(Stream stream, string imageType, CancellationToken token)
    {
        var wire = new PlistServiceWire(stream);
        var reply = await wire.ExchangeDictionaryAsync(new PlistDictionary { ["Command"] = "LookupImage", ["ImageType"] = imageType }, token);
        if (reply.GetBoolean("ImagePresent") != false && (reply.GetArray("ImageSignature") is { Count: > 0 } ||
            reply.GetData("ImageSignature") is { Length: > 0 })) return true;
        // Current iOS can return an empty signature for a mounted personalized image.
        var images = await wire.ExchangeDictionaryAsync(new PlistDictionary { ["Command"] = "CopyDevices" }, token);
        return images.GetArray("EntryList")?.OfType<PlistDictionary>().Any(entry => entry.GetString("DiskImageType") == imageType) == true;
    }

    private static string Normalize(string serial) => serial.Replace("-", "").ToUpperInvariant();

    private static async Task<string[]> HostUsbAsync(CancellationToken token)
    {
        var serials = new HashSet<string>();
        if (OperatingSystem.IsLinux())
        {
            foreach (string path in Directory.EnumerateDirectories("/sys/bus/usb/devices"))
                if (File.Exists(Path.Combine(path, "serial")) && File.Exists(Path.Combine(path, "idVendor")) &&
                    (await File.ReadAllTextAsync(Path.Combine(path, "idVendor"), token)).Trim() == "05ac")
                    Add((await File.ReadAllTextAsync(Path.Combine(path, "serial"), token)).Trim());
        }
        else
        {
            string xml = await CommandAsync("/usr/sbin/ioreg", ["-a", "-r", "-c", "IOUSBHostDevice", "-l"], token);
            if (!string.IsNullOrWhiteSpace(xml))
                foreach (var node in PlistSerializer.Parse(System.Text.Encoding.UTF8.GetBytes(xml)).AsArray()) Walk(node);
        }
        return serials.ToArray();

        void Add(string? candidate)
        {
            if (candidate == null) return;
            string s = Normalize(candidate);
            if (s.Length is 24 or 40 && s.All(Uri.IsHexDigit)) serials.Add(s);
        }
        void Walk(PlistNode node)
        {
            if (node is not PlistDictionary d) return;
            if (d.GetInt64("idVendor") == 0x05ac || d.GetString("USB Vendor Name") == "Apple Inc.") Add(d.GetString("USB Serial Number"));
            if (d.GetArray("IORegistryEntryChildren") is { } children) foreach (var child in children) Walk(child);
        }
    }

    private static async Task<string> CommandAsync(string program, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new IOException($"Cannot start {program}.");
        using var cancel = token.Register(() => { try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var output = child.StandardOutput.ReadToEndAsync(token);
        var error = child.StandardError.ReadToEndAsync(token);
        await Task.WhenAll(output, error, child.WaitForExitAsync(token));
        if (child.ExitCode != 0) throw new IOException(error.Result.Trim());
        return output.Result;
    }

    internal static async Task<int> RunAsync(Arguments args, UsbmuxdClient mux, CancellationToken token)
    {
        var limit = TimeSpan.FromSeconds(args.Number("--timeout", 5));
        var report = await DeviceConnectionDiagnostics.InspectAsync(mux, args.Value("--udid"), timeout: limit, cancellationToken: token);
        var checks = new List<Check>();
        bool ok = report.Status is DiscoveryStatus.DevicesFound or DiscoveryStatus.NoDevices or DiscoveryStatus.NoMatch;
        checks.Add(new("host", "usbmux daemon", ok ? "ok" : "problem", $"{report.Endpoint}: {report.Status} {report.Detail}"));
        checks.Add(new("host", "USB devices", "info", $"{report.Devices.Count(d => d.Device.ConnectionType == UsbmuxdConnectionType.Usb)} matching USB route(s)"));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            await Probe("host", "Device plugged in", async ct =>
            {
                var serials = await HostUsbAsync(ct);
                if (args.Value("--udid") is string serial)
                    serials = serials.Where(s => Normalize(s) == Normalize(serial)).ToArray();
                var listed = report.Devices.Where(d => d.Device.ConnectionType == UsbmuxdConnectionType.Usb)
                    .Select(d => Normalize(d.Device.SerialNumber)).ToHashSet();
                int missing = serials.Count(s => !listed.Contains(Normalize(s)));
                if (missing > 0) throw new IOException($"{missing} USB device(s) visible to the OS but absent from usbmuxd");
                return $"{serials.Length} Apple mobile device(s) visible to the OS";
            }, "problem");
        await Probe("host", "Bonjour multicast", async ct =>
        {
            int sent = await BonjourClient.ProbeMulticastAsync(ct);
            return sent > 0 ? $"{sent} successful multicast sends" : throw new IOException("No multicast query could leave the host");
        }, "problem");
        await Probe("host", "Bonjour", async ct =>
        {
            var services = await new BonjourClient().BrowseAsync([BonjourServiceTypes.Remoted, BonjourServiceTypes.Mobdev2, BonjourServiceTypes.RemotePairing],
                limit / 2, ct);
            return $"{services.Count} advertisements";
        });
        await Probe("host", "Tunnel (tunneld)", async ct =>
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var result = await http.GetFromJsonAsync<JsonDocument>("http://127.0.0.1:49151/", ct);
            return result?.RootElement.ValueKind.ToString() ?? "No response";
        }, "not applicable");
        checks.Add(new("host", "Userspace tunnel", "ok", typeof(UserspaceTcpTunnel).Assembly.GetName().Name!));
        if (OperatingSystem.IsMacOS())
            await Probe("host", "Xcode devicectl", async ct =>
            {
                string output = await CommandAsync("/usr/bin/xcrun", ["devicectl", "list", "devices", "--timeout", "3"], ct);
                return output.Trim();
            });
        var store = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Apple", "Lockdown")
            : OperatingSystem.IsMacOS() ? "/var/db/lockdown" : "/var/lib/lockdown";
        await Probe("host", "Pair records", _ => Task.FromResult($"{Directory.GetFiles(store, "*.plist").Length} system record(s)"), "info");
        foreach (var result in report.Devices)
        {
            string scope = result.Device.SerialNumber;
            checks.Add(new(scope, "Lockdown", result.Status == DeviceConnectionStatus.Connected ? "ok" : "warning", result.Status.ToString()));
            if (result.Status != DeviceConnectionStatus.Connected) continue;
            if (!int.TryParse(result.Summary?.ProductVersion?.Split('.')[0], out int major)) continue;
            if (major >= 16) await Probe(scope, "Developer mode", async ct =>
            {
                await using var ld = await LockdownClient.ConnectAsync(mux, result.Device, cancellationToken: ct);
                return await ld.GetValueAsync("com.apple.security.mac.amfi", "DeveloperModeStatus", ct) is PlistBoolean { Value: true }
                    ? "enabled" : throw new InvalidOperationException("disabled");
            });
            await Probe(scope, "Developer image", async ct =>
            {
                await using var ld = await LockdownClient.ConnectAsync(mux, result.Device, cancellationToken: ct);
                await using var stream = await ld.ConnectToServiceAsync("com.apple.mobile.mobile_image_mounter", cancellationToken: ct);
                bool mounted = await IsImageMountedAsync(stream, major >= 17 ? "Personalized" : "Developer", ct);
                return mounted ? "mounted" : throw new InvalidOperationException("No image mounted");
            });
            if (Version.TryParse(result.Summary?.ProductVersion, out var os) && os >= new Version(17, 4))
                await Probe(scope, "CoreDevice tunnel / RSD", async ct =>
                {
                    await using var ld = await LockdownClient.ConnectAsync(mux, result.Device, cancellationToken: ct);
                    await using var tunnel = new UserspaceTcpTunnel(await CoreDeviceProxyClient.ConnectAsync(ld, ct));
                    await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tunnel, ct);
                    return $"{rsd.Services.Count} services";
                });
        }
        string environment = $"{RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}, iMobileDevice.Managed {typeof(LockdownClient).Assembly.GetName().Version}";
        if (args.Has("--json")) Program.Json(new { environment, checks });
        else { Console.WriteLine(environment); foreach (var c in checks) Console.WriteLine($"{c.status,-14} {c.scope}  {c.title}  {c.detail}"); }
        return checks.Any(c => c.status == "problem") ? 1 : 0;

        async Task Probe(string scope, string name, Func<CancellationToken,Task<string>> run, string failure = "warning")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(limit);
            try { checks.Add(new(scope, name, "ok", await run(deadline.Token))); }
            catch (Exception ex) when (!token.IsCancellationRequested) { checks.Add(new(scope, name, failure, ex.Message)); }
        }
    }
}
