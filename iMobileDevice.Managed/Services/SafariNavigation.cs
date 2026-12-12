namespace iMobileDevice.Managed.Services;

using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Plist;

public static partial class WebInspectorPages
{
    internal static async Task SendAsync(PlistServiceWire wire, string connection, string selector, PlistDictionary args, CancellationToken ct)
    {
        args["WIRConnectionIdentifierKey"] = connection;
        await wire.SendAsync(new PlistDictionary { ["__selector"] = selector, ["__argument"] = args }, ct).ConfigureAwait(false);
        await wire.SendAsync(" ", ct).ConfigureAwait(false);
    }

    /// <summary>Open a web URL in an opted-in Safari automation window, keeping it open for the callback's lifetime.</summary>
    public static Task OpenSafariUrlAsync(Stream service, Uri url, TimeSpan applicationTimeout,
        Func<CancellationToken, Task> whileOpen, CancellationToken token = default)
    {
        if (!url.IsAbsoluteUri) throw new ArgumentException("Expected an absolute URL.", nameof(url));
        return RunSafariSessionAsync(service, applicationTimeout, async (browser, ct) =>
        {
            await browser.NavigateAsync(url, ct).ConfigureAwait(false);
            await whileOpen(ct).ConfigureAwait(false);
        }, token);
    }

