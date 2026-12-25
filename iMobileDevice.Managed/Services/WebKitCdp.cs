namespace iMobileDevice.Managed.Services;

using System.Text.Json.Nodes;

// Translate requests that differ between Chromium and WebKit. Preserve native errors and unknown domains.
internal sealed partial class WebKitCdp(Func<string, JsonNode?, CancellationToken, Task<JsonObject>> send,
    Func<CancellationToken, Task<JsonObject>>? resume = null, Func<JsonObject, Task>? emit = null)
{
    private int context = 1;
    private readonly Dictionary<string, string> bootstrap = [];
    private readonly string debuggerId = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string> sources = [];
    private static JsonObject Error(string message) => new() { ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message } };

    public JsonObject Event(JsonObject data)
    {
        var method = (string?)data["method"];
        if (method == "Runtime.executionContextCreated" && data["params"]?["context"]?["id"] is JsonValue id && id.TryGetValue<int>(out int number))
            context = number;
        if (data["params"] is JsonObject details)
        {
            switch (method)
            {
                case "Debugger.globalObjectCleared":
                    sources.Clear();
                    break;
                case "Debugger.scriptParsed" or "Debugger.scriptFailedToParse":
                    string url = (string?)details["url"] ?? (string?)details["sourceURL"] ?? "";
                    if (sources.Count >= 8192) sources.Clear();
                    if ((string?)details["scriptId"] is { } script) sources[script] = url;
                    details["url"] = url;
                    details["executionContextId"] ??= context;
                    details["hash"] ??= "";
                    break;
                case "Debugger.paused":
                    details["reason"] = (string?)details["reason"] switch
                    {
                        "Listener" => "EventListener", "XHR" => "XHR", "DOM" => "DOM",
                        "CSPViolation" => "CSPViolation", "exception" => "exception", "assert" => "assert", _ => "other"
                    };
                    if ((string?)details["data"]?["breakpointId"] is string bp) details["hitBreakpoints"] = new JsonArray(bp);
                    if (details["callFrames"] is not JsonArray frames) break;
                    for (int i = frames.Count - 1; i >= 0; i--)
                    {
                        if (frames[i] is not JsonObject frame) continue;
                        var scriptId = (string?)frame["location"]?["scriptId"];
                        if (i > 0 && scriptId is null or "" or "0") { frames.RemoveAt(i); continue; }
                        frame["url"] ??= sources.GetValueOrDefault(scriptId ?? "") ?? "";
                        if (frame["scopeChain"] is not JsonArray scopes) continue;
                        foreach (var scope in scopes.OfType<JsonObject>())
                        {
                            scope["type"] = (string?)scope["type"] switch
                            {
                                "local" or "functionName" => "local", "global" => "global", "block" or "nestedLexical" => "block",
                                "catch" => "catch", "globalLexicalEnvironment" => "script", "with" or "withName" => "with",
                                "module" => "module", _ => "closure"
                            };
                            if (scope.Remove("location", out var location)) scope["startLocation"] = location;
                        }
                    }
                    break;
                case "Runtime.executionContextCreated" when details["context"] is JsonObject execution:
                    execution["origin"] ??= "";
                    execution["name"] ??= "";
                    execution["auxData"] ??= new JsonObject { ["frameId"] = execution["frameId"]?.DeepClone(),
                        ["isDefault"] = (string?)execution["type"] is null or "normal" };
                    break;
            }
        }
        if (method != "Console.messageAdded" || data["params"]?["message"] is not JsonObject message) return data;
        string level = (string?)message["level"] ?? "log";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (message["timestamp"] is JsonValue time && time.TryGetValue<double>(out double seconds) && double.IsFinite(seconds))
            timestamp = (long)(seconds * 1000);
        if ((string?)message["source"] != "console-api")
        {
            return new JsonObject { ["method"] = "Log.entryAdded", ["params"] = new JsonObject { ["entry"] = new JsonObject {
                ["level"] = level == "log" ? "info" : level, ["source"] = (string?)message["source"] ?? "other",
                ["text"] = (string?)message["text"] ?? "", ["url"] = (string?)message["url"], ["timestamp"] = timestamp } } };
        }
        string type = (string?)message["type"] ?? "log";
        if (type == "log") type = level;
        var arguments = message["parameters"] is JsonArray { Count: > 0 } items ? items.DeepClone() :
            new JsonArray(new JsonObject { ["type"] = "string", ["value"] = (string?)message["text"] ?? "" });
        return new JsonObject { ["method"] = "Runtime.consoleAPICalled", ["params"] = new JsonObject
            { ["type"] = type, ["executionContextId"] = context, ["args"] = arguments, ["timestamp"] = timestamp } };
    }

    public async Task<JsonObject> CommandAsync(string method, JsonObject parameters, CancellationToken token)
    {
        switch (method)
        {
            case "Profiler.setSamplingInterval": return Error("WebKit sets the CPU sampling interval.");
            case "Profiler.enable": case "Profiler.disable":
                return Success();
            case "Profiler.start": case "Profiler.stop": case "Tracing.start": case "Tracing.end":
            case "HeapProfiler.takeHeapSnapshot": case "HeapProfiler.startTrackingHeapObjects": case "HeapProfiler.stopTrackingHeapObjects":
                return await ProfileCommandAsync(method, parameters, token);
            case "HeapProfiler.enable": return await send("Heap.enable", new JsonObject(), token);
            case "HeapProfiler.disable": return await send("Heap.disable", new JsonObject(), token);
            case "HeapProfiler.collectGarbage": return await send("Heap.gc", new JsonObject(), token);
            case "HeapProfiler.getObjectByHeapObjectId":
                if (!long.TryParse(parameters["objectId"]?.ToString(), out var heapId) || heapId < 0) return Error("Invalid heap object identifier.");
                var heapArgs = new JsonObject { ["heapObjectId"] = heapId };
                if (parameters["objectGroup"] != null) heapArgs["objectGroup"] = parameters["objectGroup"]!.DeepClone();
                return await send("Heap.getRemoteObject", heapArgs, token);
            case "Runtime.runIfWaitingForDebugger":
                return resume == null ? new JsonObject { ["result"] = new JsonObject() } : await resume(token);
            case "Page.addScriptToEvaluateOnNewDocument":
            case "Page.removeScriptToEvaluateOnNewDocument":
                if (!string.IsNullOrEmpty((string?)parameters["worldName"]) || (bool?)parameters["runImmediately"] == true ||
                    (bool?)parameters["includeCommandLineAPI"] == true)
                    return Error("Safari supports startup scripts in the main world of future documents only.");
                bool adding = method.StartsWith("Page.add", StringComparison.Ordinal);
                var identifier = adding ? Guid.NewGuid().ToString("N") : (string?)parameters["identifier"];
                var next = new Dictionary<string, string>(bootstrap);
                if (adding && (string?)parameters["source"] is string source) next.Add(identifier!, source);
                else if (adding || identifier == null || !next.Remove(identifier)) return Error("Missing source or unknown startup script.");
                var options = new JsonObject();
                if (next.Count > 0) options["source"] = string.Join("\n;\n", next.Values);
                var updated = await send("Page.setBootstrapScript", options, token);
                if (updated["error"] != null) return updated;
                if (adding) bootstrap.Add(identifier!, next[identifier!]);
                else bootstrap.Remove(identifier!);
                return new JsonObject { ["result"] = adding ? new JsonObject { ["identifier"] = identifier } : new JsonObject() };
            case "Page.createIsolatedWorld":
                return Error("This WebKit target cannot create an isolated execution world.");
            case "Network.setUserAgentOverride":
            case "Emulation.setUserAgentOverride":
                if (parameters.Count != 1 || (string?)parameters["userAgent"] is not string agent)
                    return Error("Safari supports overriding only userAgent.");
                return await send("Page.overrideUserAgent", string.IsNullOrEmpty(agent) ? new JsonObject() : new JsonObject { ["value"] = agent }, token);
            case "Emulation.setEmulatedMedia":
                if (parameters["features"] is JsonArray { Count: > 0 }) return Error("Unsupported media features.");
                return await send("Page.setEmulatedMedia", new JsonObject { ["media"] = (string?)parameters["media"] ?? "" }, token);
            case "Debugger.getPossibleBreakpoints":
                if (parameters["end"] == null || (bool?)parameters["restrictToFunction"] == true)
                    return Error("Safari needs an explicit breakpoint range without function filtering.");
                parameters.Remove("restrictToFunction");
                method = "Debugger.getBreakpointLocations";
                break;
            case "Network.setCacheDisabled":
                if (parameters["cacheDisabled"] == null) return Error("Missing cacheDisabled.");
                return await send("Network.setResourceCachingDisabled", new JsonObject { ["disabled"] = (bool)parameters["cacheDisabled"]! }, token);
            case "Debugger.enable":
                var enabled = await send(method, new JsonObject(), token);
                if (enabled["error"] != null) return enabled;
                var activate = await send("Debugger.setBreakpointsActive", new JsonObject { ["active"] = true }, token);
                if (activate["error"] != null) return activate;
                return new JsonObject { ["result"] = new JsonObject { ["debuggerId"] = debuggerId } };
            case "Debugger.setBreakpoint":
            case "Debugger.setBreakpointByUrl":
                if (parameters.Remove("condition", out var condition) && condition != null)
                {
                    parameters["options"] ??= new JsonObject();
                    parameters["options"]!["condition"] = condition;
                }
                break;
            case "Runtime.getProperties":
                bool accessors = parameters.Remove("accessorPropertiesOnly", out var accessor) && (bool?)accessor == true;
                bool named = parameters.Remove("nonIndexedPropertiesOnly", out var nonIndexed) && (bool?)nonIndexed == true;
                var properties = await send(method, parameters, token);
                if (properties["result"] is not JsonObject container || !container.Remove("properties", out var node) || node is not JsonArray list)
                    return properties;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] is not JsonObject property) continue;
                    var name = (string?)property["name"] ?? "";
                    if (accessors && !property.ContainsKey("get") && !property.ContainsKey("set") ||
                        named && name.Length > 0 && name.All(char.IsAsciiDigit))
                    { list.RemoveAt(i); continue; }
                    property["configurable"] ??= false;
                    property["enumerable"] ??= false;
                }
                container["result"] = list;
                return properties;
            case "Debugger.evaluateOnCallFrame":
            case "Runtime.evaluate":
            case "Runtime.callFunctionOn":
                // WebKit does not implement the eager-evaluation side-effect guard. Never execute a preview.
                if ((bool?)parameters["throwOnSideEffect"] == true) return Error("Side-effect-free previews are unavailable in WebKit.");
                parameters.Remove("throwOnSideEffect");
                if (parameters.Remove("userGesture", out var gesture)) parameters["emulateUserGesture"] = gesture;
                if (parameters.ContainsKey("uniqueContextId")) return Error("WebKit cannot address a unique Chromium context.");
                if (method == "Runtime.callFunctionOn" && parameters["objectId"] == null)
                {
                    var global = new JsonObject { ["expression"] = "globalThis" };
                    if (parameters.Remove("executionContextId", out var exec)) global["contextId"] = exec;
                    var resolved = await send("Runtime.evaluate", global, token);
                    if (resolved["error"] != null) return resolved;
                    if ((string?)resolved["result"]?["result"]?["objectId"] is not string globalId)
                        return Error("WebKit did not return the requested global object.");
                    parameters["objectId"] = globalId;
                }
                if (parameters.Remove("silent", out var silent)) parameters["doNotPauseOnExceptionsAndMuteConsole"] = silent;
                bool awaitPromise = method == "Runtime.evaluate" && parameters.Remove("awaitPromise", out var wait) && (bool?)wait == true;
                bool byValue = (bool?)parameters["returnByValue"] == true;
                if (awaitPromise && byValue) parameters["returnByValue"] = false;
                var evaluated = await send(method, parameters, token);
                if (awaitPromise && evaluated["result"]?["result"] is JsonObject obj && (string?)obj["objectId"] is string id &&
                    (bool?)evaluated["result"]?["wasThrown"] != true)
                {
                    if ((string?)obj["className"] == "Promise" || (string?)obj["subtype"] == "promise")
                        evaluated = await send("Runtime.awaitPromise", new JsonObject { ["promiseObjectId"] = id, ["returnByValue"] = byValue }, token);
                    else if (byValue)
                        evaluated = await send("Runtime.callFunctionOn", new JsonObject { ["objectId"] = id,
                            ["functionDeclaration"] = "function() { return this; }", ["returnByValue"] = true }, token);
                }
                if (evaluated["result"] is JsonObject value && value.Remove("wasThrown", out var thrown) && (bool?)thrown == true)
                    value["exceptionDetails"] = new JsonObject { ["text"] = "Uncaught", ["exceptionId"] = 1,
                        ["lineNumber"] = 0, ["columnNumber"] = 0, ["exception"] = value["result"]?.DeepClone() };
                return evaluated;
            case "Runtime.enable":
                var response = await send(method, parameters, token);
                if (response["error"] == null) await send("Console.enable", new JsonObject(), token);
                return response;
            case "Log.enable": method = "Console.enable"; break;
            case "Log.disable": method = "Console.disable"; break;
            case "Runtime.discardConsoleEntries":
            case "Log.clear": method = "Console.clearMessages"; break;
            case "Page.getFrameTree": method = "Page.getResourceTree"; break;
            case "Page.captureScreenshot":
            case "Page.getLayoutMetrics":
                var rect = parameters["clip"] as JsonObject;
                if (rect == null || method == "Page.getLayoutMetrics")
                {
                    var measured = await send("Runtime.evaluate", new JsonObject
                    {
                        ["expression"] = "({x:scrollX,y:scrollY,width:innerWidth,height:innerHeight,w:document.documentElement.scrollWidth,h:document.documentElement.scrollHeight})",
                        ["returnByValue"] = true
                    }, token);
                    if (measured["error"] != null) return measured;
                    rect = measured["result"]?["result"]?["value"] as JsonObject;
                }
                if (rect == null) return Error("WebKit did not provide viewport dimensions.");
                int Number(string key) => checked((int)((double?)rect[key] ?? 0));
                int x = Number("x"), y = Number("y"), width = Number("width"), height = Number("height");
                if (width < 1 || height < 1) return Error("Empty viewport.");
                if (method == "Page.getLayoutMetrics")
                {
                    var layout = new JsonObject { ["pageX"] = x, ["pageY"] = y, ["clientWidth"] = width, ["clientHeight"] = height };
                    var visual = layout.DeepClone().AsObject();
                    visual["offsetX"] = 0; visual["offsetY"] = 0; visual["scale"] = 1;
                    var size = new JsonObject { ["x"] = 0, ["y"] = 0, ["width"] = Number("w"), ["height"] = Number("h") };
                    return new JsonObject { ["result"] = new JsonObject { ["cssLayoutViewport"] = layout, ["cssVisualViewport"] = visual,
                        ["cssContentSize"] = size, ["layoutViewport"] = layout.DeepClone(), ["visualViewport"] = visual.DeepClone(),
                        ["contentSize"] = size.DeepClone() } };
                }
                if ((string?)parameters["format"] is not (null or "png") || (double?)rect["scale"] is not (null or 1))
                    return Error("Safari capture supports PNG at the original scale.");
                var reply = await send("Page.snapshotRect", new JsonObject
                    { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height, ["coordinateSystem"] = "Page" }, token);
                if (reply["error"] != null) return reply;
                if ((string?)reply["result"]?["dataURL"] is not string url) return Error("No screenshot returned.");
                int index = url.IndexOf("base64,", StringComparison.Ordinal);
                return new JsonObject { ["result"] = new JsonObject { ["data"] = index < 0 ? url : url[(index + 7)..] } };
        }
        return await send(method, parameters, token);
    }
}
