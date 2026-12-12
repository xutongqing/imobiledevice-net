namespace iMobileDevice.Tools;

using System.Text.Json.Nodes;
using iMobileDevice.Managed.Services;

internal static class InspectorCommands
{
    internal static InspectablePage Select(IEnumerable<InspectablePage> pages, string? url, string? bundle, string? pageId)
    {
        var matches = pages.Where(p => p.Type != "WIRTypeAutomation" && (url == null || p.Url == url)
            && (bundle == null || bundle == p.BundleId) && (pageId == null || pageId == $"{p.Id}" || pageId == $"{p.ApplicationId}:{p.Id}")).ToArray();
        if (matches.Length == 1) return matches[0];
        if (matches.Length == 0) throw new IOException("No matching inspectable page. Check Safari Web Inspector and the page URL.");
        throw new ArgumentException("Select --page APP:ID from " + string.Join(", ", matches.Select(p => $"{p.ApplicationId}:{p.Id} ({p.Title})")));
    }

    internal static async Task RunAsync(WebInspectorSession inspector, CancellationToken token)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Events()
        {
            try
            {
                await foreach (var item in inspector.Events(end.Token))
                    if (item["method"]?.ToString() is "Console.messageAdded" or "Runtime.consoleAPICalled")
                        Console.Error.WriteLine(item["params"]?.ToJsonString());
            }
            finally { end.Cancel(); }
        }
        var events = Events();
        try
        {
            await inspector.CommandAsync("Console.enable", token: end.Token);
            while (true)
            {
                if (!Console.IsInputRedirected) Console.Error.Write("js> ");
                var expression = await Console.In.ReadLineAsync(end.Token);
                if (expression is null or ".exit") break;
                if (string.IsNullOrWhiteSpace(expression)) continue;
                var result = await inspector.CommandAsync("Runtime.evaluate",
                    new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["generatePreview"] = true }, end.Token);
                if (result["error"] != null || (bool?)result["result"]?["wasThrown"] == true) Console.Error.WriteLine(result.ToJsonString());
                else
                {
                    var value = result["result"]?["result"];
                    Console.WriteLine((value?["value"] ?? value?["description"])?.ToJsonString() ?? "null");
                }
            }
        }
        finally { end.Cancel(); await events.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
    }
}
