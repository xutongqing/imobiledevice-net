namespace iMobileDevice.Managed.Services;

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

public enum SafariLocator { Css, Id, Name, TagName, ClassName, XPath, LinkText, PartialLinkText }

public sealed partial class SafariBrowser
{
    private readonly string nodeKey;
    public TimeSpan ImplicitWait { get; set; }

    public Task WaitForNavigationAsync(CancellationToken token = default) =>
        InvokeAsync("waitForNavigationToComplete", new { browsingContextHandle = handle, frameHandle = frame, pageLoadTimeout = 300000 }, token);
    public async Task<string> CurrentUrlAsync(CancellationToken token = default)
    {
        await WaitForNavigationAsync(token).ConfigureAwait(false);
        return (string?) (await GetContextAsync(token).ConfigureAwait(false))["url"] ?? throw new InvalidDataException("No context URL.");
    }
    public async Task<string> TitleAsync(CancellationToken token = default)
    {
        await WaitForNavigationAsync(token).ConfigureAwait(false);
        return (string?)await EvaluateExpressionAsync("document.title", token).ConfigureAwait(false) ?? "";
    }
    public async Task<string> PageSourceAsync(CancellationToken token = default) =>
        (string?)await EvaluateExpressionAsync("document.documentElement.outerHTML", token).ConfigureAwait(false) ?? "";

    public Task MaximizeAsync(CancellationToken token = default) => InvokeAsync("maximizeWindowOfBrowsingContext", new { handle }, token);
    public Task MinimizeAsync(CancellationToken token = default) => InvokeAsync("hideWindowOfBrowsingContext", new { handle }, token);
    public Task FullscreenAsync(CancellationToken token = default) =>
        ExecuteAsync("const e=document.documentElement; (e.requestFullscreen || e.webkitRequestFullscreen).call(e);", [], token);
    public Task DefaultFrameAsync(CancellationToken token = default) => SelectFrameAsync("", token);

    public async Task SwitchFrameAsync(SafariElement element, CancellationToken token = default)
    {
        element.Validate(this);
        var result = await InvokeAsync("resolveChildFrameHandle", new { browsingContextHandle = handle, frameHandle = frame, nodeHandle = element.Node }, token).ConfigureAwait(false);
        await SelectFrameAsync((string?)result?["result"] ?? throw new IOException("No child frame."), token).ConfigureAwait(false);
    }

    internal string[] SerializeArguments(object?[] values) => values.Select(value =>
    {
        if (value is not SafariElement e) return JsonSerializer.Serialize(value);
        e.Validate(this);
        return JsonSerializer.Serialize(new Dictionary<string, string> { [nodeKey] = e.Node });
    }).ToArray();

    public async Task<JsonNode?> ExecuteWithCallbackAsync(string script, object?[] arguments, int timeoutMs = 30000, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        var result = await InvokeAsync("evaluateJavaScriptFunction", new
        {
            browsingContextHandle = handle, frameHandle = frame, function = "function(){\n" + script + "\n}",
            arguments = SerializeArguments(arguments), expectsImplicitCallbackArgument = true, callbackTimeout = timeoutMs
        }, token).ConfigureAwait(false);
        return JsonNode.Parse((string?)result?["result"] ?? "null");
    }

    // Keep strings supplied by the caller separate from the script, including XPath and link text.
    private const string Locate = """
        const [by, value, root] = arguments, scope = root || document;
        switch (by) {
          case 'Css': return Array.from(scope.querySelectorAll(value));
          case 'TagName': return Array.from(scope.getElementsByTagName(value));
          case 'ClassName': return Array.from(scope.getElementsByClassName(value));
          case 'Id': case 'Name':
            return Array.from(scope.querySelectorAll('*')).filter(e => e.getAttribute(by.toLowerCase()) === value);
          case 'LinkText': case 'PartialLinkText':
            return Array.from(scope.querySelectorAll('a')).filter(e => {
              const label = e.innerText.trim().replace(/\s+/g, ' ');
              return by === 'LinkText' ? label === value : label.includes(value);
            });
          case 'XPath': {
            const found = document.evaluate(value, scope, null, XPathResult.ORDERED_NODE_SNAPSHOT_TYPE, null);
            return Array.from({length:found.snapshotLength}, (_,i) => found.snapshotItem(i)).filter(n => n.nodeType === 1);
          }
          default: throw new Error('Invalid locator');
        }
        """;

    public async Task<SafariElement?> FindElementAsync(string value, SafariLocator by = SafariLocator.Css, CancellationToken token = default) =>
        (await FindWithinAsync(null, value, by, token).ConfigureAwait(false)).FirstOrDefault();

    public Task<SafariElement[]> FindElementsAsync(string value, SafariLocator by = SafariLocator.Css, CancellationToken token = default) =>
        FindWithinAsync(null, value, by, token);

