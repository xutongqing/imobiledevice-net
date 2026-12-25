namespace iMobileDevice.Managed.RemoteXpc;

using System.Diagnostics;
using System.Runtime.CompilerServices;

/// <summary>Auto uses AVFoundation on macOS USB, and Instruments on other hosts.</summary>
public enum MirrorBackend { Auto, Native, Instruments }

public enum MirrorTransport { Usb, WiFi }

public sealed record MirrorOptions
{
    public MirrorBackend Backend { get; init; }
    public MirrorTransport Transport { get; init; }
    /// <summary>Upper bound. The phone, frame size and connection can limit the actual rate.</summary>
    public int MaxFramesPerSecond { get; init; } = 30;
}

/// <summary>One live screen capture shared by preview, screenshots and recording.
/// Dispose the session to stop the device requests and release any local helper.</summary>
public sealed partial class ScreenMirror : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private TaskCompletionSource? changed;
    private bool ended;
    private MirrorFrame? latest;
    private Task? disposing;
    private MirrorRecording? recording;

    public MirrorBackend Backend { get; }
    public Task Completion { get; }
    public MirrorFrame? LatestFrame { get { lock (gate) return latest; } }

    /// <summary>Runs on the capture worker. For slow consumers use ReadFramesAsync instead.</summary>
    public event EventHandler<MirrorFrame>? FrameReceived;

    private ScreenMirror(ScreenCaptureSource capture, MirrorBackend backend)
    {
        Backend = backend;
        Completion = Task.Run(() => RunAsync(capture));
    }

    /// <summary>Start capture from the selected, paired phone over the requested transport. The token controls startup through the first frame.</summary>
    public static Task<ScreenMirror> StartAsync(string udid, MirrorOptions? options = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        options ??= new();
        var (backend, capture) = ScreenCaptureSources.Select(udid, options);
        return StartAsync(capture, backend, token);
    }

    /// <summary>Use an existing RSD connection. The caller must keep that connection open.</summary>
    public static Task<ScreenMirror> StartAsync(RemoteServiceDiscoveryClient rsd, int maxFramesPerSecond = 10,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(rsd);
        return StartAsync(ScreenCaptureSources.Instruments(rsd, maxFramesPerSecond), MirrorBackend.Instruments, token);
    }

    internal static async Task<ScreenMirror> StartAsync(ScreenCaptureSource capture, MirrorBackend backend, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mirror = new ScreenMirror(capture, backend);
        try
        {
            await mirror.NextAsync(0, token).ConfigureAwait(false);
            return mirror;
        }
        catch { await mirror.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task RunAsync(ScreenCaptureSource source)
    {
        long start = Stopwatch.GetTimestamp(), sequence = 0;
        try
        {
            await source(bytes =>
            {
                stop.Token.ThrowIfCancellationRequested();
                var frame = new MirrorFrame(bytes, ++sequence, Stopwatch.GetElapsedTime(start));
                lock (gate)
                {
                    latest = frame;
                    changed?.TrySetResult();
                    changed = null;
                }
                FrameReceived?.Invoke(this, frame);
                return Task.CompletedTask;
            }, stop.Token).ConfigureAwait(false);
            if (!stop.IsCancellationRequested) throw new EndOfStreamException("The device stopped sending screen frames.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                ended = true;
                changed?.TrySetResult();
                changed = null;
            }
        }
    }

    private async Task<MirrorFrame?> NextAsync(long sequence, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task signal;
            lock (gate)
            {
                if (latest?.Sequence > sequence) return latest;
                if (ended) break;
                signal = (changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await signal.WaitAsync(token).ConfigureAwait(false);
        }
        await Completion.ConfigureAwait(false);
        return null;
    }

    /// <summary>Each consumer sees the latest available frame. Slow consumers skip stale frames without blocking capture.</summary>
    public async IAsyncEnumerable<MirrorFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        long sequence = 0;
        while (await NextAsync(sequence, token).ConfigureAwait(false) is { } frame)
        {
            sequence = frame.Sequence;
            yield return frame;
        }
    }

    /// <summary>Save a PNG or JPEG without overwriting a file. FFmpeg is only used for format conversion.</summary>
    public Task ScreenshotAsync(string path, CancellationToken token = default, string ffmpeg = "ffmpeg")
    {
        var frame = Current();
        string type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => throw new ArgumentException("Choose a .png, .jpg or .jpeg output path.", nameof(path))
        };
        return MirrorFiles.SaveAsync(path, output => type == frame.ContentType
            ? output.WriteAsync(frame.Data, token).AsTask()
            : MirrorFiles.EncodeAsync(output, ffmpeg, frame, 1,
                ["-frames:v", "1", "-vcodec", type == "image/png" ? "png" : "mjpeg", "-f", "image2pipe"],
                input => input.WriteAsync(frame.Data, token).AsTask(), token), token);
    }

    private MirrorFrame Current()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposing != null, this);
            if (ended || latest == null) throw new EndOfStreamException("The screen is no longer connected.");
            return latest;
        }
    }

    /// <summary>Begin an MP4 recording on the host. The token controls startup. Stop or dispose the handle to finalize it.</summary>
    public async Task<MirrorRecording> StartRecordingAsync(string path, int? framesPerSecond = null,
        string ffmpeg = "ffmpeg", CancellationToken token = default, TimeSpan? duration = null)
    {
        token.ThrowIfCancellationRequested();
        MirrorRecording active;
        lock (gate)
        {
            if (recording is { Completion.IsCompleted: false }) throw new InvalidOperationException("Already recording.");
            int rate = framesPerSecond ?? (Backend == MirrorBackend.Native ? 30 : 10);
            active = recording = new MirrorRecording(this, Current(), path, rate, ffmpeg, duration);
        }
        try { await active.WaitReadyAsync(token).ConfigureAwait(false); }
        catch
        {
            await active.StopAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (gate) if (recording == active) recording = null;
            throw;
        }
        return active;
    }

    public Task StopRecordingAsync()
    {
        lock (gate) return recording?.StopAsync() ?? Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new ValueTask(disposing ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        var finishing = recording?.StopAsync();
        await stop.CancelAsync().ConfigureAwait(false);
        try { await Completion.ConfigureAwait(false); }
        catch when (Completion.IsFaulted) { /* Completion and frame readers report the original failure. */ }
        finally
        {
            lock (gate) { latest = null; FrameReceived = null; }
            stop.Dispose();
            if (finishing != null) await finishing.ConfigureAwait(false);
        }
    }
}
