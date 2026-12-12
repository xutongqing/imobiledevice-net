namespace iMobileDevice.Managed.RemoteXpc;

using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Afc;
using Map = System.Collections.Generic.Dictionary<string, object?>;

/// <summary>CoreDevice operations over the device's advertised RemoteXPC services.</summary>
public sealed partial class CoreDeviceClient(RemoteServiceDiscoveryClient rsd)
{
    private const string Prefix = "com.apple.coredevice.";
    private static string Service(string service) => Prefix + service;
    private static string Feature(string feature) => Prefix + "feature." + feature;

    internal static Map Request(string? feature, Map? input, string? action)
    {
        var request = new Map {
            ["CoreDevice.CoreDeviceDDIProtocolVersion"] = 2L,
            ["CoreDevice.coreDeviceVersion"] = new Map { ["components"] = new object[] { 629UL, 3UL },
                ["originalComponentsCount"] = 2L, ["stringValue"] = "629.3" },
            ["CoreDevice.deviceIdentifier"] = Guid.NewGuid().ToString(), ["CoreDevice.input"] = input ?? new(),
            ["CoreDevice.invocationIdentifier"] = Guid.NewGuid().ToString(),
        };
        if (feature != null)
        {
            request["CoreDevice.featureIdentifier"] = Feature(feature);
            request["CoreDevice.action"] = new Map();
        }
        if (action != null) request["CoreDevice.actionIdentifier"] = Prefix + "action." + action;
        return request;
    }

    private async Task<object> InvokeAsync(string service, string? feature, Map? input, CancellationToken token, string? action = null)
    {
        if (feature != null) rsd.RequireFeature(Service(service), Feature(feature));
        var response = await ExchangeAsync(service, Request(feature, input, action), token).ConfigureAwait(false);
        if (response.GetValueOrDefault("CoreDevice.output") is { } output) return output;
        throw ResponseError(response);
    }

    private async Task<Map> ExchangeAsync(string service, Map request, CancellationToken token)
    {
        await using var session = await rsd.OpenMessageServiceAsync(Service(service), token).ConfigureAwait(false);
        await session.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        return await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
    }

    private static IOException ResponseError(Map response)
    {
        var error = response.GetValueOrDefault("CoreDevice.error") as Map;
        var info = error?.GetValueOrDefault("userInfo") as Map;
        return new IOException($"CoreDevice request failed ({error?.GetValueOrDefault("code")}): {info?.GetValueOrDefault("NSLocalizedDescription") ?? "missing output"}");
    }

    private async IAsyncEnumerable<object?> StreamAsync(string service, string feature, Map? input, [EnumeratorCancellation] CancellationToken token)
    {
        rsd.RequireFeature(Service(service), Feature(feature));
        Guid sideChannel = Guid.NewGuid();
        var request = Request(feature, new Map { ["actualInput"] = input ?? new(), ["streamProxy"] = new Map { ["sideChannel"] = sideChannel } }, null);
        await using var session = await rsd.OpenMessageServiceAsync(Service(service), token).ConfigureAwait(false);
        await session.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        while (true)
        {
            var response = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
            if (response.GetValueOrDefault("XPCSideChannel.uniqueIdentifier") is Guid id && id != sideChannel)
                throw new InvalidDataException("Unexpected CoreDevice side channel.");
            if (response.GetValueOrDefault("CoreDevice.XPCMessageKey.sideChannelStatus") is not Map status) throw ResponseError(response);
            if (status.ContainsKey("receivedError")) throw new IOException($"CoreDevice rejected the {feature} stream.");
            if (status.ContainsKey("finishStreaming")) yield break;
            if (status.GetValueOrDefault("pushing") is not Map push || push.GetValueOrDefault("elements") is not List<object?> items)
                throw new InvalidDataException("Invalid CoreDevice stream batch.");
            foreach (var item in items) yield return item;
        }
    }