    internal async Task<SafariElement[]> FindWithinAsync(SafariElement? root, string value, SafariLocator by, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!Enum.IsDefined(by)) throw new ArgumentOutOfRangeException(nameof(by));
        root?.Validate(this);
        await WaitForNavigationAsync(token).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        var wait = ImplicitWait;
        while (true)
        {
            var result = await ExecuteAsync(Locate, [by.ToString(), value, root], token).ConfigureAwait(false);
            if (result is not JsonArray nodes) throw new InvalidDataException("Expected an array of Safari nodes.");
            if (nodes.Count != 0 || clock.Elapsed >= wait)
                return nodes.Select(n => new SafariElement(this, (string?)n?[nodeKey] ??
                    throw new InvalidDataException("The element belongs to a different automation session."))).ToArray();
            await Task.Delay((int)Math.Clamp((wait - clock.Elapsed).TotalMilliseconds, 1, 100), token).ConfigureAwait(false);
        }
    }

    public Task PerformActionsAsync(object[] sources, object[] steps, CancellationToken token = default)
    {
        if (sources.Length == 0 || steps.Length == 0) throw new ArgumentException("Provide input sources and interaction steps.");
        return InvokeAsync("performInteractionSequence", new { handle, frameHandle = frame, inputSources = sources, steps }, token);
    }

    public Task ReleaseActionsAsync(CancellationToken token = default) =>
        InvokeAsync("cancelInteractionSequence", new { handle }, token);

    internal static List<object> KeyEvents(string text)
    {
        string[] keys = ["", "Cancel", "Help", "Backspace", "Tab", "Clear", "Return", "Enter", "Shift", "Control",
            "Alternate", "Pause", "Escape", "Space", "PageUp", "PageDown", "End", "Home", "LeftArrow", "UpArrow",
            "RightArrow", "DownArrow", "Insert", "Delete", "Semicolon", "Equals"];
        string[] pad = ["Multiply", "Add", "Separator", "Subtract", "Decimal", "Divide"];
        var held = new List<string>();
        var events = new List<object>();
        void Release()
        {
            for (int i = held.Count - 1; i >= 0; i--) events.Add(new { type = "KeyRelease", key = held[i] });
            held.Clear();
        }
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            int code = text[i] - 0xe000;
            string? key = code switch
            {
                >= 0 and <= 0x19 => keys[code],
                >= 0x1a and <= 0x23 => "NumberPad" + (code - 0x1a),
                >= 0x24 and <= 0x29 => "NumberPad" + pad[code - 0x24],
                >= 0x31 and <= 0x3c => "Function" + (code - 0x30),
                0x3d or 0x53 => "Meta",
                >= 0x50 and <= 0x52 => keys[code - 0x48],
                >= 0x54 and <= 0x5d => keys[code - 0x46],
                _ => null
            };
            if (key == null) continue;
            if (i > start) events.Add(new { type = "InsertByKey", text = text[start..i] });
            start = i + 1;
            if (code == 0) { Release(); continue; }
            if (key is "Shift" or "Control" or "Alternate" or "Meta")
            {
                bool release = held.Remove(key);
                if (!release) held.Add(key);
                events.Add(new { type = release ? "KeyRelease" : "KeyPress", key });
            }
            else events.Add(new { type = "InsertByKey", key });
        }
        if (text.Length > start) events.Add(new { type = "InsertByKey", text = text[start..] });
        Release();
        return events;
    }
}

/// <summary>A WebKit node reference scoped to its automation session, window and frame.</summary>
public sealed class SafariElement
{
    private readonly SafariBrowser owner;
    private readonly string window, frame;
    internal SafariElement(SafariBrowser owner, string node)
    {
        this.owner = owner;
        window = owner.CurrentWindow;
        frame = owner.CurrentFrame;
        Node = node;
    }
    public string Node { get; }

    internal void Validate(SafariBrowser browser)
    {
        if (browser != owner || window != owner.CurrentWindow || frame != owner.CurrentFrame)
            throw new InvalidOperationException("The element is outside the current Safari browsing context.");
    }

    public Task<SafariElement[]> FindElementsAsync(string value, SafariLocator by = SafariLocator.Css, CancellationToken token = default) =>
        owner.FindWithinAsync(this, value, by, token);

    public async Task<SafariElement?> FindElementAsync(string value, SafariLocator by = SafariLocator.Css, CancellationToken token = default) =>
        (await FindElementsAsync(value, by, token).ConfigureAwait(false)).FirstOrDefault();

    private Task<JsonNode?> Eval(string script, CancellationToken token, string? name = null) =>
        owner.ExecuteAsync("const [e,name]=arguments;\n" + script, [this, name], token);

