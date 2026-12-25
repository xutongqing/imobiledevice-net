namespace iMobileDevice.Managed.RemoteXpc;

using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed record ScreenRecording(string Codec, object? Duration, long BytesWritten);

public sealed partial class CoreDeviceClient
{
    private const string CaptureService = "screencaptureservice";
    private const string RecordingFeature = "screenrecording";

    internal static Map RecordingOptions(string codec, string maskPolicy, bool wakeDisplay)
    {
        if (codec is not ("hevc" or "h264")) throw new ArgumentException("Expected hevc or h264.", nameof(codec));
        if (maskPolicy is not ("ignored" or "black" or "premultipliedAlpha")) throw new ArgumentException("Invalid mask policy.", nameof(maskPolicy));
        return new() { ["displayUniqueID"] = null, ["codec"] = codec, ["maskPolicy"] = maskPolicy, ["wakeDisplay"] = wakeDisplay };
    }

    public async Task<Guid> StartScreenRecordingAsync(string codec = "hevc", string maskPolicy = "ignored",
        bool wakeDisplay = true, CancellationToken token = default)
    {
        var response = await InvokeAsync(CaptureService, RecordingFeature, RecordingOptions(codec, maskPolicy, wakeDisplay),
            token, "startscreenrecording").ConfigureAwait(false);
        return (response as Map)?.GetValueOrDefault("recordingID") is Guid id && id != Guid.Empty
            ? id : throw new InvalidDataException("Missing screen recording identifier.");
    }

    private static Map RecordingId(Guid id) => id != Guid.Empty ? new() { ["recordingID"] = id } : throw new ArgumentException("Empty recording identifier.");
    public Task CancelScreenRecordingAsync(Guid id, CancellationToken token = default) =>
        InvokeAsync(CaptureService, RecordingFeature, RecordingId(id), token, "cancelscreenrecording");

    /// <summary>Stop the device encoder and stream the MP4 to a caller-owned writable stream.</summary>
    public async Task<ScreenRecording> StopScreenRecordingAsync(Guid id, Stream destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Expected a writable stream.", nameof(destination));
        var request = Request(RecordingFeature, RecordingId(id), "stopscreenrecording");
        rsd.RequireFeature(Service(CaptureService), Feature(RecordingFeature));
        await using var channel = await rsd.OpenMessageServiceAsync(Service(CaptureService), token).ConfigureAwait(false);
        await channel.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        var response = await channel.ReadServiceMessageAsync(token).ConfigureAwait(false);
        if (response.GetValueOrDefault("CoreDevice.output") is not Map output) throw ResponseError(response);
        if (output.GetValueOrDefault("fileTransfer") is not Map transfer || output.GetValueOrDefault("codec") is not string codec)
            throw new InvalidDataException("Missing recording transfer information.");
        long size = transfer.GetValueOrDefault("expectedLength") switch
        {
            long n when n > 0 => n, ulong n when n is > 0 and <= long.MaxValue => (long)n,
            _ => throw new InvalidDataException("Invalid recording length.")
        };
        await channel.ReceiveFileAsync(destination, size, token: token).ConfigureAwait(false);
        return new(codec, output.GetValueOrDefault("duration"), size);
    }
}
