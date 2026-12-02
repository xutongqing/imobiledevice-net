namespace iMobileDevice.Managed.Services;

using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Plist;

public static partial class WebInspectorPages
{
    private static async Task SendAsync(PlistServiceWire wire, string connection, string selector, PlistDictionary args, CancellationToken ct)
    {
        args["WIRConnectionIdentifierKey"] = connection;
        await wire.SendAsync(new PlistDictionary { ["__selector"] = selector, ["__argument"] = args }, ct).ConfigureAwait(false);
        await wire.SendAsync(" ", ct).ConfigureAwait(false);
    }

    /// <summary>Open a web URL in an opted-in Safari automation window, keeping it open for the callback's lifetime.</summary>
    public static async Task OpenSafariUrlAsync(Stream service, Uri url, TimeSpan applicationTimeout,
        Func<CancellationToken, Task> whileOpen, CancellationToken token = default)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https")) throw new ArgumentException("Expected an HTTP or HTTPS URL.", nameof(url));
        const string safari = "com.apple.mobilesafari";
        var wire = new PlistServiceWire(service);
        var connection = Guid.NewGuid().ToString().ToUpperInvariant();
        var session = Guid.NewGuid().ToString().ToUpperInvariant();
        string? app = null, handle = null;
        long? page = null;
        int nextId = 0;
        Task Send(string selector, PlistDictionary args, CancellationToken ct) => SendAsync(wire, connection, selector, args, ct);
        async Task<(string?, PlistDictionary)> Receive(CancellationToken ct)
        {
            while (true)
                if (await wire.ReceiveAsync(ct).ConfigureAwait(false) is PlistDictionary msg && msg.GetDictionary("__argument") is { } args)
                {
                    var selector = msg.GetString("__selector");
                    if (args.GetString("WIRAutomationAvailabilityKey") == "WIRAutomationAvailabilityNotAvailable")
                        throw new IOException("Enable Safari Remote Automation in Settings.");
                    if (selector == "_rpc_applicationDisconnected:" && app != null && args.GetString("WIRApplicationIdentifierKey") == app)
                        throw new IOException("Safari disconnected.");
                    return (selector, args);
                }
        }
        PlistDictionary SocketArgs() => new() { ["WIRApplicationIdentifierKey"] = app!, ["WIRPageIdentifierKey"] = page!.Value, ["WIRSenderKey"] = session };
        async Task<long> WaitForPage(bool connected, CancellationToken ct)
        {
            while (true)
            {
                var (selector, args) = await Receive(ct).ConfigureAwait(false);
                if (selector != "_rpc_applicationSentListing:" || args.GetString("WIRApplicationIdentifierKey") != app ||
                    args.GetDictionary("WIRListingKey") is not { } list) continue;
                foreach (var entry in list.Values.OfType<PlistDictionary>())
                    if (entry.GetString("WIRTypeKey") == "WIRTypeAutomation" && entry.GetString("WIRSessionIdentifierKey") == session &&
                        (!connected || !string.IsNullOrEmpty(entry.GetString("WIRConnectionIdentifierKey"))) && entry.GetInt64("WIRPageIdentifierKey") is long id)
                        return id;
            }
        }
        async Task<JsonNode?> Command(string method, object parameters, CancellationToken ct)
        {
            int id = ++nextId;
            var args = SocketArgs();
            args["WIRSocketDataKey"] = JsonSerializer.SerializeToUtf8Bytes(new { id, method = "Automation." + method, @params = parameters });
            await Send("_rpc_forwardSocketData:", args, ct).ConfigureAwait(false);
            while (true)
            {
                var (selector, reply) = await Receive(ct).ConfigureAwait(false);
                if (selector != "_rpc_applicationSentData:" || reply.GetString("WIRApplicationIdentifierKey") != app ||
                    reply.GetData("WIRMessageDataKey") is not byte[] body) continue;
                var message = JsonNode.Parse(body);
                if ((int?)message?["id"] != id) continue;
                if (message?["error"] is { } error) throw new IOException($"Safari {method}: {error}");
                return message?["result"];
            }
        }
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            startup.CancelAfter(applicationTimeout);
            await Send("_rpc_reportIdentifier:", new(), startup.Token).ConfigureAwait(false);
            await Send("_rpc_requestApplicationLaunch:", new() { ["WIRApplicationBundleIdentifierKey"] = safari }, startup.Token).ConfigureAwait(false);
            await Send("_rpc_getConnectedApplications:", new(), startup.Token).ConfigureAwait(false);
            while (app == null)
            {
                var (selector, args) = await Receive(startup.Token).ConfigureAwait(false);
                if (selector == "_rpc_reportConnectedApplicationList:" && args.GetDictionary("WIRApplicationDictionaryKey") is { } apps)
                    app = apps.FirstOrDefault(kv => kv.Value.AsDictionary().GetString("WIRApplicationBundleIdentifierKey") == safari).Key;
                if (selector is "_rpc_applicationConnected:" or "_rpc_applicationUpdated:" && args.GetString("WIRApplicationBundleIdentifierKey") == safari)
                    app = args.GetString("WIRApplicationIdentifierKey");
            }
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            var appArgs = new PlistDictionary { ["WIRApplicationIdentifierKey"] = app };
            await Send("_rpc_forwardAutomationSessionRequest:", new() { ["WIRApplicationIdentifierKey"] = app, ["WIRSessionIdentifierKey"] = session,
                ["WIRSessionCapabilitiesKey"] = new PlistDictionary() }, startup.Token).ConfigureAwait(false);
            await Send("_rpc_forwardGetListing:", appArgs, startup.Token).ConfigureAwait(false);
            page = await WaitForPage(false, startup.Token).ConfigureAwait(false);
            var setup = SocketArgs();
            setup["WIRMessageDataTypeChunkSupportedKey"] = 0;
            setup["WIRAutomaticallyPause"] = false;
            await Send("_rpc_forwardSocketSetup:", setup, startup.Token).ConfigureAwait(false);
            await Send("_rpc_forwardGetListing:", appArgs, startup.Token).ConfigureAwait(false);
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            await WaitForPage(true, startup.Token).ConfigureAwait(false);
            var created = await Command("createBrowsingContext", new { }, startup.Token).ConfigureAwait(false);
            handle = (string?)created?["handle"] ?? throw new IOException("Safari did not return a browsing context.");
            startup.CancelAfter(Timeout.InfiniteTimeSpan);
            await Command("navigateBrowsingContext", new { handle, url = url.AbsoluteUri, pageLoadTimeout = 3000000 }, token).ConfigureAwait(false);
            await whileOpen(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && startup.IsCancellationRequested)
        { throw new TimeoutException("Safari did not establish its automation session in time."); }
        finally
        {
            if (page != null)
            {
                using var end = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    if (handle != null) await Command("closeBrowsingContext", new { handle }, end.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                try { await Send("_rpc_forwardDidClose:", SocketArgs(), end.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }
}
