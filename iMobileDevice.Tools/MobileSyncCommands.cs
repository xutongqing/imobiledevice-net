namespace iMobileDevice.Tools;

using System.Text.Json;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;

internal static class MobileSyncCommands
{
    internal static async Task RunAsync(Arguments args, MobileSyncClient client, CancellationToken token)
    {
        string dataClass = args[0] switch
        {
            "contacts" => "com.apple.Contacts", "calendars" => "com.apple.Calendars",
            "bookmarks" => "com.apple.Bookmarks", "mail-accounts" => "com.apple.MailAccounts",
            _ => throw new ArgumentException($"Unknown MobileSync data class {args[0]}."),
        };
        switch (args.Command)
        {
            case "mobilesync dump":
                DeviceCommands.Print(await client.GetAllRecordsAsync(dataClass, token: token));
                break;
            case "mobilesync push":
                DeviceCommands.Print(await client.PushChangesAsync(dataClass, await ReadChangesAsync(args[1], token), token: token));
                break;
            case "mobilesync delete":
                var changes = args.Positionals.Skip(1).Distinct(StringComparer.Ordinal).ToDictionary(k => k, _ => (PlistDictionary?)null);
                await client.PushChangesAsync(dataClass, changes, token: token);
                break;
            default: throw new ArgumentException(args.Command);
        }
    }
    internal static async Task<Dictionary<string, PlistDictionary?>> ReadChangesAsync(string path, CancellationToken token)
    {
        var bytes = await File.ReadAllBytesAsync(path, token);
        if (Path.GetExtension(path) == ".plist")
            return PlistSerializer.Parse(bytes).AsDictionary().ToDictionary(p => p.Key, p => (PlistDictionary?)p.Value.AsDictionary());
        using var json = JsonDocument.Parse(bytes);
        var changes = new Dictionary<string, PlistDictionary?>();
        foreach (var field in json.RootElement.EnumerateObject())
            changes[field.Name] = field.Value.ValueKind == JsonValueKind.Null ? null : FromJson(field.Value).AsDictionary();
        return changes;
    }
    private static PlistNode FromJson(JsonElement item)
    {
        switch (item.ValueKind)
        {
            case JsonValueKind.Object:
                var fields = new PlistDictionary();
                foreach (var p in item.EnumerateObject()) fields[p.Name] = FromJson(p.Value);
                return fields;
            case JsonValueKind.Array: return new PlistArray(item.EnumerateArray().Select(FromJson));
            case JsonValueKind.String: return item.GetString()!;
            case JsonValueKind.True: case JsonValueKind.False: return item.GetBoolean();
            case JsonValueKind.Number when item.TryGetInt64(out long number): return number;
            case JsonValueKind.Number when item.TryGetUInt64(out ulong number): return number;
            case JsonValueKind.Number: return item.GetDouble();
            default: throw new InvalidDataException("Null is supported only as a record deletion.");
        }
    }
}
