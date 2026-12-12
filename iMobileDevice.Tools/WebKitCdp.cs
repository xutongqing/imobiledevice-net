namespace iMobileDevice.Tools;

using System.Text.Json.Nodes;

// Translate requests that differ between Chromium and WebKit. Preserve native errors and unknown domains.
internal sealed class WebKitCdp(Func<string, JsonNode?, CancellationToken, Task<JsonObject>> send)
{
    private int context = 1;
    private static JsonObject Error(string message) => new() { ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message } };

    public JsonObject Event(JsonObject data)
    {
        var method = (string?)data["method"];
        if (method == "Runtime.executionContextCreated" && data["params"]?["context"]?["id"] is JsonValue id && id.TryGetValue<int>(out int number))
            context = number;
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
            case "Runtime.evaluate":
            case "Runtime.callFunctionOn":
                // WebKit does not implement the eager-evaluation side-effect guard. Never execute a preview.
                if ((bool?)parameters["throwOnSideEffect"] == true) return Error("Side-effect-free previews are unavailable in WebKit.");
                parameters.Remove("throwOnSideEffect");
                if (parameters.Remove("userGesture", out var gesture)) parameters["emulateUserGesture"] = gesture;
                break;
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
