namespace iMobileDevice.Managed.RemoteXpc;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using System.Runtime.CompilerServices;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed record InstallRecord(string DatabaseUuid, ulong DatabaseSequence, string? InstallPath, byte[] PersistentIdentifier);

public static class RemoteDeviceServices
{
    public static async Task<InstallRecord> GetInstallRecordAsync(RemoteServiceDiscoveryClient rsd, string bundle, CancellationToken token = default)
    {
        await using var session = await rsd.OpenMessageServiceAsync("com.apple.remote.installcoordination_proxy", token).ConfigureAwait(false);
        await session.SendAsync(new Map { ["RequestVersion"] = 1UL, ["ProtocolVersion"] = 1UL, ["RequestType"] = 4UL,
            ["BundleID"] = bundle }, expectingReply: false, cancellationToken: token).ConfigureAwait(false);
        var reply = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
        if (reply.GetValueOrDefault("Success") is not true)
        {
            string? description = null;
            if (reply.GetValueOrDefault("ErrorData") is byte[] data)
            {
                try { description = (PlistSerializer.Parse(data) as PlistDictionary)?.GetArray("$objects")?.OfType<PlistString>()
                    .Select(s => s.Value).Where(s => s.Contains(' ')).MaxBy(s => s.Length); }
                catch (Exception ex) when (ex is FormatException or InvalidDataException or System.Xml.XmlException) { }
            }
            throw new IOException($"Install record for {bundle}: {description ?? "query rejected"}");
        }
        return new(reply["DBUUID"]?.ToString() ?? throw new InvalidDataException("Missing DBUUID."),
            Convert.ToUInt64(reply["DBSequence"]), (reply.GetValueOrDefault("InstallPath") as Map)?.GetValueOrDefault("com.apple.CFURL.string") as string,
            reply["PersistentIdentifier"] as byte[] ?? throw new InvalidDataException("Missing persistent identifier."));
    }

    private const string NotificationService = "com.apple.mobile.notification_proxy.remote";
    private static string NotificationProxy(bool insecure) => insecure ? "com.apple.mobile.insecure_notification_proxy.remote" : NotificationService;

    public static async Task PostNotificationsAsync(RemoteServiceDiscoveryClient rsd, IEnumerable<string> names,
        bool insecure = false, CancellationToken token = default)
    {
        await using var session = await rsd.OpenMessageServiceAsync(NotificationProxy(insecure), token).ConfigureAwait(false);
        foreach (string name in names)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            await session.SendAsync(new Map { ["Command"] = "PostNotification", ["Name"] = name }, false, cancellationToken: token).ConfigureAwait(false);
        }
    }

    public static async IAsyncEnumerable<NotificationEvent> ObserveNotificationsAsync(RemoteServiceDiscoveryClient rsd, IEnumerable<string> names,
        bool insecure = false, [EnumeratorCancellation] CancellationToken token = default)
    {
        await using var session = await rsd.OpenMessageServiceAsync(NotificationProxy(insecure), token).ConfigureAwait(false);
        foreach (string name in names.Distinct(StringComparer.Ordinal))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            await session.SendAsync(new Map { ["Command"] = "ObserveNotification", ["Name"] = name }, false, cancellationToken: token).ConfigureAwait(false);
        }
        while (true)
        {
            var item = NotificationEvent.FromMessage(await session.ReadServiceMessageAsync(token).ConfigureAwait(false));
            yield return item;
            if (item.Command == "ProxyDeath") yield break;
        }
    }

    private static void RequireNotificationState(RemoteServiceDiscoveryClient rsd)
    {
        if (Version.TryParse(rsd.OsVersion, out var version) && version < new Version(27, 2))
            throw new NotSupportedException("Darwin notification state requires iOS 27.2 or later.");
    }
    public static async Task<IReadOnlyDictionary<string, object>> GetNotificationStatesAsync(RemoteServiceDiscoveryClient rsd,
        IEnumerable<string> names, CancellationToken token = default)
    {
        RequireNotificationState(rsd);
        var values = new Dictionary<string, object>();
        await using var session = await rsd.OpenMessageServiceAsync(NotificationService, token).ConfigureAwait(false);
        foreach (string name in names)
        {
            await session.SendAsync(new Map { ["Command"] = "GetNotificationState", ["Name"] = name }, cancellationToken: token).ConfigureAwait(false);
            while (true)
            {
                var reply = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
                if (!Equals(reply.GetValueOrDefault("Command"), "RelayNotificationState") || !Equals(reply.GetValueOrDefault("Name"), name)) continue;
                if (Convert.ToInt64(reply.GetValueOrDefault("Status")) != 0) throw new IOException($"Device rejected notification state for {name}.");
                if (reply.GetValueOrDefault("State") is not (long or ulong)) throw new InvalidDataException("Missing numeric notification state.");
                values[name] = reply["State"]!;
                break;
            }
        }
        return values;
    }

    /// <summary>Holds a Darwin notification state until cancellation closes its owning connection.</summary>
    public static async Task HoldNotificationStateAsync(RemoteServiceDiscoveryClient rsd, string name, decimal state, bool post = true, CancellationToken token = default)
    {
        RequireNotificationState(rsd);
        if (decimal.Truncate(state) != state || state < long.MinValue || state > ulong.MaxValue) throw new ArgumentOutOfRangeException(nameof(state));
        object typed = state <= long.MaxValue ? (object)(long)state : (ulong)state;
        await using var session = await rsd.OpenMessageServiceAsync(NotificationService, token).ConfigureAwait(false);
        await session.SendAsync(new Map { ["Command"] = "SetNotificationState", ["Name"] = name, ["State"] = typed }, false, cancellationToken: token).ConfigureAwait(false);
        if (post) await session.SendAsync(new Map { ["Command"] = "PostNotification", ["Name"] = name }, false, cancellationToken: token).ConfigureAwait(false);
        // Reading also propagates a daemon disconnect while the state is held.
        while (true) await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
    }
}
