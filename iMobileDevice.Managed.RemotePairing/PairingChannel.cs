namespace iMobileDevice.Managed.RemotePairing;

using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.RemoteXpc;

// RemotePairing uses the same message exchange over a framed stream or a RemoteXPC service.
internal abstract class PairingChannel
{
    internal abstract Task WriteAsync(object message, CancellationToken token);
    internal abstract Task<JsonObject> ReadAsync(CancellationToken token);

    internal sealed class Framed(Stream stream) : PairingChannel
    {
        internal override Task WriteAsync(object message, CancellationToken token) =>
            RemotePairingHandshake.WriteFrameAsync(stream, message, token);

        internal override Task<JsonObject> ReadAsync(CancellationToken token) =>
            RemotePairingHandshake.ReadFrameAsync(stream, token);
    }

    internal sealed class Xpc(RemoteXpcConnection service) : PairingChannel
    {
        internal const string ServiceName = "com.apple.internal.dt.coredevice.untrusted.tunnelservice";
        private const string Envelope = "RemotePairing.ControlChannelMessageEnvelope";

        // Only the outer messages are XPC. The encrypted request body remains JSON.
        internal static Dictionary<string, object?> Wrap(object message) => new()
        {
            ["mangledTypeName"] = Envelope,
            ["value"] = Encode(JsonSerializer.SerializeToElement(message), "", "")
        };

        private static object Encode(JsonElement value, string parent, string name) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => Encode(p.Value, name, p.Name)),
            JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
            JsonValueKind.Number when name == "sequenceNumber" => value.GetUInt64(),
            JsonValueKind.Number => value.GetInt64(),
            JsonValueKind.String when name == "data" || (parent == "streamEncrypted" && name == "_0") => value.GetBytesFromBase64(),
            JsonValueKind.String => value.GetString()!,
            _ => throw new InvalidDataException($"Unsupported RemotePairing field {name}.")
        };

        internal static JsonObject Unwrap(Dictionary<string, object?> body)
        {
            if ((body.TryGetValue("mangledTypeName", out var type) && !Equals(type, Envelope)) ||
                body.GetValueOrDefault("value") is not Dictionary<string, object?> value || !value.ContainsKey("message"))
                throw new InvalidDataException("Unexpected RemotePairing XPC envelope.");
            return JsonSerializer.SerializeToNode(value)!.AsObject();
        }

        internal override Task WriteAsync(object message, CancellationToken token) =>
            service.SendAsync(Wrap(message), expectingReply: false, cancellationToken: token);

        internal override async Task<JsonObject> ReadAsync(CancellationToken token) =>
            Unwrap(await service.ReadServiceMessageAsync(token));
    }
}
