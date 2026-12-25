using iMobileDevice.Managed.Services;
namespace iMobileDevice.Managed.Tests;

using System.Text.Json.Nodes;
using iMobileDevice.Tools;
using Xunit;

public class CdpDebuggerTests
{
    private static JsonObject Object(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public async Task PropertyFiltersAndContextArePreserved()
    {
        var calls = new List<(string, JsonNode?)>();
        var cdp = new WebKitCdp((method, args, _) =>
        {
            calls.Add((method, args));
            return Task.FromResult(Object(method switch
            {
                "Runtime.getProperties" => """{"result":{"properties":[{"name":"0","get":{}},{"name":"text"},{"name":"size","get":{}}],"internalProperties":[]}}""",
                "Runtime.evaluate" => """{"result":{"result":{"objectId":"window7"}}}""",
                _ => """{"result":{"wasThrown":true,"result":{"description":"test error"}}}"""
            }));
        });
        var props = await cdp.CommandAsync("Runtime.getProperties",
            Object("""{"objectId":"demo","accessorPropertiesOnly":true,"nonIndexedPropertiesOnly":true}"""), default);
        Assert.Equal("size", (string?)Assert.Single(props["result"]!["result"]!.AsArray())!["name"]);
        Assert.NotNull(props["result"]!["internalProperties"]);
        Assert.False(calls[0].Item2!.AsObject().ContainsKey("accessorPropertiesOnly"));
        var result = await cdp.CommandAsync("Runtime.callFunctionOn", Object("""{"executionContextId":7,"functionDeclaration":"function(){}"}"""), default);
        Assert.Equal(7, (int?)calls[1].Item2!["contextId"]);
        Assert.Equal("window7", (string?)calls[2].Item2!["objectId"]);
        Assert.Equal("test error", (string?)result["result"]!["exceptionDetails"]!["exception"]!["description"]);
    }

    [Fact]
    public async Task DebuggerTranslatesConditionalBreakpointsAndPauseScopes()
    {
        var calls = new List<(string, JsonNode?)>();
        var cdp = new WebKitCdp((method, args, _) =>
        {
            calls.Add((method, args));
            return Task.FromResult(Object("""{"result":{}}"""));
        });
        Assert.NotNull((await cdp.CommandAsync("Debugger.enable", new(), default))["result"]!["debuggerId"]);
        Assert.Equal("Debugger.setBreakpointsActive", calls.Last().Item1);
        await cdp.CommandAsync("Debugger.setBreakpointByUrl", Object("""{"condition":"x>0","lineNumber":3}"""), default);
        Assert.Equal("x>0", (string?)calls.Last().Item2!["options"]!["condition"]);
        cdp.Event(Object("""{"method":"Debugger.scriptParsed","params":{"scriptId":"42","url":"example.js"}}"""));
        var paused = cdp.Event(Object("""
            {"method":"Debugger.paused","params":{"reason":"Listener","data":{"breakpointId":"b"},
             "callFrames":[{"location":{"scriptId":"42"},"scopeChain":[{"type":"nestedLexical","location":{"lineNumber":1}}]},
             {"location":{"scriptId":"0"}}]}}
            """))["params"]!;
        Assert.Equal("EventListener", (string?)paused["reason"]);
        Assert.Equal("b", (string?)paused["hitBreakpoints"]![0]);
        var frame = Assert.Single(paused["callFrames"]!.AsArray())!;
        Assert.Equal("example.js", (string?)frame["url"]);
        Assert.Equal("block", (string?)frame["scopeChain"]![0]!["type"]);
        Assert.NotNull(frame["scopeChain"]![0]!["startLocation"]);
        await cdp.CommandAsync("Network.setCacheDisabled", Object("""{"cacheDisabled":true}"""), default);
        Assert.Equal("Network.setResourceCachingDisabled", calls.Last().Item1);
        Assert.True((bool?)calls.Last().Item2!["disabled"]);
    }
}
