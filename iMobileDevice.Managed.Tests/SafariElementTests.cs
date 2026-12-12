namespace iMobileDevice.Managed.Tests;

using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Services;
using Xunit;

public class SafariElementTests
{
    [Fact]
    public async Task ResolvesChildHandlesInTheSameSessionAndReleasesModifiers()
    {
        var calls = new List<(string Name, JsonNode Args)>();
        int lookups = 0;
        await using var browser = new SafariBrowser("win", (name, parameters, _) =>
        {
            var args = JsonSerializer.SerializeToNode(parameters)!;
            calls.Add((name, args));
            string? script = (string?)args["function"];
            string result = script?.Contains("document.evaluate") == true
                ? ++lookups switch { 1 => "[]", 2 => """[{"session-node-S":"form"}]""", _ => """[{"session-node-S":"field"}]""" }
                : "null";
            return Task.FromResult<JsonNode?>(new JsonObject { ["result"] = result });
        }, "S") { ImplicitWait = TimeSpan.FromSeconds(2) };
        var form = await browser.FindElementAsync("form#checkout");
        Assert.Equal("form", form!.Node);
        var child = await form.FindElementAsync(".//input[@name='q']", SafariLocator.XPath);
        Assert.Equal("field", child!.Node);
        var find = calls.Last().Args;
        Assert.DoesNotContain("@name", (string)find["function"]!);
        Assert.Equal("""{"session-node-S":"form"}""", (string?)find["arguments"]![2]);
        await child.SendKeysAsync("\ue009A\ue000中文😄\ue008\ue007");
        var keys = calls.Last().Args["interactions"]!;
        Assert.Equal("Control", (string?)keys[0]!["key"]);
        Assert.Equal("KeyRelease", (string?)keys[2]!["type"]);
        Assert.Equal("中文😄", (string?)keys[3]!["text"]);
        Assert.Equal("Enter", (string?)keys[5]!["key"]);
        Assert.Equal("KeyRelease", (string?)keys[6]!["type"]);
        await browser.SwitchWindowAsync("new");
        await Assert.ThrowsAsync<InvalidOperationException>(() => child.ClickAsync());
        Assert.Equal("switchToBrowsingContext", calls.Last().Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PointerInputRequiresAnUnobscuredLayout(bool obscured)
    {
        var calls = new List<(string Name, JsonNode Args)>();
        await using var browser = new SafariBrowser("win", (name, parameters, _) =>
        {
            var args = JsonSerializer.SerializeToNode(parameters)!;
            calls.Add((name, args));
            return Task.FromResult<JsonNode?>(name switch
            {
                "computeElementLayout" => JsonSerializer.SerializeToNode(new { isObscured = obscured, inViewCenterPoint = new { x = 45, y = 32 } }),
                "evaluateJavaScriptFunction" => new JsonObject { ["result"] = "\"button\"" },
                "takeScreenshot" => new JsonObject { ["data"] = "AQI=" },
                _ => null
            });
        }, "S");
        var button = new SafariElement(browser, "target");
        if (obscured)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => button.ClickAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => button.TouchAsync());
            Assert.DoesNotContain(calls, c => c.Name.StartsWith("perform"));
            return;
        }
        await button.ClickAsync();
        Assert.Equal("LayoutViewport", (string?)calls[^2].Args["coordinateSystem"]);
        Assert.Equal(45, (int?)calls.Last().Args["position"]?["x"]);
        await button.TouchAsync();
        var touch = calls.Last();
        Assert.Equal("performInteractionSequence", touch.Name);
        Assert.Equal("Touch", (string?)touch.Args["inputSources"]![0]!["sourceType"]);
        Assert.Equal("Left", (string?)touch.Args["steps"]![0]!["states"]![0]!["pressedButton"]);
        Assert.Null(touch.Args["steps"]![1]!["states"]![0]!["pressedButton"]);
        Assert.Equal(new byte[] {1, 2}, await button.ScreenshotAsync());
        Assert.Equal("target", (string?)calls.Last().Args["nodeHandle"]);
    }

    [Fact]
    public async Task MismatchedSessionAndCrossBrowserArgumentsAreRejected()
    {
        await using var other = new SafariBrowser("win", (_, _, _) => throw new InvalidOperationException(), "other");
        await using var browser = new SafariBrowser("win", (_, _, _) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["result"] = """[{"session-node-other":"node"}]""" }), "mine");
        await Assert.ThrowsAsync<InvalidDataException>(() => browser.FindElementAsync("button"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ExecuteAsync("return arguments[0]", [new SafariElement(other, "node")]));
    }
}
