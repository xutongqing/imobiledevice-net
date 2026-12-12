namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Tools;
using Xunit;

public class InspectorSessionTests
{
    private static readonly InspectablePage Page = new("Browser", "app:1", "test.browser", 5, "WIRTypeWebPage", "", "https://example.test/");

    [Fact]
    public void DoesNotGuessWhenMultipleWebViewsShareAUrl()
    {
        InspectablePage[] pages = [Page, Page with { ApplicationId = "app:2" }];
        Assert.Throws<ArgumentException>(() => InspectorCommands.Select(pages, Page.Url, null, "5"));
        Assert.Equal(Page, InspectorCommands.Select(pages, null, null, "app:1:5"));
        Assert.Throws<IOException>(() => InspectorCommands.Select(pages, null, "unknown", null));
    }

    [Fact]
    public async Task PageSessionSeparatesNotificationsFromRepliesAndDetaches()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var wire = new PlistServiceWire(server.GetStream());
        async Task<PlistDictionary> Request(string selector)
        {
            var body = (await wire.ReceiveAsync(ct)).AsDictionary();
            Assert.Equal(selector, body.GetString("__selector"));
            await wire.ReceiveAsync(ct);
            return body.GetDictionary("__argument")!;
        }
        Task Send(object data) => wire.SendAsync(new PlistDictionary { ["__selector"] = "_rpc_applicationSentData:",
            ["__argument"] = new PlistDictionary { ["WIRApplicationIdentifierKey"] = Page.ApplicationId,
                ["WIRPageIdentifierKey"] = Page.Id, ["WIRMessageDataKey"] = JsonSerializer.SerializeToUtf8Bytes(data) } }, ct);
        Task Dispatch(object data) => Send(new { method = "Target.dispatchMessageFromTarget",
            @params = new { targetId = "page", message = JsonSerializer.Serialize(data) } });
        var open = WebInspectorSession.AttachAsync(client.GetStream(), Page, TimeSpan.FromSeconds(3), ct);
        await Request("_rpc_reportIdentifier:");
        var setup = await Request("_rpc_forwardSocketSetup:");
        await Send(new { method = "Target.targetCreated", @params = new { targetInfo = new { targetId = "page" } } });
        await using (var page = await open)
        {
            var result = page.CommandAsync("Runtime.evaluate", new JsonObject { ["expression"] = "1+2" }, ct);
            var args = await Request("_rpc_forwardSocketData:");
            var msg = JsonNode.Parse(args.GetData("WIRSocketDataKey")!)!;
            Assert.Equal("Target.sendMessageToTarget", (string?)msg["method"]);
            await Send(new { id = -1, result = new { } });
            await Dispatch(new { method = "Console.messageAdded", @params = new { text = "hello" } });
            await Dispatch(new { id = 1, result = new { value = 3 } });
            Assert.Equal(3, (int?)(await result)["result"]?["value"]);
            await using var events = page.Events(ct).GetAsyncEnumerator();
            Assert.True(await events.MoveNextAsync());
            Assert.Equal("Console.messageAdded", (string?)events.Current["method"]);
        }
        Assert.Equal(setup.GetString("WIRSenderKey"), (await Request("_rpc_forwardDidClose:")).GetString("WIRSenderKey"));
    }

    [Fact]
    public async Task BrowserSwitchesContextsAndPassesSelectorAsData()
    {
        var calls = new List<JsonNode>();
        await using var browser = new SafariBrowser("initial", (op, args, _) =>
        {
            calls.Add(JsonSerializer.SerializeToNode(args)!);
            return Task.FromResult<JsonNode?>(op == "evaluateJavaScriptFunction" ? new JsonObject { ["result"] = "true" } : null);
        });
        await browser.SwitchWindowAsync("other");
        await browser.ClickAsync("button[data-test='demo']");
        Assert.Equal("other", (string?)calls[1]["browsingContextHandle"]);
        Assert.DoesNotContain("demo", (string)calls[1]["function"]!);
        Assert.Contains("demo", (string)calls[1]["arguments"]![0]!);
    }
}
