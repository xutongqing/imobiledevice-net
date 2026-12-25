namespace iMobileDevice.Managed.RemoteXpc;

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

/// <summary>Stop or dispose to finalize a silent H.264 MP4. Completion reports encoder and device failures.</summary>
public sealed class MirrorRecording : IAsyncDisposable
{
    private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion { get; }
    public string FilePath { get; }

    internal MirrorRecording(ScreenMirror mirror, MirrorFrame first, string path, int rate, string ffmpeg, TimeSpan? duration)
    {
        FilePath = Path.GetFullPath(path);
        if (!Path.GetExtension(FilePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Recording requires an .mp4 output file.", nameof(path));
        if (rate is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(rate));
        if (duration.HasValue && (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(2)))
            throw new ArgumentOutOfRangeException(nameof(duration));
        long limit = duration.HasValue
            ? Math.Max(1, (long)Math.Round(duration.Value.TotalSeconds * rate, MidpointRounding.AwayFromZero))
            : long.MaxValue;
        Completion = RunAsync(mirror, first, rate, ffmpeg, limit);
    }

    internal async Task WaitReadyAsync(CancellationToken token)
    {
        var task = await Task.WhenAny(ready.Task, Completion).WaitAsync(token).ConfigureAwait(false);
        await task.ConfigureAwait(false);
    }

    public Task StopAsync()
    {
        stop.TrySetResult();
        return Completion;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task RunAsync(ScreenMirror mirror, MirrorFrame first, int rate, string ffmpeg, long limit)
    {
        int width = (first.Width + 1) & ~1, height = (first.Height + 1) & ~1;
        string scale = $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1";
        await MirrorFiles.SaveAsync(FilePath, output => MirrorFiles.EncodeAsync(output, ffmpeg, first, rate,
            ["-vf", scale, "-c:v", "libx264", "-preset", "veryfast", "-bf", "0", "-pix_fmt", "yuv420p",
                "-g", (rate * 2).ToString(CultureInfo.InvariantCulture), "-movflags", "+frag_keyframe+empty_moov+default_base_moof",
                "-f", "mp4"], async input =>
            {
                var frame = first;
                var watch = Stopwatch.StartNew();
                long count = 0;
                // Sample the most recent frame on a monotonic clock. A static or slow display must
                // not speed up playback. Stop between complete frames, never halfway through a PNG.
                while (true)
                {
                    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                        await input.WriteAsync(frame.Data, deadline.Token).ConfigureAwait(false);
                    ready.TrySetResult();
                    TimeSpan due = TimeSpan.FromSeconds(++count / (double)rate) - watch.Elapsed;
                    if (due < TimeSpan.FromSeconds(-3)) throw new IOException("Encoder cannot keep up. Lower the recording frame rate.");
                    if (due > TimeSpan.Zero)
                        await Task.WhenAny(stop.Task, mirror.Completion, Task.Delay(due)).ConfigureAwait(false);
                    if (mirror.Completion.IsCompleted)
                    {
                        await mirror.Completion.ConfigureAwait(false);
                        break;
                    }
                    if (stop.Task.IsCompleted || count >= limit) break;
                    frame = mirror.LatestFrame ?? throw new EndOfStreamException("Screen capture has ended.");
                }
            }, CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
    }
}

internal static class MirrorFiles
{
    internal static async Task SaveAsync(string path, Func<Stream, Task> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (File.Exists(path)) throw new IOException("The output file already exists.");
        string temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
            Share = FileShare.None, Options = FileOptions.Asynchronous, BufferSize = 65536 };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        bool created = false;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                created = true;
                await write(stream).ConfigureAwait(false);
                if (stream.Position == 0) throw new InvalidDataException("No media received.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }

    internal static async Task EncodeAsync(Stream output, string ffmpeg, MirrorFrame first, int rate,
        string[] arguments, Func<Stream, Task> feed, CancellationToken token)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (string arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "image2pipe",
            "-framerate", rate.ToString(CultureInfo.InvariantCulture), "-vcodec", first.ContentType == "image/png" ? "png" : "mjpeg",
            "-i", "pipe:0", "-an" }.Concat(arguments).Append("pipe:1"))
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception e) { throw new IOException("FFmpeg is required. Install it on PATH or specify the FFmpeg executable.", e); }
        void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        using var cancel = token.Register(Kill);
        async Task DrainAsync()
        {
            try { await process.StandardOutput.BaseStream.CopyToAsync(output, token).ConfigureAwait(false); }
            catch { Kill(); throw; }
        }
        var drain = DrainAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await feed(process.StandardInput.BaseStream).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(45), token).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException($"FFmpeg failed ({process.ExitCode}): {(await error.ConfigureAwait(false)).Trim()}");
        }
        catch
        {
            Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await drain.ConfigureAwait(false);
            throw;
        }
        finally { await error.ConfigureAwait(false); }
    }
}
