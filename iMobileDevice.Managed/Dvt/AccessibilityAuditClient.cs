namespace iMobileDevice.Managed.Dvt;

using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public enum AccessibilityFocusDirection { Previous = 3, Next, First, Last }

/// <summary>Device accessibility settings, foreground application audits and inspector focus events.</summary>
public sealed class AccessibilityAuditClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.accessibility.axAuditDaemon.remoteserver";
    private const string FocusChanged = "hostInspectorCurrentElementChanged:";
    private readonly bool modern;
    public DtxConnection Connection { get; }
    private AccessibilityAuditClient(Stream stream, bool modern)
    {
        Connection = new DtxConnection(stream, subscribeControl: true);
        this.modern = modern;
    }

    public static async Task<AccessibilityAuditClient> ConnectAsync(LockdownClient lockdown, CancellationToken token = default)
    {
        var version = await lockdown.GetStringValueAsync("ProductVersion", cancellationToken: token).ConfigureAwait(false);
        return await OpenAsync(await lockdown.OpenServiceAsync(ServiceName, false, true, token).ConfigureAwait(false), version, token).ConfigureAwait(false);
    }
    public static async Task<AccessibilityAuditClient> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default) =>
        await OpenAsync(await rsd.OpenCheckedServiceAsync(ServiceName + ".shim.remote", token).ConfigureAwait(false), rsd.OsVersion, token).ConfigureAwait(false);

    internal static async Task<AccessibilityAuditClient> OpenAsync(Stream stream, string? version, CancellationToken token)
    {
        var client = new AccessibilityAuditClient(stream, int.TryParse(version?.Split('.')[0], out int major) && major >= 15);
        try
        {
            for (int i = 0; i < (client.modern ? 2 : 1); i++)
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(300);
                try { await client.Connection.ControlEvents!.ReadAsync(startup.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
            }
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task<object?> Query(string selector, CancellationToken token, params object?[] arguments) =>
        (await Connection.InvokeAsync(0, selector, arguments.Select(DtxAuxArg.Archived).ToArray(), cancellationToken: token).ConfigureAwait(false)).Payload;
    private Task Dispatch(string selector, CancellationToken token, params object?[] arguments) =>
        Connection.InvokeAsync(0, selector, arguments.Select(DtxAuxArg.Archived).ToArray(), false, token);

    public Task<object?> GetCapabilitiesAsync(CancellationToken token = default) => Query("deviceCapabilities", token);
    public async Task<object?> GetSupportedAuditTypesAsync(CancellationToken token = default) =>
        Unwrap(await Query(modern ? "deviceAllSupportedAuditTypes" : "deviceAllAuditCaseIDs", token).ConfigureAwait(false));

    internal static object? Unwrap(object? raw) => raw switch
    {
        Map m when Equals(m.GetValueOrDefault("ObjectType"), "AXAuditNode_v1") && Unwrap(m.GetValueOrDefault("Value")) is Map node =>
            new Map { ["platform_identifier"] = (node.GetValueOrDefault("AuditElementValue_v1") as Map)?.GetValueOrDefault("PlatformElementValue_v1") is byte[] id ? Convert.ToHexString(id) : null,
                ["description"] = node.GetValueOrDefault("HumanReadableDescriptionValue_v1"), ["role_description"] = node.GetValueOrDefault("HumanReadableRoleDescriptionValue_v1"),
                ["is_ignored"] = node.GetValueOrDefault("IsIgnoredValue_v1") },
        Map m when m.ContainsKey("ObjectType") && m.TryGetValue("Value", out var wrapped) => Unwrap(wrapped),
        Map m => m.ToDictionary(p => p.Key, p => Unwrap(p.Value)),
        List<object?> a => a.Select(Unwrap).ToList(),
        _ => raw
    };
    private static Map Pass(object? value) => new() { ["ObjectType"] = "passthrough", ["Value"] = value };
    private static Map Object(string type, Map fields) => new() { ["ObjectType"] = type, ["Value"] = Pass(fields) };

    public async Task<IReadOnlyList<Map>> GetSettingsAsync(CancellationToken token = default) =>
        Unwrap(await Query("deviceAccessibilitySettings", token).ConfigureAwait(false)) is List<object?> settings
            ? settings.OfType<Map>().ToList() : throw new InvalidDataException("Invalid accessibility settings list.");
    /// <summary>Invoke Activate on an AX platform element if the target permits accessibility automation.</summary>
    public Task PressAsync(byte[] element, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.Length == 0) throw new ArgumentException("Expected a platform element.", nameof(element));
        return Dispatch("deviceElement:performAction:withValue:", token,
            Object("AXAuditElement_v1", new() { ["PlatformElementValue_v1"] = new Map { ["ObjectType"] = "passthrough" }, ["Value"] = element }),
            Object("AXAuditElementAttribute_v1", new()
            {
                ["AttributeNameValue_v1"] = Pass("AXAction-2010"), ["DisplayAsTree_v1"] = Pass(0),
                ["HumanReadableNameValue_v1"] = Pass("Activate"), ["IsInternal_v1"] = Pass(0),
                ["PerformsActionValue_v1"] = Pass(1), ["SettableValue_v1"] = Pass(0), ["ValueTypeValue_v1"] = Pass(1),
            }), 0);
    }

    public Task ResetSettingsAsync(CancellationToken token = default) => Query("deviceResetToDefaultAccessibilitySettings", token);
    public Task SetSettingAsync(string key, object? value, CancellationToken token = default) =>
        Dispatch("deviceUpdateAccessibilitySetting:withValue:", token, Object("AXAuditDeviceSetting_v1", new() {
            ["CurrentValueNumber_v1"] = Pass(true), ["EnabledValue_v1"] = Pass(true), ["IdentiifierValue_v1"] = Pass(key),
            ["SettingTypeValue_v1"] = Pass(3), ["SliderTickMarksValue_v1"] = Pass(0) }), Pass(value));

    private async Task<(string? Name, object? Value)> NextEvent(CancellationToken token)
    {
        var message = await Connection.ControlEvents!.ReadAsync(token).ConfigureAwait(false);
        object? raw = message.Auxiliary.Count == 1 ? message.Auxiliary[0] : message.Auxiliary.ToList();
        if (raw is List<object?> { Count: > 0 } entries && entries[0] is Map m && m.ContainsKey("value"))
            raw = entries.OfType<Map>().Select(e => e.GetValueOrDefault("value")).ToList();
        return (message.Payload as string, Unwrap(raw));
    }

    public async Task<IReadOnlyList<Map>> RunAuditAsync(IEnumerable<string> types, CancellationToken token = default)
    {
        await Dispatch(modern ? "deviceBeginAuditTypes:" : "deviceBeginAuditCaseIDs:", token, (object)types.ToArray()).ConfigureAwait(false);
        while (true)
        {
            var (name, value) = await NextEvent(token).ConfigureAwait(false);
            if (name != "hostDeviceDidCompleteAuditCategoriesWithAuditIssues:" || value == null) continue;
            var rows = value as List<object?> ?? [value];
            if (rows.FirstOrDefault() is Map wrapper && wrapper.GetValueOrDefault("value") is List<object?> nested) rows = nested;
            return rows.Select(row => FormatIssue(row as Map ?? throw new InvalidDataException("Invalid audit issue."))).ToList();
        }
    }
    internal static Map FormatIssue(Map issue)
    {
        var classification = issue.GetValueOrDefault("IssueClassificationValue_v1");
        string? name = classification?.ToString() switch
        {
            "3001" or "3002" => "testTypeDynamicText", "3003" => "testTypeTextClipped", "1000" => "testTypeElementDetection",
            "5000" => "testTypeSufficientElementDescription", "100" => "testTypeHitRegion", "12" or "13" => "testTypeContrast", _ => null,
        };
        var output = new Map { ["element_rect_value"] = issue.GetValueOrDefault("ElementRectValue_v1"), ["issue_classification"] = (object?)name ?? classification,
            ["font_size"] = issue.GetValueOrDefault("FontSizeValue_v1"), ["ml_generated_description"] = issue.GetValueOrDefault("MLGeneratedDescriptionValue_v1"),
            ["long_description_extra_info"] = issue.GetValueOrDefault("ElementLongDescExtraInfo_v1") };
        if (name == "testTypeContrast")
        {
            output["foreground_color"] = issue.GetValueOrDefault("ForegroundColorValue_v1");
            output["background_color"] = issue.GetValueOrDefault("BackgroundColorValue_v1");
        }
        return output;
    }

    private async Task EnableMonitoring(CancellationToken token)
    {
        await Dispatch("deviceSetAppMonitoringEnabled:", token, true).ConfigureAwait(false);
        await Dispatch("deviceInspectorSetMonitoredEventType:", token, 0).ConfigureAwait(false);
    }
    public async IAsyncEnumerable<(string Name, object? Value)> WatchEventsAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        await EnableMonitoring(token).ConfigureAwait(false);
        while (true)
        {
            var (name, value) = await NextEvent(token).ConfigureAwait(false);
            if (name != null && value != null) yield return (name, value);
        }
    }
    internal static Map FormatFocus(Map focus)
    {
        var bytes = (focus.GetValueOrDefault("ElementValue_v1") as Map)?.GetValueOrDefault("PlatformElementValue_v1") as byte[];
        if (bytes == null || bytes.Length < 16) throw new InvalidDataException("The accessibility focus did not identify an element.");
        return new Map { ["platform_identifier"] = Convert.ToHexString(bytes),
            ["estimated_uid"] = $"{Convert.ToHexString(bytes.AsSpan(12, 4))}-0000-0000-{Convert.ToHexString(bytes.AsSpan(0, 2))}-000000000000",
            ["caption"] = focus.GetValueOrDefault("CaptionTextValue_v1"), ["spoken_description"] = focus.GetValueOrDefault("SpokenDescriptionValue_v1") };
    }

    private Task Move(AccessibilityFocusDirection direction, CancellationToken token) =>
        Dispatch("deviceInspectorMoveWithOptions:", token, Pass(new Map { ["allowNonAX"] = Pass(0), ["direction"] = Pass((int)direction), ["includeContainers"] = Pass(1) }));

    private async Task<Map?> ReadFocus(TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var (name, value) = await NextEvent(deadline.Token).ConfigureAwait(false);
                if (name != FocusChanged) continue;
                var element = value is List<object?> list ? list.FirstOrDefault() : value;
                if (element is Map focus) return FormatFocus(focus);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }
    public async IAsyncEnumerable<Map> ListElementsAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        await EnableMonitoring(token).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int misses = 0;
        while (true)
        {
            await Move(AccessibilityFocusDirection.Next, token).ConfigureAwait(false);
            var row = await ReadFocus(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            if (row == null)
            {
                if (++misses >= 5) throw new TimeoutException("No accessibility focus event. Check that the device is unlocked and showing an app.");
                continue;
            }
            misses = 0;
            if (!seen.Add((string)row["platform_identifier"]!)) yield break;
            yield return row;
        }
    }
    public async Task<Map> ReadAttributesAsync(AccessibilityFocusDirection direction, IEnumerable<string> names, CancellationToken token = default)
    {
        await EnableMonitoring(token).ConfigureAwait(false);
        await Move(direction, token).ConfigureAwait(false);
        var focus = await ReadFocus(TimeSpan.FromSeconds(5), token).ConfigureAwait(false) ?? throw new TimeoutException($"No focus change after moving {direction}.");
        var id = Convert.FromHexString((string)focus["platform_identifier"]!);
        var element = Object("AXAuditElement_v1", new() { ["PlatformElementValue_v1"] = Pass(id) });
        var values = new Map();
        foreach (string name in names)
        {
            var attribute = Object("AXAuditElementAttribute_v1", new() { ["AttributeNameValue_v1"] = Pass(name) });
            values[name] = Unwrap(await Query("deviceElement:valueForAttribute:", token, element, attribute).ConfigureAwait(false));
        }
        focus["attributes"] = values;
        return focus;
    }
    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
