namespace iMobileDevice.Managed.Services;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Usbmuxd;

/// <summary>Controls an already running WebDriverAgent through HTTP or the selected device's usbmux connection.</summary>
public sealed class WebDriverAgentClient : IDisposable
{
    private readonly HttpClient http;
    public string? SessionId { get; set; }

    public WebDriverAgentClient(Uri address, TimeSpan? timeout = null)
        : this(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }, address, timeout) { }

    public WebDriverAgentClient(UsbmuxdClient mux, UsbmuxdDeviceInfo device, ushort port = 8100, TimeSpan? timeout = null)
        : this(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false,
            ConnectCallback = async (_, ct) => await mux.ConnectAsync(device.DeviceId, port, ct).ConfigureAwait(false) },
            new Uri($"http://localhost:{port}/"), timeout) { }

    private WebDriverAgentClient(HttpMessageHandler handler, Uri address, TimeSpan? timeout)
    {
        http = new(handler) { BaseAddress = address, Timeout = timeout ?? TimeSpan.FromSeconds(10) };
    }

    private async Task<JsonObject> RequestAsync(HttpMethod method, string path, object? body, CancellationToken token)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body != null) req.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(req, token).ConfigureAwait(false);
        var data = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        JsonObject? json;
        try { json = string.IsNullOrEmpty(data) ? new() : JsonNode.Parse(data) as JsonObject; }
        catch (System.Text.Json.JsonException e) { throw new HttpRequestException("WDA returned invalid JSON.", e, response.StatusCode); }
        if (json == null) throw new InvalidDataException("Expected a WDA response object.");
        var error = json["value"] as JsonObject;
        if (!response.IsSuccessStatusCode || json["status"]?.ToString() is not (null or "0") || error?["error"] != null)
            throw new HttpRequestException(error?["message"]?.ToString() ?? json["value"]?.ToString() ?? response.ReasonPhrase, null, response.StatusCode);
        return json;
    }

    private static string Session(string id) => $"session/{Uri.EscapeDataString(id)}";
    private string ActiveSession() => Session(SessionId ?? throw new InvalidOperationException("A WDA session is required."));
    private Task<JsonObject> PostAsync(string path, object data, CancellationToken ct) => RequestAsync(HttpMethod.Post, path, data, ct);
    private Task<JsonObject> GetAsync(string path, CancellationToken ct) => RequestAsync(HttpMethod.Get, path, null, ct);
    private string OptionalPath(string path) => SessionId == null ? path : $"{Session(SessionId)}/{path}";

    public async Task<string> StartSessionAsync(string? bundleId = null, CancellationToken token = default)
    {
        var caps = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(bundleId)) caps["bundleId"] = bundleId;
        var result = await PostAsync("session", new { capabilities = new { alwaysMatch = caps }, desiredCapabilities = caps }, token).ConfigureAwait(false);
        var id = (string?)result["sessionId"] ?? (string?)(result["value"] as JsonObject)?["sessionId"];
        return SessionId = !string.IsNullOrEmpty(id) ? id : throw new InvalidDataException("WDA returned no session ID.");
    }

    public Task<JsonObject> GetStatusAsync(CancellationToken token = default) => GetAsync("status", token);
    public async Task<JsonObject> GetWindowSizeAsync(CancellationToken token = default) =>
        (await GetAsync(ActiveSession()+"/window/size", token).ConfigureAwait(false))["value"] as JsonObject ?? throw new InvalidDataException("WDA returned no window size.");
    public async Task<string> GetSourceAsync(CancellationToken token = default) =>
        (string?)(await GetAsync(OptionalPath("source"), token).ConfigureAwait(false))["value"] ?? throw new InvalidDataException("WDA returned no source.");
    public async Task<byte[]> GetScreenshotAsync(CancellationToken token = default) =>
        Convert.FromBase64String((string?)(await GetAsync(OptionalPath("screenshot"), token).ConfigureAwait(false))["value"] ?? throw new InvalidDataException("WDA returned no screenshot."));

    public async Task<string> FindElementAsync(string strategy, string selector, CancellationToken token = default)
    {
        var reply = await PostAsync(ActiveSession()+"/element", new { @using = strategy, value = selector }, token).ConfigureAwait(false);
        var el = reply["value"] as JsonObject;
        return (string?)el?["ELEMENT"] ?? (string?)el?["element-6066-11e4-a52e-4f735466cecf"] ?? (string?)el?["element"]
            ?? throw new InvalidDataException("WDA returned no element ID.");
    }
    public Task ClickAsync(string id, CancellationToken token = default) =>
        PostAsync($"{ActiveSession()}/element/{Uri.EscapeDataString(id)}/click", new JsonObject(), token);
    public Task SwipeAsync(int fromX, int fromY, int toX, int toY, double duration = 0.2, CancellationToken token = default) =>
        PostAsync(ActiveSession()+"/wda/dragfromtoforduration", new { fromX, fromY, toX, toY, duration }, token);
    public async Task SendKeysAsync(string text, CancellationToken token = default)
    {
        var value = text.EnumerateRunes().Select(r => r.ToString()).ToArray();
        try { await PostAsync(ActiveSession()+"/wda/keys", new { value }, token).ConfigureAwait(false); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        { await PostAsync(ActiveSession()+"/keys", new { value }, token).ConfigureAwait(false); }
    }

    public async Task PressButtonAsync(string name, CancellationToken token = default)
    {
        name = name.Trim().Replace("-", "").Replace("_", "").ToLowerInvariant() switch {
            "home" => "home", "volumeup" or "volup" or "volumeupbutton" => "volumeUp",
            "volumedown" or "voldown" or "volumedownbutton" => "volumeDown", "power" or "sleep" or "lockscreen" or "lock" => "lock", _ => name };
        if (SessionId != null)
        {
            try { await PostAsync(ActiveSession()+"/wda/pressButton", new { name }, token).ConfigureAwait(false); return; }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
            var key = name switch { "volumeUp" => "VOLUME_UP", "volumeDown" => "VOLUME_DOWN", "home" => "HOME", "lock" => "LOCK", _ => name };
            try { await PostAsync(ActiveSession()+"/wda/keys", new { keys = new[] { key } }, token).ConfigureAwait(false); return; }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound && name == "home") { }
        }
        if (name != "home") throw new InvalidOperationException("This button requires a WDA session.");
        await PostAsync("wda/homescreen", new JsonObject(), token).ConfigureAwait(false);
    }

    public async Task UnlockAsync(CancellationToken token = default)
    {
        if (SessionId != null)
        {
            try { await PostAsync(ActiveSession()+"/wda/unlock", new JsonObject(), token).ConfigureAwait(false); return; }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
        }
        await PostAsync("wda/unlock", new JsonObject(), token).ConfigureAwait(false);
    }
    public void Dispose() => http.Dispose();
}
