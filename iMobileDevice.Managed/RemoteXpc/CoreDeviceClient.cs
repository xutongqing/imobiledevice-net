namespace iMobileDevice.Managed.RemoteXpc;

using System.Runtime.CompilerServices;
using Map = System.Collections.Generic.Dictionary<string, object?>;

/// <summary>CoreDevice operations over the device's advertised RemoteXPC services.</summary>
public sealed class CoreDeviceClient(RemoteServiceDiscoveryClient rsd)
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

    internal static string? ActiveDisplayId(object info)
    {
        var displays = ((info as Map)?.GetValueOrDefault("displays") as List<object?>)?.OfType<Map>().ToArray() ?? [];
        var builtIn = displays.Where(d => d.GetValueOrDefault("external") is not true);
        var selected = builtIn.FirstOrDefault(d => d.GetValueOrDefault("active") is true) ??
            builtIn.FirstOrDefault(d => d.GetValueOrDefault("backlightState") is string state && state != "off") ??
            displays.FirstOrDefault(d => d.GetValueOrDefault("primary") is true);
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
