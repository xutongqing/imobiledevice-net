namespace iMobileDevice.Managed.Tests;

using System.Text.Json.Nodes;
using iMobileDevice.Managed.Services;
using Xunit;

public class CdpProfilingTests
{
    private static JsonObject Read(string data) => JsonNode.Parse(data)!.AsObject();
    private static Task<JsonObject> Ok() => Task.FromResult(Read("""{"result":{}}"""));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CpuStopRequiresReplyAndSamplesInEitherOrder(bool eventFirst)
    {
        var cdp = new WebKitCdp((method, args, _) =>
        {
            if (method == "ScriptProfiler.startTracking") Assert.True((bool)args!["includeSamples"]!);
            else Assert.Equal("ScriptProfiler.stopTracking", method);
            return Ok();
        });
        await cdp.CommandAsync("Profiler.start", new(), default);
        await cdp.ProfileEventAsync(Read("""{"method":"ScriptProfiler.trackingStart","params":{"timestamp":1}}"""));
        var complete = Read("""
            {"method":"ScriptProfiler.trackingComplete","params":{"timestamp":1.25,"samples":{"stackTraces":[
              {"timestamp":1.1,"stackFrames":[{"name":"leaf","sourceID":3,"line":2,"column":1},{"name":"parent"}]},
              {"timestamp":1.2,"stackFrames":[{"name":"leaf","sourceID":3,"line":2,"column":1},{"name":"parent"}]}]}}}
            """);
        if (eventFirst) await cdp.ProfileEventAsync(complete);
        var stop = cdp.CommandAsync("Profiler.stop", new(), default);
        if (!eventFirst)
        {
            Assert.False(stop.IsCompleted);
            await cdp.ProfileEventAsync(complete);
        }
        var result = (await stop.WaitAsync(TimeSpan.FromSeconds(2)))["result"]!["profile"]!;
        Assert.Equal(3, result["nodes"]!.AsArray().Count);
        Assert.Equal("parent", (string?)result["nodes"]![1]!["callFrame"]!["functionName"]);
        Assert.Equal(2, (int?)result["nodes"]![2]!["hitCount"]);
        Assert.Equal(100000L, (long?)result["timeDeltas"]![1]);
        Assert.Equal(1250000L, (long?)result["endTime"]);
        Assert.NotNull((await cdp.CommandAsync("Profiler.stop", new(), default))["error"]);
    }

    [Fact]
    public async Task HeapSnapshotPreservesNodeIdsAndDeduplicatesRootEdges()
    {
        var events = new List<JsonObject>();
        var cdp = new WebKitCdp((_, _, _) => Ok(), emit: item => { events.Add(item); return Task.CompletedTask; });
        await cdp.CommandAsync("HeapProfiler.startTrackingHeapObjects", new(), default);
        var stop = cdp.CommandAsync("HeapProfiler.stopTrackingHeapObjects", new() { ["reportProgress"] = true }, default);
        var snapshot = """{"nodes":[0,0,0,0,42,10,1,0],"edges":[0,42,0,0,0,42,0,0],"edgeTypes":["Property"],"edgeNames":["key"],"nodeClassNames":["<root>","Array"]}""";
        await cdp.ProfileEventAsync(new() { ["method"] = "Heap.trackingComplete", ["params"] = new JsonObject { ["snapshotData"] = snapshot } });
        Assert.NotNull((await stop.WaitAsync(TimeSpan.FromSeconds(2)))["result"]);
        Assert.True((bool)events[1]["params"]!["finished"]!);
        var heap = Read((string)events[2]["params"]!["chunk"]!);
        Assert.Equal(1, (int?)heap["snapshot"]!["edge_count"]);
        int width = heap["snapshot"]!["meta"]!["node_fields"]!.AsArray().Count;
        Assert.Equal(width, (int?)heap["edges"]![2]);
        Assert.Equal(42, (int?)heap["nodes"]![width + 2]);
    }

    [Fact]
    public async Task InvalidSnapshotDoesNotTerminateSession()
    {
        var cdp = new WebKitCdp((_, _, _) => Task.FromResult(Read("""{"result":{"snapshotData":"{}"}}""")));
        Assert.NotNull((await cdp.CommandAsync("HeapProfiler.takeHeapSnapshot", new(), default))["error"]);
    }

    [Fact]
    public async Task TraceFlushesNestedRecordsAndCleansUp()
    {
        var events = new List<JsonObject>();
        var calls = new List<string>();
        var cdp = new WebKitCdp((name, _, _) => { calls.Add(name); return Ok(); },
            emit: item => { events.Add(item); return Task.CompletedTask; });
        await cdp.CommandAsync("Tracing.start", new(), default);
        await cdp.ProfileEventAsync(Read("""
            {"method":"Timeline.eventRecorded","params":{"record":{"type":"Layout","startTime":2.25,"endTime":2.75,
            "children":[{"type":"Paint","startTime":2.5}]}}}
            """));
        var stop = cdp.CommandAsync("Tracing.end", new(), default);
        await cdp.ProfileEventAsync(Read("""{"method":"Timeline.recordingStopped"}"""));
        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Timeline.disable", calls.Last());
        Assert.Equal(500000L, (long?)events[0]["params"]!["value"]![0]!["dur"]);
        Assert.Equal("Paint", (string?)events[0]["params"]!["value"]![1]!["name"]);
        Assert.Equal("Tracing.tracingComplete", (string?)events[1]["method"]);
    }
}