    public Task<object> GetDeviceInfoAsync(CancellationToken token = default) => InvokeAsync("deviceinfo", "getdeviceinfo", null, token);
    public Task<object> GetDisplayInfoAsync(CancellationToken token = default) => InvokeAsync("deviceinfo", "getdisplayinfo", null, token);
    public Task<object> GetLockStateAsync(CancellationToken token = default) => InvokeAsync("deviceinfo", "getlockstate", null, token);
    public Task<object> QueryMobileGestaltAsync(IEnumerable<string> keys, CancellationToken token = default) =>
        InvokeAsync("deviceinfo", "querymobilegestalt", new() { ["keys"] = keys.ToArray() }, token);
    public IAsyncEnumerable<object?> WatchDisplaysAsync(CancellationToken token = default) => StreamAsync("deviceinfo", "displayinfoupdates", null, token);
    public IAsyncEnumerable<object?> StreamProcessesAsync(CancellationToken token = default) => StreamAsync("appservice", "streamprocesslist", null, token);
    public async Task<IReadOnlyList<object?>> ListProcessesAsync(CancellationToken token = default) =>
        ((await InvokeAsync("appservice", "listprocesses", null, token).ConfigureAwait(false) as Map)?.GetValueOrDefault("processTokens") as List<object?>)
            ?? throw new InvalidDataException("CoreDevice returned no process tokens.");

    public async Task<object> ListApplicationsAsync(CancellationToken token = default)
    {
        var input = new Map { ["includeAppClips"] = true, ["includeRemovableApps"] = true, ["includeHiddenApps"] = true,
            ["includeInternalApps"] = true, ["includeDefaultApps"] = true, ["requireContainerAccess"] = false,
            ["includeAppGroupIdentifiers"] = false, ["includeContainerPaths"] = false };
        if (!rsd.GetFeatures(Service("appservice")).Contains(Feature("streamapplist"))) return await InvokeAsync("appservice", "listapps", input, token).ConfigureAwait(false);
        var result = new List<object?>();
        await foreach (var app in StreamAsync("appservice", "streamapplist", input, token).ConfigureAwait(false)) result.Add(app);
        return result;
    }

    public Task<object> LaunchApplicationAsync(string bundle, IEnumerable<string>? arguments = null, bool killExisting = true,
        bool startSuspended = false, IReadOnlyDictionary<string, string>? environment = null, PlistDictionary? extraOptions = null,
        Guid? stdioIdentifier = null, CancellationToken token = default)
    {
        var io = new Map();
        if (stdioIdentifier is Guid id)
            foreach (string name in new[] { "standardInput", "standardOutput", "standardError" }) io[name] = id;
        var options = new Map { ["arguments"] = arguments?.ToArray() ?? Array.Empty<string>(),
            ["environmentVariables"] = environment?.ToDictionary(p => p.Key, p => (object?)p.Value) ?? new Map(),
            ["standardIOUsesPseudoterminals"] = true, ["startStopped"] = startSuspended, ["terminateExisting"] = killExisting,
            ["user"] = new Map { ["shortName"] = "mobile" }, ["platformSpecificOptions"] = PlistSerializer.WriteXml(extraOptions ?? new()) };
        return InvokeAsync("appservice", "launchapplication", new() { ["options"] = options, ["standardIOIdentifiers"] = io,
            ["applicationSpecifier"] = new Map { ["bundleIdentifier"] = new Map { ["_0"] = bundle } } }, token);
    }

