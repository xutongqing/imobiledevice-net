namespace iMobileDevice.Tools;

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;

internal static class DeviceCommands
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new HexConverter() } };
    private sealed class HexConverter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, byte[] data, JsonSerializerOptions options)
        {
            writer.WriteStartObject(); writer.WriteString("$hex", Hex(data)); writer.WriteEndObject();
        }
    }
    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
    internal static object? Value(PlistNode? node) => node switch
    {
        null => null, PlistDictionary d => d.ToDictionary(kv => kv.Key, kv => Value(kv.Value)),
        PlistArray a => a.Select(Value).ToArray(), PlistData d => d.Value, PlistBoolean b => b.Value,
        PlistInteger i when i.IsUnsigned => i.UInt64Value, PlistInteger i => i.Int64Value,
        PlistReal r => r.Value, PlistString s => s.Value, PlistDate d => d.Value, PlistUid uid => uid.Value,
        _ => throw new InvalidDataException("Unknown property list value.")
    };
    internal static System.Text.Json.Nodes.JsonNode? ToJson(PlistNode node) => JsonSerializer.SerializeToNode(Value(node), JsonOptions);
    internal static void Print(object? value) => Console.WriteLine(JsonSerializer.Serialize(value is PlistNode n ? Value(n) : value, JsonOptions));
    internal static bool OnOff(string value) => value.ToLowerInvariant() switch { "on" => true, "off" => false, _ => throw new ArgumentException("Expected on or off.") };

    internal static async Task CreateKeybagAsync(string path, string organization, CancellationToken token)
    {
        using var id = MobileConfigClient.CreateSupervisionIdentity(organization);
        using var key = id.GetRSAPrivateKey()!;
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var stream = new FileStream(temp, options))
        {
            try
            {
                var pem = Encoding.ASCII.GetBytes(key.ExportRSAPrivateKeyPem() + "\n" + id.ExportCertificatePem() + "\n");
                try { await stream.WriteAsync(pem, token); } finally { CryptographicOperations.ZeroMemory(pem); }
            }
            catch { stream.Close(); File.Delete(temp); throw; }
        }
        try { File.Move(temp, path); } finally { File.Delete(temp); }
    }

    internal static async Task LocationAsync(Arguments a, LocationSimulation location, bool hold, CancellationToken token)
    {
        switch (a.Command.Split(' ')[^1])
        {
            case "clear": await location.ClearAsync(token); return;
            case "set": await location.SetAsync(double.Parse(a[0], CultureInfo.InvariantCulture), double.Parse(a[1], CultureInfo.InvariantCulture), token); break;
            case "play": await location.PlayAsync(a[0], a.Positionals.Count > 1 ? int.Parse(a[1]) : 0, a.Has("--disable-sleep"), token); break;
        }
        if (hold) await Task.Delay(Timeout.Infinite, token);
    }

    internal static async Task IdamAsync(Arguments args, Stream stream, CancellationToken token)
    {
        bool? enabled = args.Command == "idam configuration-inquiry" ? null : args.Command == "idam enable";
        var reply = await DeviceServiceOperations.ConfigureIdamAsync(stream, enabled, token);
        if (!enabled.HasValue) Print(reply);
    }

    internal static async Task CryptexAsync(Arguments a, CryptexClient client, CancellationToken token)
    {
        ulong? Number(string key) => a.Value(key) is { } value ? ulong.Parse(value, CultureInfo.InvariantCulture) : null;
        switch (a.Command)
        {
            case "cryptex auto-install":
                var installed = await client.InstallDeveloperImageAsync(a.Value("--restore-dir"), token);
                Print(new { identifier = installed.Identifier, version = installed.Version });
                break;
            case "cryptex list": Print((await client.ListAsync(token)).Select(c => new { identifier = c.Identifier, version = c.Version })); break;
            case "cryptex personalization-identifiers": Print(await client.GetPersonalizationIdentifiersAsync(token)); break;
            case "cryptex nonce": Print(await client.GetNonceAsync(Number("--nonce-domain"), Number("--nonce-domain-handle"), token)); break;
            case "cryptex roll-nonce": await client.RollNonceAsync(Number("--nonce-domain"), Number("--nonce-domain-handle"), token); break;
            case "cryptex uninstall": await client.UninstallAsync(a[0], a.Value("--version"), token); break;
        }
    }

    internal static async Task MounterAsync(Arguments a, MobileImageMounterClient client, CancellationToken token)
    {
        switch (a.Command)
        {
            case "mounter list":
                var images = await client.ListImagesAsync(token);
                foreach (var image in images.OfType<PlistDictionary>())
                    if (image.GetData("ImageSignature") is { } bytes) image["ImageSignature"] = Hex(bytes);
                Print(images); break;
            case "mounter lookup":
                if (await client.LookupImageAsync(a[0], token) is { } signature) Print(signature);
                else Console.Error.WriteLine($"Disk image of type {a[0]} is not mounted.");
                break;
            case "mounter query-developer-mode-status": Print(await client.GetDeveloperModeStatusAsync(token)); break;
            case "mounter query-nonce": Print(await client.GetNonceAsync(a.Value("--image-type"), token)); break;
            case "mounter query-personalization-identifiers": Print(await client.GetPersonalizationIdentifiersAsync(cancellationToken: token)); break;
            case "mounter query-personalization-manifest": Print(await client.GetMountedManifestsAsync(token)); break;
            case "mounter roll-personalization-nonce": case "mounter roll-cryptex-nonce":
                await client.RollNonceAsync(a.Command == "mounter roll-cryptex-nonce", token); break;
            case "mounter umount-developer": case "mounter umount-personalized":
                await client.UnmountAsync(a.Command == "mounter umount-personalized", token); break;
            case "mounter mount-personalized": await client.MountPersonalizedAsync(a[0], a[1], a[2], token); break;
            case "mounter auto-mount": await client.AutoMountAsync(a.Value("--xcode"), a.Value("--version"), a.Value("--image"), a.Toggle("--replace", false), token); break;
            case "mounter mount-developer": await client.MountDeveloperAsync(a[0], a[1], token); break;
            default: throw new ArgumentException(a.Command);
        }
    }

    internal static async Task CoreAsync(Arguments a, RemoteServiceDiscoveryClient rsd, CancellationToken token)
    {
        if (DisplayCommands.IsHostCapture(a))
        {
            await DisplayCommands.CaptureAsync(a, null, rsd, token);
            return;
        }
        var client = new CoreDeviceClient(rsd);
        float Dimension(string key, float fallback) => a.Value(key) is { } s ? float.Parse(s, CultureInfo.InvariantCulture) : fallback;
        switch (a.Command["developer core-device ".Length..])
        {
            case "display serve-web": case "display serve-vnc":
                await DisplayCommands.RunAsync(a, client, token);
                break;
            case "display start-video-stream": case "display start-audio-stream":
                bool video = a.Command.EndsWith("start-video-stream");
                double duration = double.Parse(a.Value("--duration") ?? (video ? "5" : "10"), CultureInfo.InvariantCulture);
                string target = Path.GetFullPath(a[0]);
                string temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
                bool ownsTemp = false;
                try
                {
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        ownsTemp = true;
                        long packets = await client.CaptureMediaAsync(output, video, TimeSpan.FromSeconds(duration),
                            a.Value("--display-id") is string id ? long.Parse(id, CultureInfo.InvariantCulture) : null,
                            checked((ushort)a.Number("--port", 0)), token);
                        if (packets == 0) throw new IOException("No media packets received. Output file was not replaced.");
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, target, overwrite: true);
                    ownsTemp = false;
                }
                finally { if (ownsTemp) File.Delete(temp); }
                break;
            case "launch-application":
                var env = new Dictionary<string, string>();
                foreach (string entry in a.Values("--env"))
                {
                    var parts = entry.Split('=', 2);
                    if (parts.Length != 2) throw new ArgumentException("Expected --env KEY=VALUE.");
                    env[parts[0]] = parts[1];
                }
                bool attach = a.Toggle("--console", false);
                var (stdioId, socket) = attach ? await client.OpenStdioAsync(token) : (Guid.Empty, null);
                await using (socket)
                {
                    var result = await client.LaunchApplicationAsync(a[0], a.Positionals.Skip(1), a.Toggle("--kill-existing", true),
                        a.Toggle("--suspended", false), env, stdioIdentifier: attach ? stdioId : null, token: token);
                    if (socket == null) Print(result); else await socket.CopyToAsync(Console.OpenStandardOutput(), token);
                }
                break;
            case "sysdiagnose": await DownloadSysdiagnoseAsync(a[0], rsd, client, a.Has("--xpc"), token); break;
            case "copy":
                await new CoreDevicePasteboard(rsd).SetTextAsync(a.Optional ?? await Console.In.ReadToEndAsync(token), a.Value("--pasteboard") ?? "general", token);
                break;
            case "paste":
                var snapshot = await new CoreDevicePasteboard(rsd).GetAsync(a.Value("--pasteboard") ?? "general", token: token);
                if (a.Has("--raw")) Print(snapshot); else Console.Write(CoreDevicePasteboard.ReadText(snapshot));
                break;
            case "hid button": await new CoreDeviceHid(rsd).SendButtonAsync(a[0], ButtonState(a.Positionals.ElementAtOrDefault(1)), token); break;
            case "hid raw-button": await new CoreDeviceHid(rsd).SendButtonAsync(checked((ushort)Unsigned(a[0])), checked((ushort)Unsigned(a[1])),
                ButtonState(a.Positionals.ElementAtOrDefault(2)), token: token); break;
            case "universal-hid-service list-connected": Print(await new CoreDeviceHid(rsd).ListConnectedAsync(token)); break;
            case "universal-hid-service send-report":
                await new CoreDeviceHid(rsd).SendReportAsync(Unsigned(a[0]), Convert.FromHexString(string.Concat(a[1].Where(c => !char.IsWhiteSpace(c)))), token);
                break;
            case var action when action.StartsWith("universal-hid-service ", StringComparison.Ordinal):
                await HidCommands.RunAsync(a, client, token);
                break;
            case "monitor-standby-state": await foreach (var item in client.WatchStandbyAsync(token)) Print(item); break;
            case "get-auth-listing-identifiers": Print(await client.GetAuthListingIdentifiersAsync(token)); break;
            case "get-motion-capabilities": Print(await client.GetMotionCapabilitiesAsync(token)); break;
            case "monitor-motion-state": await foreach (var item in client.WatchMotionStateAsync(token)) Print(item); break;
            case "monitor-hinge-angle": case "monitor-spatial-orientation":
                double threshold = double.Parse(a.Value("--threshold") ?? "1", CultureInfo.InvariantCulture);
                var interval = TimeSpan.FromSeconds(double.Parse(a.Value("--interval") ?? "0.1", CultureInfo.InvariantCulture));
                var updates = a.Command.EndsWith("hinge-angle", StringComparison.Ordinal)
                    ? client.WatchHingeAngleAsync(threshold, interval, token) : client.WatchSpatialOrientationAsync(threshold, interval, token);
                await foreach (var item in updates) Print(item);
                break;
            case "screen-capture record": await CoreDeviceCommands.RecordAsync(a, client, token); break;
            case "hid tap": case "hid drag": await CoreDeviceCommands.GestureAsync(a, new CoreDeviceHid(rsd), token); break;
            case "get-device-info": Print(await client.GetDeviceInfoAsync(token)); break;
            case "get-display-info": Print(await client.GetDisplayInfoAsync(token)); break;
            case "get-lockstate": Print(await client.GetLockStateAsync(token)); break;
            case "query-mobilegestalt": Print(await client.QueryMobileGestaltAsync(a.Positionals, token)); break;
            case "monitor-display-info": await foreach (var update in client.WatchDisplaysAsync(token)) Print(update); break;
            case "stream-processes":
                var processes = new List<object?>();
                await foreach (var process in client.StreamProcessesAsync(token)) processes.Add(process);
                Print(processes);
                break;
            case "list-processes": Print(await client.ListProcessesAsync(token)); break;
            case "list-apps": Print(await client.ListApplicationsAsync(token)); break;
            case "uninstall": await client.UninstallAsync(a[0], token); break;
            case "send-signal-to-process": Print(await client.SignalProcessAsync(int.Parse(a[0]), int.Parse(a[1]), token)); break;
            case "fetch-app-icon":
                float width = Dimension("--width", 60), height = Dimension("--height", 60), scale = Dimension("--scale", 2);
                var png = a.Has("--app-path")
                    ? await client.GetAppIconByPathAsync(a[0], width, height, scale, !a.Has("--no-placeholder"), token)
                    : await client.GetAppIconAsync(a[0], width, height, scale, !a.Has("--no-placeholder"), token);
                await File.WriteAllBytesAsync(a[1], png, token);
                break;
            case "screen-capture screenshot": await File.WriteAllBytesAsync(a[0], await client.CaptureScreenshotAsync(a.Value("--display-unique-id"), token), token); break;
            case "user-interface-style":
                if (a.Optional == null) Print(await client.GetInterfaceStyleAsync(token)); else await client.SetInterfaceStyleAsync(a[0], token);
                break;
            case "rotate": Print(await client.RotateAsync(a.Optional ?? "left", token)); break;
            case "display get-media-support-info": Print(await client.GetMediaSupportAsync(token)); break;
            case "display get-media-stream-server-status": Print(await client.GetMediaStreamStatusAsync(token)); break;
            case "location available-scenarios": Print(await client.GetLocationScenariosAsync(token)); break;
            default: await CoreFilesAsync(a, rsd, token); break;
        }
    }

    private static async Task DownloadSysdiagnoseAsync(string output, RemoteServiceDiscoveryClient rsd, CoreDeviceClient client, bool xpc, CancellationToken token)
    {
        string target = Path.GetFullPath(output);
        if (!Directory.Exists(target) && !File.Exists(target)) throw new FileNotFoundException("Specify an existing output file or directory.", target);
        if (xpc)
        {
            bool directory = Directory.Exists(target);
            string stage = Path.Combine(directory ? target : Path.GetDirectoryName(target)!, Path.GetRandomFileName());
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var archive = new FileStream(stage, options);
            try
            {
                await using (archive)
                {
                    var details = await client.CaptureSysdiagnoseToAsync(archive, token: token);
                    if (directory) target = Path.Combine(target, details.Filename);
                }
                File.Move(stage, target, true);
            }
            finally { File.Delete(stage); }
            return;
        }
        var (name, length) = await client.CaptureSysdiagnoseAsync(token: token);
        if (Directory.Exists(target)) target = Path.Combine(target, name);
        var mux = new UsbmuxdClient();
        UsbmuxdDeviceInfo? device = null;
        if (rsd.UniqueDeviceId is { Length: > 0 } udid)
        {
            try { device = await mux.SelectDeviceAsync(udid, cancellationToken: token); }
            catch (Exception ex) when (ex is UsbmuxdException or IOException or System.Net.Sockets.SocketException) { }
        }
        await using var lockdown = device == null ? null : await LockdownClient.ConnectAsync(mux, device, cancellationToken: token);
        await using var afc = new AfcClient(lockdown == null
            ? await rsd.OpenCheckedServiceAsync(CrashReportsClient.CopyServiceName + ".shim.remote", token)
            : await lockdown.ConnectToServiceAsync(CrashReportsClient.CopyServiceName, cancellationToken: token));
        string temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try
            {
                await afc.CopyFileToAsync("/DiagnosticLogs/sysdiagnose/" + name, file, token);
                if (file.Length != length) throw new EndOfStreamException("Sysdiagnose download length does not match the device response.");
            }
            catch { file.Close(); File.Delete(temp); throw; }
        }
        try { File.Move(temp, target, true); } finally { File.Delete(temp); }
    }

    private static HidButtonState ButtonState(string? state) => state switch
    {
        null or "press" => HidButtonState.Press, "down" => HidButtonState.Down, "up" => HidButtonState.Up, "canceled" => HidButtonState.Canceled,
        _ => throw new ArgumentException($"Unknown button state {state}.")
    };

    internal static ulong Unsigned(string value) => value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : ulong.Parse(value, CultureInfo.InvariantCulture);

    private static async Task CoreFilesAsync(Arguments a, RemoteServiceDiscoveryClient rsd, CancellationToken token)
    {
        var domain = a[0] switch
        {
            "appDataContainer" => CoreDeviceFileDomain.AppDataContainer, "appGroupDataContainer" => CoreDeviceFileDomain.AppGroupDataContainer,
            "systemCrashLogs" => CoreDeviceFileDomain.SystemCrashLogs, "temporary" => CoreDeviceFileDomain.Temporary,
            _ => throw new ArgumentException("Unknown CoreDevice file domain.")
        };
        var files = new CoreDeviceFiles(rsd, domain, a.Value("--identifier") ?? "");
        long? Seconds(string key) => a.Value(key) is { } s ? long.Parse(s, CultureInfo.InvariantCulture) : null;
        switch (a.Command["developer core-device ".Length..])
        {
            case "list-directory": Print(await files.ListDirectoryAsync(a[1], token)); break;
            case "propose-empty-file":
                await files.ProposeEmptyFileAsync(a[1], a.Number("--file-permissions",420), a.Number("--uid",501), a.Number("--gid",501),
                    Seconds("--creation-time"), Seconds("--last-modification-time"), token); break;
            case "create-directory": await files.CreateDirectoryAsync(a[1], token); break;
            case "remove-directory": await files.RemoveDirectoryAsync(a[1], token); break;
            case "remove-file": await files.RemoveFileAsync(a[1], token); break;
            case "rename": await files.RenameAsync(a[1], a[2], token); break;
            case "create-symlink": await files.CreateSymlinkAsync(a[1], a[2], token); break;
            case "stat":
                var attributes = await files.GetAttributesAsync(a[1], !a.Has("--no-follow-symlinks"), token);
                foreach (string key in new[] { "creationTime", "modificationTime", "accessTime" })
                    if (attributes[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var seconds))
                        attributes[key] = PlistDate.AppleEpoch.AddSeconds(seconds);
                Print(attributes); break;
            case "read-file":
                if (a.Value("--output") is { } output)
                {
                    string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetRandomFileName());
                    try
                    {
                        await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            await files.CopyFileToAsync(a[1], stream, token);
                        File.Move(temp, output, true);
                    }
                    finally { File.Delete(temp); }
                }
                else await files.CopyFileToAsync(a[1], Console.OpenStandardOutput(), token);
                break;
            case "write-file":
                await using (var input = File.OpenRead(a[2])) await files.WriteFileAsync(a[1], input, token);
                break;
            case "watch":
                await foreach (var change in files.WatchAsync(a.Positionals.Skip(1), token))
                    Print(new { @event = change.EventType, path = change.RelativePath });
                break;
            default: throw new ArgumentException(a.Command);
        }
    }

    internal static async Task ArbitrationAsync(Arguments a, Stream stream, CancellationToken token)
    {
        await using var client = new DeviceArbitrationClient(stream);
        switch (a.Command)
        {
            case "developer arbitration version": Print(await client.GetVersionAsync(token)); break;
            case "developer arbitration check-in":
                await client.CheckInAsync(a[0], a.Has("--force"), token);
                await Task.Delay(Timeout.Infinite, token); break;
            case "developer arbitration check-out": await client.CheckOutAsync(token); break;
            default: throw new ArgumentException(a.Command);
        }
    }
}
