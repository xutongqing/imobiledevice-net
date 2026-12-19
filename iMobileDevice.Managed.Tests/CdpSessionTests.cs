namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Tools;
using Xunit;

public class CdpSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutoAttachFiltersTargetsRoutesCommandsAndReleasesThePage(bool pause)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var front = new TcpClient();
        await front.ConnectAsync(endpoint, token);
        using var back = await listener.AcceptTcpClientAsync(token);
        using var client = WebSocket.CreateFromStream(front.GetStream(), false, null, TimeSpan.Zero);
        using var bridge = WebSocket.CreateFromStream(back.GetStream(), true, null, TimeSpan.Zero);
        using var inspector = new TcpClient();
        await inspector.ConnectAsync(endpoint, token);
        using var device = await listener.AcceptTcpClientAsync(token);
        var wire = new PlistServiceWire(device.GetStream());
        var page = new InspectablePage("Browser", "app:1", "demo", 3, "WIRTypeWebPage", "test", "https://example.test/");
        var cdp = new SafariCdpDiscovery(_ => Task.FromResult<Stream>(inspector.GetStream()));
        cdp.UpdatePages([page with { Id = 4, Type = "WIRTypeServiceWorker" }, page]);
        var serving = cdp.BrowserAsync(bridge, null, token);

        async Task Send(object command) =>
            await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command), WebSocketMessageType.Text, true, token);
        async Task<JsonNode> Receive()
        {
            using var bytes = new MemoryStream();
            var chunk = new byte[256];
            while (true)
            {
                var part = await client.ReceiveAsync(chunk, token);
                Assert.Equal(WebSocketMessageType.Text, part.MessageType);
                bytes.Write(chunk, 0, part.Count);
                if (part.EndOfMessage) return JsonNode.Parse(bytes.ToArray())!;
            }
        }
        async Task<PlistDictionary> Request(string selector)
        {
            var request = (await wire.ReceiveAsync(token)).AsDictionary();
            await wire.ReceiveAsync(token);
            Assert.Equal(selector, request.GetString("__selector"));
            return request.GetDictionary("__argument")!;
        }
        Task Reply(object data) => wire.SendAsync(new PlistDictionary { ["__selector"] = "_rpc_applicationSentData:",
            ["__argument"] = new PlistDictionary { ["WIRApplicationIdentifierKey"] = page.ApplicationId, ["WIRPageIdentifierKey"] = page.Id,
                ["WIRMessageDataKey"] = JsonSerializer.SerializeToUtf8Bytes(data) } }, token);

        await Send(new { id = 10, method = "Target.setAutoAttach", @params = new { autoAttach = true, flatten = true,
            waitForDebuggerOnStart = pause, filter = new object[] {new { type = "service_worker", exclude = true }, new { }} } });
        await Request("_rpc_reportIdentifier:");
        var setup = await Request("_rpc_forwardSocketSetup:");
        Assert.Equal(page.Id, setup.GetInt64("WIRPageIdentifierKey"));
        Assert.Equal(pause, setup.GetBoolean("WIRAutomaticallyPause"));
        await Reply(new { method = "Target.targetCreated", @params = new { targetInfo = new { targetId = "page", isPaused = pause } } });
        var attached = await Receive();
        Assert.Equal("Target.attachedToTarget", (string?)attached["method"]);
        Assert.True((bool?)attached["params"]!["targetInfo"]!["attached"]);
        string sessionId = (string)attached["params"]!["sessionId"]!;
        Assert.Equal(10, (int?)(await Receive())["id"]);
        Assert.Equal(pause, (bool?)attached["params"]!["waitingForDebugger"]);
        if (pause)
        {
            await Send(new { id = 14, sessionId, method = "Runtime.runIfWaitingForDebugger" });
            var resume = JsonNode.Parse((await Request("_rpc_forwardSocketData:")).GetData("WIRSocketDataKey")!)!;
            Assert.Equal("Target.resume", (string?)resume["method"]);
            Assert.Equal("page", (string?)resume["params"]!["targetId"]);
            await Reply(new { id = (int)resume["id"]!, result = new { } });
            Assert.Equal(14, (int?)(await Receive())["id"]);
        }
        await Send(new { id = 11, sessionId, method = "Network.setCacheDisabled", @params = new { cacheDisabled = true } });
        var data = await Request("_rpc_forwardSocketData:");
        var command = JsonNode.Parse(data.GetData("WIRSocketDataKey")!)!;
        var payload = JsonNode.Parse((string)command["params"]!["message"]!)!;
        Assert.Equal("Network.setResourceCachingDisabled", (string?)payload["method"]);
        await Reply(new { method = "Target.dispatchMessageFromTarget", @params = new { targetId = "page",
            message = JsonSerializer.Serialize(new { id = (int)payload["id"]!, result = new { } }) } });
        var response = await Receive();
        Assert.Equal(11, (int?)response["id"]);
        Assert.Equal(sessionId, (string?)response["sessionId"]);
        await Send(new { id = 12, method = "Target.setAutoAttach", @params = new { autoAttach = false } });
        await Request("_rpc_forwardDidClose:");
        var detached = await Receive();
        Assert.Equal("Target.detachedFromTarget", (string?)detached["method"]);
        Assert.Equal(sessionId, (string?)detached["params"]!["sessionId"]);
        Assert.Equal(12, (int?)(await Receive())["id"]);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        await serving.WaitAsync(token);
    }
}
