namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Plist;

public sealed record InspectablePage(string Application, string ApplicationId, string BundleId, long Id, string Type, string Title, string Url);

/// <summary>Lists the pages that WebKit advertises on an enabled Web Inspector connection.</summary>
public static partial class WebInspectorPages
{
    public const string ServiceName = "com.apple.webinspector";

    public static async Task<IReadOnlyList<InspectablePage>> ReadAsync(Stream service, TimeSpan window, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, TimeSpan.Zero);
        var wire = new PlistServiceWire(service);
        var connection = Guid.NewGuid().ToString().ToUpperInvariant();
        var apps = new Dictionary<string, PlistDictionary>();
        var listings = new Dictionary<string, PlistDictionary>();

        Task Send(string selector, PlistDictionary args, CancellationToken ct) => SendAsync(wire, connection, selector, args, ct);

        async Task Update(PlistNode node, CancellationToken ct)
        {
            if (node is not PlistDictionary message || message.GetDictionary("__argument") is not { } args) return;
            string? id = args.GetString("WIRApplicationIdentifierKey");
            switch (message.GetString("__selector"))
            {
                case "_rpc_reportConnectedApplicationList:":
                    apps.Clear();
                    foreach (var (key, value) in args.GetDictionary("WIRApplicationDictionaryKey") ?? new())
                    {
                        if (value is not PlistDictionary app) continue;
                        apps[key] = app;
                        await Send("_rpc_forwardGetListing:", new() { ["WIRApplicationIdentifierKey"] = key }, ct).ConfigureAwait(false);
                    }
                    foreach (var obsolete in listings.Keys.Except(apps.Keys).ToArray()) listings.Remove(obsolete);
                    break;
                case "_rpc_applicationConnected:" when id != null:
                case "_rpc_applicationUpdated:" when id != null:
                    apps[id] = args;
                    await Send("_rpc_forwardGetListing:", new() { ["WIRApplicationIdentifierKey"] = id }, ct).ConfigureAwait(false);
                    break;
                case "_rpc_applicationDisconnected:" when id != null: apps.Remove(id); listings.Remove(id); break;
                case "_rpc_applicationSentListing:" when id != null: listings[id] = args.GetDictionary("WIRListingKey") ?? new(); break;
            }
        }

        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await Send("_rpc_reportIdentifier:", new(), handshake.Token).ConfigureAwait(false);
                await Update(await wire.ReceiveAsync(handshake.Token).ConfigureAwait(false), handshake.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException("Web Inspector did not answer. Check the device's Safari Web Inspector setting."); }
        }
        await Send("_rpc_getConnectedApplications:", new(), token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(window);
        try
        {
            while (true) await Update(await wire.ReceiveAsync(deadline.Token).ConfigureAwait(false), deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { }
        var pages = new List<InspectablePage>();
        foreach (var (id, app) in apps)
        {
            if (!listings.TryGetValue(id, out var list)) continue;
            foreach (var p in list.Values.OfType<PlistDictionary>())
                pages.Add(new(app.GetString("WIRApplicationNameKey") ?? "", id, app.GetString("WIRApplicationBundleIdentifierKey") ?? "",
                    p.GetInt64("WIRPageIdentifierKey") ?? 0, p.GetString("WIRTypeKey") ?? "", p.GetString("WIRTitleKey") ?? "", p.GetString("WIRURLKey") ?? ""));
        }
        return pages;
    }
}