    /// <summary>Returns the raw standard I/O stream and its device-assigned identifier. The caller owns the stream.</summary>
    public async Task<(Guid Identifier, Stream Stream)> OpenStdioAsync(CancellationToken token = default)
    {
        var socket = await rsd.ConnectToServiceAsync(Service("openstdiosocket"), token).ConfigureAwait(false);
        try
        {
            byte[] uuid = new byte[16];
            await socket.ReadExactlyAsync(uuid, token).ConfigureAwait(false);
            return (new Guid(uuid, bigEndian: true), socket);
        }
        catch { await socket.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>Requests a diagnostic archive. The named file can be read through the crash report service.</summary>
    public async Task<(string Filename, long Length)> CaptureSysdiagnoseAsync(bool dryRun = false, CancellationToken token = default)
    {
        var input = new Map { ["options"] = new Map { ["collectFullLogs"] = true }, ["isDryRun"] = dryRun };
        var result = await InvokeAsync("diagnosticsservice", "capturesysdiagnose", input, token).ConfigureAwait(false) as Map;
        if (result?.GetValueOrDefault("preferredFilename") is not string filename || result.GetValueOrDefault("fileTransfer") is not Map transfer)
            throw new InvalidDataException("Missing sysdiagnose archive details.");
        AfcClient.ValidateLocalPathComponent(filename);
        long length = transfer.GetValueOrDefault("expectedLength") switch { long n when n >= 0 => n, ulong n => checked((long)n),
            _ => throw new InvalidDataException("Missing sysdiagnose archive length.") };
        return (filename, length);
    }

    public Task UninstallAsync(string bundle, CancellationToken token = default) =>
        InvokeAsync("appservice", "uninstallapp", new() { ["bundleIdentifier"] = bundle }, token);
    public Task<object> SignalProcessAsync(int pid, int signal, CancellationToken token = default) =>
        InvokeAsync("appservice", "sendsignaltoprocess", new() { ["process"] = new Map { ["processIdentifier"] = (long)pid }, ["signal"] = (long)signal }, token);

    public async Task<byte[]> GetAppIconAsync(string bundle, float width = 60, float height = 60, float scale = 2, bool allowPlaceholder = true,
        CancellationToken token = default)
    {
        var result = await InvokeAsync("iconservice", "fetchappicons", new() { ["bundleIdentifier"] = bundle, ["appPath"] = null,
            ["width"] = (double)width, ["height"] = (double)height, ["scale"] = (double)scale, ["allowPlaceholder"] = allowPlaceholder }, token).ConfigureAwait(false);
        return ((result as Map)?.GetValueOrDefault("appIconInfo") as Map)?.GetValueOrDefault("pngData") as byte[] ?? throw new InvalidDataException("Missing app icon.");
    }

    internal CoreDeviceHid Hid => new(rsd);

    internal static Map? SelectDisplay(object info, long? displayId = null)
    {
        var displays = ((info as Map)?.GetValueOrDefault("displays") as IEnumerable<object?>)?.OfType<Map>().ToArray() ?? [];
        if (displayId.HasValue) return displays.FirstOrDefault(d => d.GetValueOrDefault("displayId") is { } id && Convert.ToInt64(id) == displayId.Value);
        var builtIn = displays.Where(d => d.GetValueOrDefault("external") is not true);
        return builtIn.FirstOrDefault(d => d.GetValueOrDefault("active") is true) ??
            builtIn.FirstOrDefault(d => d.GetValueOrDefault("backlightState") is string state && state != "off") ??
            displays.FirstOrDefault(d => d.GetValueOrDefault("primary") is true);
    }

    internal static string? ActiveDisplayId(object info)
    {
        var selected = SelectDisplay(info);
        return selected?.GetValueOrDefault("primary") is true ? null : selected?.GetValueOrDefault("uniqueId") as string;
    }

    public async Task<byte[]> CaptureScreenshotAsync(string? displayId = null, CancellationToken token = default)
    {
        displayId ??= ActiveDisplayId(await GetDisplayInfoAsync(token).ConfigureAwait(false));
        var result = await InvokeAsync("screencaptureservice", "capturescreenshot", new() { ["displayUniqueID"] = displayId,
            ["requestedFormat"] = "png" }, token, "capturescreenshot").ConfigureAwait(false);
        return (result as Map)?.GetValueOrDefault("image") as byte[] ?? throw new InvalidDataException("Missing screenshot.");
    }

    public Task<object> GetLocationScenariosAsync(CancellationToken token = default) =>
        InvokeAsync("locationservice", "simulatelocation", null, token, "availablelocationscenarios");
    public Task<object> GetMediaSupportAsync(CancellationToken token = default) =>
        InvokeAsync("displayservice", "getmediasupportinfo", null, token, "mediastreamgetsupportinfo");
    public Task<object> GetMediaStreamStatusAsync(CancellationToken token = default) =>
        InvokeAsync("displayservice", "getmediastreamserverstatus", null, token, "mediastreamstatus");
    public async Task<string> GetInterfaceStyleAsync(CancellationToken token = default) =>
        (await InvokeAsync("configuration", null, null, token, "getuserinterfacestyle").ConfigureAwait(false) as Map)?.GetValueOrDefault("style") as string
            ?? throw new InvalidDataException("Missing interface style.");
    public Task SetInterfaceStyleAsync(string style, CancellationToken token = default) =>
        style is "dark" or "light" ? InvokeAsync("configuration", null, new() { ["style"] = style }, token, "setuserinterfacestyle")
            : throw new ArgumentException("Expected dark or light.", nameof(style));
    public Task<Map> RotateAsync(string direction = "left", CancellationToken token = default) =>
        direction is "left" or "right" ? ExchangeAsync("devicecontrol", new() { ["featureIdentifier"] = Feature("remote.devicecontrol.orientation"),
            ["messageType"] = "OrientationRequest", ["payload"] = new Map { ["rotate"] = new Map { ["_0"] = direction } } }, token)
            : throw new ArgumentException("Expected left or right.", nameof(direction));
}