    /// <summary>Runs a callback with a new browsing context in the device's opted-in Safari Remote Automation session.</summary>
    public static async Task RunSafariSessionAsync(Stream service, TimeSpan applicationTimeout,
        Func<SafariBrowser, CancellationToken, Task> run, CancellationToken token = default)
    {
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
                if (message?["error"] is { } error) throw new SafariCommandException($"Safari {method}: {error}");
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
            await using var browser = new SafariBrowser(handle, Command, session);
            await run(browser, token).ConfigureAwait(false);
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

internal sealed class SafariCommandException(string message) : IOException(message);

/// <summary>Navigation and viewport capture within a Safari Remote Automation browsing context.</summary>
public sealed partial class SafariBrowser : IAsyncDisposable
{
    private string handle;
    private readonly Func<string, object, CancellationToken, Task<JsonNode?>> send;
    private readonly SemaphoreSlim commands = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken sessionToken;
    private int closed;

    internal SafariBrowser(string handle, Func<string, object, CancellationToken, Task<JsonNode?>> send, string session = "test")
    {
        nodeKey = "session-node-" + session;
        this.handle = handle;
        this.send = send;
        sessionToken = lifetime.Token;
    }

    private async Task<JsonNode?> InvokeAsync(string method, object parameters, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, token);
        await commands.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            return await send(method, parameters, deadline.Token).ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    public Task NavigateAsync(Uri url, CancellationToken token = default)
    {
        if (!url.IsAbsoluteUri) throw new ArgumentException("Expected an absolute URL.", nameof(url));
        return InvokeAsync("navigateBrowsingContext", new { handle, url = url.OriginalString, pageLoadTimeout = 3000000 }, token);
    }

    public Task BackAsync(CancellationToken token = default) => NavigateHistoryAsync("goBackInBrowsingContext", token);
    public Task ForwardAsync(CancellationToken token = default) => NavigateHistoryAsync("goForwardInBrowsingContext", token);
    public Task ReloadAsync(CancellationToken token = default) => NavigateHistoryAsync("reloadBrowsingContext", token);
    private Task NavigateHistoryAsync(string method, CancellationToken token) => InvokeAsync(method, new { handle, pageLoadTimeout = 3000000 }, token);

    public async Task<JsonNode> GetContextAsync(CancellationToken token = default) =>
        (await InvokeAsync("getBrowsingContext", new { handle }, token).ConfigureAwait(false))?["context"]
            ?? throw new InvalidDataException("Safari returned no browsing context.");

    /// <summary>Evaluates a JavaScript expression in this session's own automation window.</summary>
    public async Task<JsonNode?> EvaluateExpressionAsync(string expression, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        var result = await InvokeAsync("evaluateJavaScriptFunction", new
        {
            browsingContextHandle = handle, frameHandle = frame, function = "function(){\nreturn " + expression + "\n}", arguments = Array.Empty<string>()
        }, token).ConfigureAwait(false);
        var json = (string?)result?["result"] ?? throw new InvalidDataException("Safari returned no JavaScript result.");
        return JsonNode.Parse(json);
    }

    public async Task<byte[]> ScreenshotAsync(CancellationToken token = default)
    {
        var result = await InvokeAsync("takeScreenshot", new { handle, clipToViewport = true }, token).ConfigureAwait(false);
        var encoded = (string?)result?["data"] ?? throw new InvalidDataException("Safari returned no screenshot.");
        return Convert.FromBase64String(encoded);
    }

    private string frame = "";
    public string CurrentWindow => handle;
    public string CurrentFrame => frame;

    /// <summary>Send a WebKit Automation command in this browser session.</summary>
    public Task<JsonNode?> CommandAsync(string operation, object parameters, CancellationToken token = default) =>
        InvokeAsync(operation, parameters, token);

    public async Task<string[]> WindowsAsync(CancellationToken token = default)
    {
        var result = await InvokeAsync("getBrowsingContexts", new { }, token).ConfigureAwait(false);
        return result?["contexts"]?.AsArray().Select(x => (string)x!["handle"]!).ToArray() ?? [];
    }

    public async Task<string> NewWindowAsync(bool tab = true, CancellationToken token = default)
    {
        var result = await InvokeAsync("createBrowsingContext", new { presentationHint = tab ? "Tab" : "Window" }, token).ConfigureAwait(false);
        string window = (string?)result?["handle"] ?? throw new IOException("Safari returned no window handle.");
        await SwitchWindowAsync(window, token).ConfigureAwait(false);
        return window;
    }

    public async Task SwitchWindowAsync(string window, CancellationToken token = default)
    {
        await InvokeAsync("switchToBrowsingContext", new { browsingContextHandle = window, frameHandle = "" }, token).ConfigureAwait(false);
        handle = window;
        frame = "";
    }

    public async Task SwitchFrameAsync(int ordinal, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        var result = await InvokeAsync("resolveChildFrameHandle", new { browsingContextHandle = handle, frameHandle = frame, ordinal }, token).ConfigureAwait(false);
        await SelectFrameAsync((string?)result?["result"] ?? throw new IOException("No child frame."), token).ConfigureAwait(false);
    }

    public async Task ParentFrameAsync(CancellationToken token = default)
    {
        if (frame == "") return;
        var result = await InvokeAsync("resolveParentFrameHandle", new { browsingContextHandle = handle, frameHandle = frame }, token).ConfigureAwait(false);
        await SelectFrameAsync((string?)result?["result"] ?? "", token).ConfigureAwait(false);
    }

    private async Task SelectFrameAsync(string next, CancellationToken token)
    {
        await InvokeAsync("switchToBrowsingContext", new { browsingContextHandle = handle, frameHandle = next }, token).ConfigureAwait(false);
        frame = next;
    }

    public Task<JsonNode?> LayoutAsync(string node, bool scrollIntoView = true, CancellationToken token = default) =>
        InvokeAsync("computeElementLayout", new { browsingContextHandle = handle, frameHandle = frame, nodeHandle = node,
            scrollIntoViewIfNeeded = scrollIntoView, coordinateSystem = "LayoutViewport" }, token);
    public Task SelectOptionAsync(string node, CancellationToken token = default) =>
        InvokeAsync("selectOptionElement", new { browsingContextHandle = handle, frameHandle = frame, nodeHandle = node }, token);
    public Task SetPromptAsync(string text, CancellationToken token = default) =>
        InvokeAsync("setUserInputForCurrentJavaScriptPrompt", new { browsingContextHandle = handle, userInput = text }, token);

    public Task CloseWindowAsync(CancellationToken token = default) => InvokeAsync("closeBrowsingContext", new { handle }, token);
    public Task SetWindowAsync(int x, int y, int width, int height, CancellationToken token = default) =>
        InvokeAsync("setWindowFrameOfBrowsingContext", new { handle, origin = new { x,y }, size = new { width,height } }, token);

    public Task<JsonNode?> CookiesAsync(CancellationToken token = default) =>
        InvokeAsync("getAllCookies", new { browsingContextHandle = handle }, token);
    public Task SetCookieAsync(object cookie, CancellationToken token = default) =>
        InvokeAsync("addSingleCookie", new { browsingContextHandle = handle, cookie }, token);
    public Task DeleteCookiesAsync(string? name = null, CancellationToken token = default) => name == null
        ? InvokeAsync("deleteAllCookies", new { browsingContextHandle = handle }, token)
        : InvokeAsync("deleteSingleCookie", new { browsingContextHandle = handle, cookieName = name }, token);
    public Task<JsonNode?> DialogAsync(CancellationToken token = default) =>
        InvokeAsync("messageOfCurrentJavaScriptDialog", new { browsingContextHandle = handle }, token);
    public Task RespondToDialogAsync(bool accept, CancellationToken token = default) =>
        InvokeAsync(accept ? "acceptCurrentJavaScriptDialog" : "dismissCurrentJavaScriptDialog", new { browsingContextHandle = handle }, token);
    public Task SendKeysAsync(string text, CancellationToken token = default) =>
        InvokeAsync("performKeyboardInteractions", new { handle, interactions = KeyEvents(text) }, token);
    public Task ClickAsync(int x, int y, CancellationToken token = default) =>
        InvokeAsync("performMouseInteraction", new { handle, position = new { x, y }, button = "Left", interaction = "SingleClick", modifiers = Array.Empty<string>() }, token);

    public async Task<JsonNode?> ExecuteAsync(string script, object?[] arguments, CancellationToken token = default)
    {
        var result = await InvokeAsync("evaluateJavaScriptFunction", new {
            browsingContextHandle = handle, frameHandle = frame, function = "function(){\n" + script + "\n}",
            arguments = SerializeArguments(arguments)
        }, token).ConfigureAwait(false);
        return JsonNode.Parse((string?)result?["result"] ?? "null");
    }

    public Task<JsonNode?> FindAsync(string selector, CancellationToken token = default) =>
        ExecuteAsync("return Array.from(document.querySelectorAll(arguments[0]));", [selector], token);

    public Task<JsonNode?> ClickAsync(string selector, CancellationToken token = default) =>
        ExecuteAsync("const el=document.querySelector(arguments[0]); if(!el) throw new Error('Element not found'); el.click(); return true;", [selector], token);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        await lifetime.CancelAsync().ConfigureAwait(false);
        await commands.WaitAsync().ConfigureAwait(false);
        commands.Release();
        lifetime.Dispose();
    }
}