    public async Task<string> TagNameAsync(CancellationToken token = default) =>
        (string?)await Eval("return e.localName;", token).ConfigureAwait(false) ?? "";
    public async Task<string> TextAsync(CancellationToken token = default) =>
        (string?)await Eval("return e.innerText ?? e.textContent;", token).ConfigureAwait(false) ?? "";
    public async Task<string?> AttributeAsync(string name, CancellationToken token = default) =>
        (string?)await Eval("return e.getAttribute(name);", token, name).ConfigureAwait(false);
    public Task<JsonNode?> PropertyAsync(string name, CancellationToken token = default) =>
        Eval("return e[name];", token, name);
    public async Task<string?> CssAsync(string name, CancellationToken token = default) =>
        (string?)await Eval("return getComputedStyle(e).getPropertyValue(name);", token, name).ConfigureAwait(false);
    public async Task<bool> IsDisplayedAsync(CancellationToken token = default) =>
        (bool?)await Eval("""
            if (!e.getClientRects().length) return false;
            if (e.checkVisibility) return e.checkVisibility({checkOpacity:true, checkVisibilityCSS:true});
            for (let p=e;p;p=p.parentElement) {
                const s = getComputedStyle(p);
                if (s.visibility !== 'visible' || s.opacity === '0' || s.display === 'none') return false;
            }
            return true;
            """, token).ConfigureAwait(false) == true;
    public async Task<bool> IsSelectedAsync(CancellationToken token = default) =>
        (bool?)await Eval("return !!(e.selected || e.checked);", token).ConfigureAwait(false) == true;
    public async Task<bool> IsEnabledAsync(CancellationToken token = default) =>
        (bool?)await Eval("return !e.matches(':disabled');", token).ConfigureAwait(false) == true;
    public async Task<bool> IsEditableAsync(CancellationToken token = default) =>
        (bool?)await Eval("return e.isContentEditable || (e.matches('input,textarea') && e.matches(':read-write'));", token).ConfigureAwait(false) == true;
    public Task ClearAsync(CancellationToken token = default) =>
        Eval("""
            if (e.isContentEditable) e.textContent = '';
            else if (e.matches('input,textarea') && e.matches(':read-write')) e.value = '';
            else throw new Error('Element is not editable');
            for (const type of ['input','change']) e.dispatchEvent(new Event(type, {bubbles:true}));
            """, token);
    public Task SubmitAsync(CancellationToken token = default) =>
        Eval("const f=e.form || e.closest('form'); if (!f) throw new Error('No form'); f.requestSubmit();", token);
    public async Task SendKeysAsync(string keys, CancellationToken token = default)
    {
        await Eval("e.focus(); if (!e.matches(':focus')) throw new Error('Could not focus element');", token).ConfigureAwait(false);
        await owner.SendKeysAsync(keys, token).ConfigureAwait(false);
    }

    public Task<JsonNode?> LayoutAsync(bool scroll = false, CancellationToken token = default)
    {
        Validate(owner);
        return owner.LayoutAsync(Node, scroll, token);
    }

    public async Task<byte[]> ScreenshotAsync(CancellationToken token = default)
    {
        Validate(owner);
        var result = await owner.CommandAsync("takeScreenshot", new { handle = window, frameHandle = frame, nodeHandle = Node,
            scrollIntoViewIfNeeded = true, clipToViewport = true }, token).ConfigureAwait(false);
        return Convert.FromBase64String((string?)result?["data"] ?? throw new InvalidDataException("No element screenshot."));
    }

    private async Task<(int X, int Y)> CenterAsync(CancellationToken token)
    {
        var layout = await LayoutAsync(true, token).ConfigureAwait(false);
        if ((bool?)layout?["isObscured"] == true) throw new InvalidOperationException("Another element obscures the target.");
        if (layout?["inViewCenterPoint"] is not { } center || center["x"] == null || center["y"] == null)
            throw new InvalidOperationException("Element has no visible center.");
        return (checked((int)Math.Round((double)center["x"]!)), checked((int)Math.Round((double)center["y"]!)));
    }

    public async Task ClickAsync(CancellationToken token = default)
    {
        if (await TagNameAsync(token).ConfigureAwait(false) == "option")
        {
            await owner.SelectOptionAsync(Node, token).ConfigureAwait(false);
            return;
        }
        var (x, y) = await CenterAsync(token).ConfigureAwait(false);
        await owner.ClickAsync(x, y, token).ConfigureAwait(false);
    }

    public async Task TouchAsync(CancellationToken token = default)
    {
        var (x, y) = await CenterAsync(token).ConfigureAwait(false);
        const string sourceId = "finger";
        var location = new { x, y };
        await owner.PerformActionsAsync([new { sourceId, sourceType = "Touch" }],
            [new { states = new[] { new { sourceId, location, pressedButton = "Left" } } },
             new { states = new[] { new { sourceId, location } } }], token).ConfigureAwait(false);
    }
}
