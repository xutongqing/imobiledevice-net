namespace iMobileDevice.Managed.RemoteXpc;

using System.Diagnostics;
using System.Text;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;

// The caller owns the selected transport. Each viewer gets its own long-lived DTX
// screenshot channel, with a bounded read-ahead and no unbounded frame queue.
internal delegate Task ScreenCaptureSource(Func<byte[], Task> publish, CancellationToken token);

internal static class ScreenCaptureSources
{
    internal static async Task<LockdownClient> ConnectUsbAsync(string udid, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        var client = await LockdownClient.ConnectWithRetryAsync(udid, connectionType: UsbmuxdConnectionType.Usb,
            options: new LockdownRetryOptions { MaxAttempts = 6 }, cancellationToken: token).ConfigureAwait(false);
        try
        {
            await VerifyAsync(client, udid, UsbmuxdConnectionType.Usb, token).ConfigureAwait(false);
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task<LockdownClient> ConnectWirelessAsync(string udid, CancellationToken token)
    {
        var mux = new UsbmuxdClient();
        UsbmuxdDeviceInfo? route = null;
        try { route = await mux.SelectDeviceAsync(udid, UsbmuxdConnectionType.Network, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or UsbmuxdException) { }
        // Even when the same phone is attached by cable, never select its USB route.
        var client = route != null
            ? await LockdownClient.ConnectWithRetryAsync(udid, mux, UsbmuxdConnectionType.Network, cancellationToken: token).ConfigureAwait(false)
            : await new BonjourClient().ConnectMobdev2Async(udid, timeout: TimeSpan.FromSeconds(4), cancellationToken: token).ConfigureAwait(false);
        try
        {
            await VerifyAsync(client, udid, UsbmuxdConnectionType.Network, token).ConfigureAwait(false);
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal static async Task VerifyAsync(LockdownClient client, string udid, UsbmuxdConnectionType route, CancellationToken token)
    {
        if (!client.IsSslEnabled || client.Device.ConnectionType != route ||
            !string.Equals(UsbmuxdClient.NormalizeUdid(udid), UsbmuxdClient.NormalizeUdid(
                await client.GetStringValueAsync("UniqueDeviceID", cancellationToken: token).ConfigureAwait(false)),
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("The paired phone did not confirm the selected identity and transport.");
    }

    internal static (MirrorBackend Backend, ScreenCaptureSource Source) Select(string udid, MirrorOptions options)
    {
        ValidateFps(options.MaxFramesPerSecond);
        if (!Enum.IsDefined(options.Transport)) throw new ArgumentOutOfRangeException(nameof(options.Transport));
        bool wifi = options.Transport == MirrorTransport.WiFi;
        var backend = options.Backend == MirrorBackend.Auto
            ? !wifi && OperatingSystem.IsMacOS() ? MirrorBackend.Native : MirrorBackend.Instruments
            : options.Backend;
        ScreenCaptureSource source = backend switch
        {
            MirrorBackend.Native when !wifi && OperatingSystem.IsMacOS() => async (publish, token) =>
            {
                using var usb = await MacUsbDisplay.PrepareAsync(udid, token).ConfigureAwait(false);
                await usb.StreamAsync(publish, options.MaxFramesPerSecond, token).ConfigureAwait(false);
            },
            MirrorBackend.Native => throw new PlatformNotSupportedException("Native capture requires macOS and USB."),
            MirrorBackend.Instruments => async (publish, token) =>
            {
                await using var phone = wifi
                    ? await ConnectWirelessAsync(udid, token).ConfigureAwait(false)
                    : await ConnectUsbAsync(udid, token).ConfigureAwait(false);
                await using var client = await DvtClient.ConnectInstrumentsAsync(phone, null, true, token).ConfigureAwait(false);
                if (client.SessionRsd?.UniqueDeviceId is { } actual && !string.Equals(
                    UsbmuxdClient.NormalizeUdid(actual), UsbmuxdClient.NormalizeUdid(udid), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The Instruments session belongs to a different device.");
                await CaptureAsync(client, options.MaxFramesPerSecond, publish, token).ConfigureAwait(false);
            },
            _ => throw new ArgumentOutOfRangeException(nameof(options.Backend))
        };
        return (backend, source);
    }

    private static void ValidateFps(int fps)
    {
        if (fps is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(fps), "Use a rate from 1 to 30.");
    }

    internal static ScreenCaptureSource Instruments(RemoteServiceDiscoveryClient rsd, int fps,
        Func<CancellationToken, Task<Tunnel.RsdTunnel>>? reopen = null)
    {
        ValidateFps(fps);
        return async (publish, token) =>
        {
            bool started = false;
            try
            {
                await using var client = await DvtClient.ConnectAsync(rsd, token).ConfigureAwait(false);
                await CaptureAsync(client, fps, frame => { started = true; return publish(frame); }, token).ConfigureAwait(false);
            }
            catch (Exception e) when (reopen != null && !started && !token.IsCancellationRequested &&
                e is IOException or System.Net.Sockets.SocketException or System.Threading.Channels.ChannelClosedException)
            {
                // Native USB capture can reset the previous device tunnel as it releases
                // its interface. Reopen only before the first frame, on the pinned phone.
                await Task.Delay(750, token).ConfigureAwait(false);
                await using var fresh = await reopen(token).ConfigureAwait(false);
                if (!Tunnel.RsdTunnel.Matches(fresh.Rsd.UniqueDeviceId, rsd.UniqueDeviceId!))
                    throw new InvalidDataException("The screen capture target changed.");
                await using var retry = await DvtClient.ConnectAsync(fresh.Rsd, token).ConfigureAwait(false);
                await CaptureAsync(retry, fps, publish, token).ConfigureAwait(false);
            }
        };
    }

    internal static async Task CaptureAsync(DvtClient client, int fps, Func<byte[], Task> publish, CancellationToken token)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        TimeSpan interval = TimeSpan.FromSeconds(1d / fps);
        async Task<byte[]> RequestAsync()
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            try { return await client.TakeScreenshotAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (!end.IsCancellationRequested)
            { throw new TimeoutException("No screenshot received from Instruments in 20 seconds.", ex); }
        }

        // Complete channel negotiation first. Overlap one capture with the preceding
        // large PNG transfer, never more. Each DTX response has a separate identifier.
        long last = Stopwatch.GetTimestamp();
        await publish(await RequestAsync().ConfigureAwait(false)).ConfigureAwait(false);
        Task<byte[]>? pending = null;
        try
        {
            pending = RequestAsync();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var delay = interval - Stopwatch.GetElapsedTime(last);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
                var next = RequestAsync();
                var current = pending;
                pending = next;
                await publish(await current.ConfigureAwait(false)).ConfigureAwait(false);
                last = Stopwatch.GetTimestamp();
            }
        }
        finally
        {
            await end.CancelAsync().ConfigureAwait(false);
            if (pending != null) await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> frame, string type, CancellationToken token)
    {
        byte[] header = Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: {type}\r\nContent-Length: {frame.Length}\r\n\r\n");
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.WriteAsync("\r\n"u8.ToArray(), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}
