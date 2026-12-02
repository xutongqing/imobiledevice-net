namespace iMobileDevice.Tools;

using System.Globalization;
using iMobileDevice.Managed.Dvt;
using Map = System.Collections.Generic.Dictionary<string, object?>;

internal static class AccessibilityCommands
{
    internal static async Task RunAsync(Arguments a, AccessibilityAuditClient audit, CancellationToken token)
    {
        switch (a.Command["developer accessibility ".Length..])
        {
            case "capabilities": DeviceCommands.Print(await audit.GetCapabilitiesAsync(token)); break;
            case "supported-audit-types": DeviceCommands.Print(await audit.GetSupportedAuditTypesAsync(token)); break;
            case "run-audit": DeviceCommands.Print(await audit.RunAuditAsync(a.Positionals, token)); break;
            case "shell": await ServiceShell.RunAsync(audit, token); break;
            case "settings show":
                foreach (var setting in await audit.GetSettingsAsync(token))
                    Console.WriteLine($"<AXAuditDeviceSetting_v1 {setting.GetValueOrDefault("IdentiifierValue_v1")} = {Convert.ToString(setting.GetValueOrDefault("CurrentValueNumber_v1"), CultureInfo.InvariantCulture) ?? "None"}>");
                break;
            case "settings reset": await audit.ResetSettingsAsync(token); break;
            case "settings set":
                await audit.SetSettingAsync(a[0], PlistLiteral.ParseArchived(a[1]), token);
                Console.Error.WriteLine(OperatingSystem.IsWindows() ? "Press Enter or Ctrl+C to stop." : "Press Ctrl+C to stop.");
                if (OperatingSystem.IsWindows()) await Console.In.ReadLineAsync(token); else await Task.Delay(Timeout.Infinite, token);
                break;
            case "list-items":
                var items = new List<Map>();
                await foreach (var row in audit.ListElementsAsync(token)) items.Add(row);
                DeviceCommands.Print(items);
                break;
            case "element-attributes":
                var direction = (a.Value("--direction") ?? "next") switch {
                    "next" => AccessibilityFocusDirection.Next, "first" => AccessibilityFocusDirection.First,
                    "last" => AccessibilityFocusDirection.Last, "previous" => AccessibilityFocusDirection.Previous,
                    _ => throw new ArgumentException("Unknown focus direction.") };
                DeviceCommands.Print(await audit.ReadAttributesAsync(direction,
                    a.Positionals.Count > 0 ? a.Positionals : ["Label", "Identifier", "Value"], token));
                break;
            case "notifications":
                string format = (a.Value("--format") ?? "text").ToLowerInvariant();
                if (format is not ("json" or "text")) throw new ArgumentException("Expected text or json.");
                await foreach (var (name, value) in audit.WatchEventsAsync(token))
                {
                    if (name is not ("hostAppStateChanged:" or "hostInspectorCurrentElementChanged:")) continue;
                    foreach (var item in (value as List<object?> ?? [value]).OfType<Map>())
                    {
                        if (!item.ContainsKey("ElementValue_v1")) continue;
                        var row = AccessibilityAuditClient.FormatFocus(item);
                        if (format == "json") DeviceCommands.Print(row); else Console.WriteLine($"<Focused ElementCaption: {row["caption"]}>");
                    }
                }
                break;
            default: throw new ArgumentException(a.Command);
        }
    }
}
