namespace iMobileDevice.Managed.Services;

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using iMobileDevice.Managed.Plist;

/// <summary>An attachment to a page advertised by Web Inspector. The caller owns the underlying service.</summary>
public sealed class WebInspectorSession : IAsyncDisposable
{
    private readonly PlistServiceWire wire;
    private readonly InspectablePage page;
    private readonly string connection = Guid.NewGuid().ToString().ToUpperInvariant();
    private readonly string sender = Guid.NewGuid().ToString().ToUpperInvariant();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writes = new(1);
    private readonly ConcurrentDictionary<int,TaskCompletionSource<JsonObject>> replies = new();
    private readonly Channel<JsonObject> events = Channel.CreateBounded<JsonObject>(new BoundedChannelOptions(512)
        { SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task reader = Task.CompletedTask;
    private volatile string? target;
    private int next, disposed;
    private volatile string? pausedTarget;
    public bool WaitingForDebugger => pausedTarget != null;
    private WebInspectorSession(Stream stream, InspectablePage page) { wire = new(stream); this.page = page; }
    private PlistDictionary Address() => new() { ["WIRApplicationIdentifierKey"] = page.ApplicationId,
        ["WIRPageIdentifierKey"] = page.Id, ["WIRSenderKey"] = sender };
    private Task SendAsync(string selector, PlistDictionary body, CancellationToken token) =>
        WebInspectorPages.SendAsync(wire, connection, selector, body, token);

    public static Task<WebInspectorSession> AttachAsync(Stream stream, InspectablePage page, TimeSpan timeout, CancellationToken token = default) =>
        AttachAsync(stream, page, timeout, false, token);

    public static async Task<WebInspectorSession> AttachAsync(Stream stream, InspectablePage page, TimeSpan timeout,
        bool pauseOnStart, CancellationToken token)
    {
        if (page.Type == "WIRTypeAutomation") throw new ArgumentException("Choose an inspectable page.");
        var session = new WebInspectorSession(stream, page);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            await session.SendAsync("_rpc_reportIdentifier:", new(), deadline.Token).ConfigureAwait(false);
            var setup = session.Address();
            setup["WIRMessageDataTypeChunkSupportedKey"] = 0;
            setup["WIRAutomaticallyPause"] = pauseOnStart && page.Type != "WIRTypeJavaScript";
            await session.SendAsync("_rpc_forwardSocketSetup:", setup, deadline.Token).ConfigureAwait(false);
            session.reader = session.ReadAsync(session.lifetime.Token);
            if (page.Type != "WIRTypeJavaScript") await session.ready.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public IAsyncEnumerable<JsonObject> Events(CancellationToken token = default) => events.Reader.ReadAllAsync(token);

    public Task<JsonObject> CommandAsync(string method, JsonNode? parameters = null, CancellationToken token = default) =>
        SendCommandAsync(method, parameters, false, token);

    public async Task<JsonObject> ResumeTargetAsync(CancellationToken token = default)
    {
        if (pausedTarget is not { } waiting) return new JsonObject { ["result"] = new JsonObject() };
        var response = await SendCommandAsync("Target.resume", new JsonObject { ["targetId"] = waiting }, true, token).ConfigureAwait(false);
        if (response["error"] == null && pausedTarget == waiting) pausedTarget = null;
        return response;
    }

    private async Task<JsonObject> SendCommandAsync(string method, JsonNode? parameters, bool outer, CancellationToken token)
    {
        int id = Interlocked.Increment(ref next);
        var reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        replies[id] = reply;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var ct = deadline.Token;
        try
        {
            await writes.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var body = new { id, method, @params = parameters ?? new JsonObject() };
                var args = Address();
                args["WIRSocketDataKey"] = outer || target is not string targetId ? JsonSerializer.SerializeToUtf8Bytes(body)
                    : JsonSerializer.SerializeToUtf8Bytes(new { id = -id, method = "Target.sendMessageToTarget",
                        @params = new { targetId, message = JsonSerializer.Serialize(body) } });
                await SendAsync("_rpc_forwardSocketData:", args, ct).ConfigureAwait(false);
            }
            finally { writes.Release(); }
            return await reply.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { replies.TryRemove(id, out _); }
    }

    private async Task ReadAsync(CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                if (await wire.ReceiveAsync(token).ConfigureAwait(false) is not PlistDictionary envelope) continue;
                var args = envelope.GetDictionary("__argument");
                if (args == null || args.GetString("WIRApplicationIdentifierKey") != page.ApplicationId) continue;
                if (envelope.GetString("__selector") == "_rpc_applicationDisconnected:") throw new IOException("Web Inspector application closed.");
                if (args.GetInt64("WIRPageIdentifierKey") is long id && id != page.Id) continue;
                if (args.GetString("WIRDestinationKey") is string destination && destination != sender) continue;
                if (args.GetData("WIRMessageDataKey") is not byte[] bytes || JsonNode.Parse(bytes) is not JsonObject message) continue;
                switch ((string?)message["method"])
                {
                    case "Target.targetCreated":
                        if (target == null && (string?)message["params"]?["targetInfo"]?["targetId"] is string created)
                        {
                            target = created;
                            if ((bool?)message["params"]?["targetInfo"]?["isPaused"] == true) pausedTarget = created;
                            ready.TrySetResult();
                        }
                        continue;
                    case "Target.didCommitProvisionalTarget":
                        if ((string?)message["params"]?["newTargetId"] is string changed) target = changed;
                        continue;
                    case "Target.targetDestroyed" when (target != null && (string?)message["params"]?["targetId"] == target):
                        throw new EndOfStreamException("Web Inspector target closed.");
                    case "Target.dispatchMessageFromTarget":
                        if ((string?)message["params"]?["targetId"] != target ||
                            JsonNode.Parse((string)message["params"]!["message"]!) is not JsonObject inner) continue;
                        message = inner;
                        break;
                }
                if (message["id"] is JsonValue value && value.TryGetValue<int>(out var number))
                {
                    if (number < 0 && message["error"] == null) continue;
                    if (number != int.MinValue && replies.TryGetValue(Math.Abs(number), out var pending)) pending.TrySetResult(message);
                }
                else events.Writer.TryWrite(message);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { failure = e; }
        finally
        {
            var error = failure ?? new EndOfStreamException();
            ready.TrySetException(error);
            foreach (var pending in replies.Values) pending.TrySetException(error);
            events.Writer.TryComplete(failure);
            lifetime.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await writes.WaitAsync(stop.Token).ConfigureAwait(false);
            try { await SendAsync("_rpc_forwardDidClose:", Address(), stop.Token).ConfigureAwait(false); }
            finally { writes.Release(); }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        await reader.ConfigureAwait(false);
        lifetime.Dispose();
    }
}
