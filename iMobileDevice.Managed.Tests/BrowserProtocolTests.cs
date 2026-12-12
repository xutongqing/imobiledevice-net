namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Tools;
using Xunit;

public class BrowserProtocolTests
{
    [Fact]
    public async Task MapsScreenshotAndConsoleButNeverExecutesEagerPreviews()
    {
        var calls = new List<string>();
        var cdp = new WebKitCdp((method, args, _) =>
        {
            calls.Add(method);
            return Task.FromResult(JsonNode.Parse("""{"result":{"dataURL":"data:image/png;base64,QUJD"}}""")!.AsObject());
        });
        var blocked = await cdp.CommandAsync("Runtime.evaluate", new JsonObject { ["throwOnSideEffect"] = true }, default);
        Assert.NotNull(blocked["error"]);
        Assert.Empty(calls);
        var clip = JsonNode.Parse("""{"clip":{"x":0,"y":0,"width":500,"height":400}}""")!.AsObject();
        var image = await cdp.CommandAsync("Page.captureScreenshot", clip, default);
        Assert.Equal("QUJD", (string?)image["result"]?["data"]);
        Assert.Equal("Page.snapshotRect", Assert.Single(calls));
        await cdp.CommandAsync("Runtime.enable", new(), default);
        Assert.Equal("Console.enable", calls[^1]);
        var message = JsonNode.Parse("""{"method":"Console.messageAdded","params":{"message":{"source":"console-api","level":"warning","text":"demo"}}}""")!.AsObject();
        var result = cdp.Event(message);
        Assert.Equal("Runtime.consoleAPICalled", (string?)result["method"]);
        Assert.Equal("warning", (string?)result["params"]?["type"]);
        Assert.Equal("demo", (string?)result["params"]?["args"]?[0]?["value"]);
    }

    [Fact]
    public async Task FrameSelectionFollowsTheActiveWindow()
    {
        var calls = new List<JsonNode>();
        await using var browser = new SafariBrowser("win", (method, args, _) =>
        {
            calls.Add(JsonSerializer.SerializeToNode(args)!);
            return Task.FromResult<JsonNode?>(new JsonObject { ["result"] = method == "resolveChildFrameHandle" ? "child" : "null" });
        });
        await browser.SwitchFrameAsync(1);
        Assert.Equal("child", browser.CurrentFrame);
        await browser.ExecuteAsync("return null", []);
        Assert.Equal("child", (string?)calls.Last()["frameHandle"]);
        await browser.SwitchWindowAsync("new");
        Assert.Empty(browser.CurrentFrame);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmfiCompletionReportsDeviceDecision(bool accept)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        var ct = timeout.Token;
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var device = await listener.AcceptTcpClientAsync(ct);
        var service = new PlistServiceWire(device.GetStream());
        var task = DeveloperSettings.CompleteAsync(client.GetStream(), ct);
        Assert.Equal(2L, (await service.ReceiveAsync(ct)).AsDictionary().GetInt64("action"));
        await service.SendAsync(new PlistDictionary { ["success"] = accept }, ct);
        if (accept) await task;
        else await Assert.ThrowsAsync<IOException>(() => task);
    }
}
