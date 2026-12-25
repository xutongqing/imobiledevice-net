namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;

/// <summary>Local, view-only USB display on macOS, independent of CoreDevice's video transport.</summary>
internal sealed class MacUsbDisplay(DirectoryInfo folder, string executable, string udid) : IDisposable
{
    internal static async Task<MacUsbDisplay> PrepareAsync(string? udid, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        var folder = Directory.CreateTempSubdirectory("imobile-display-");
        try
        {
            string source = Path.Combine(folder.FullName, "UsbDisplay.m"), tool = Path.Combine(folder.FullName, "display");
            await using (var output = File.Create(source))
            await using (var code = typeof(MacUsbDisplay).Assembly.GetManifestResourceStream("UsbDisplay.m")!)
                await code.CopyToAsync(output, token).ConfigureAwait(false);
            var build = new ProcessStartInfo("/usr/bin/xcrun") { UseShellExecute = false };
            foreach (var arg in new[] { "clang", "-O2", "-fobjc-arc", "-fblocks", "-Wno-deprecated-declarations" })
                build.ArgumentList.Add(arg);
            foreach (var framework in new[] { "AVFoundation", "Foundation", "CoreMedia", "CoreMediaIO", "CoreVideo", "CoreGraphics", "CoreImage", "ImageIO" })
            {
                build.ArgumentList.Add("-framework");
                build.ArgumentList.Add(framework);
            }
            build.ArgumentList.Add(source);
            build.ArgumentList.Add("-o");
            build.ArgumentList.Add(tool);
            using var process = Process.Start(build) ?? throw new IOException("Cannot start Xcode Command Line Tools.");
            try
            {
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                if (process.ExitCode != 0) throw new IOException("Failed to build the USB display helper. Check Xcode Command Line Tools.");
            }
            finally { await StopAsync(process).ConfigureAwait(false); }
            return new(folder, tool, udid);
        }
        catch { folder.Delete(true); throw; }
    }

    internal static UsbmuxdDeviceInfo SelectUsb(IReadOnlyList<UsbmuxdDeviceInfo> devices, string udid)
    {
        var usb = devices.Where(d => d.ConnectionType == UsbmuxdConnectionType.Usb).ToArray();
        if (usb.Length != 1 || !string.Equals(UsbmuxdClient.NormalizeUdid(usb[0].SerialNumber),
            UsbmuxdClient.NormalizeUdid(udid), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Connect only the selected iPhone by USB for local mirroring.");
        return usb[0];
    }

    internal async Task StreamAsync(Func<byte[], Task> publish, int fps, CancellationToken token)
    {
        // Immediately after releasing a capture session, AVFoundation may cache an empty
        // device list. Only retry discovery before any frames and recheck USB identity.
        for (int attempt = 1; ; attempt++)
        {
            int result = await CaptureAsync(publish, fps, token).ConfigureAwait(false);
            if (result == 0) return;
            if (result != 7)
                throw new IOException($"USB display stopped ({result}). Unlock the phone and check the USB connection and capture permissions.");
            if (attempt == 2)
                throw new IOException("macOS did not list the iPhone screen. Keep the phone unlocked, wait 10 seconds and reload the page.");
            await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
    }

    private async Task<int> CaptureAsync(Func<byte[], Task> publish, int fps, CancellationToken token)
    {
        // AVFoundation exposes its own screen UUID. Bind the one USB phone by its verified
        // Lockdown identity and require exactly one matching iOS screen on every connection.
        var mux = new UsbmuxdClient();
        var device = SelectUsb(await mux.ListDevicesAsync(token).ConfigureAwait(false), udid);
        await using var phone = await LockdownClient.ConnectWithRetryAsync(device.SerialNumber, mux, cancellationToken: token).ConfigureAwait(false);
        var actual = await phone.GetStringValueAsync("UniqueDeviceID", cancellationToken: token).ConfigureAwait(false);
        if (!phone.IsSslEnabled || !string.Equals(UsbmuxdClient.NormalizeUdid(actual), UsbmuxdClient.NormalizeUdid(udid),
            StringComparison.OrdinalIgnoreCase)) throw new IOException("The paired USB device changed.");
        var name = await phone.GetDeviceNameAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(name)) throw new IOException("The phone did not report its display name.");

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot start the USB display helper.");
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(prefix, bytes.Length);
            await process.StandardInput.BaseStream.WriteAsync(prefix, token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.WriteAsync(bytes, token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(token).ConfigureAwait(false);
            var stdout = process.StandardOutput.BaseStream;
            long last = 0;
            while (true)
            {
                int read = await stdout.ReadAtLeastAsync(prefix, 4, false, token).ConfigureAwait(false);
                if (read == 0) break;
                if (read != 4) throw new EndOfStreamException("Incomplete JPEG length.");
                int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
                if (length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid JPEG size.");
                byte[] frame = new byte[length];
                await stdout.ReadExactlyAsync(frame, token).ConfigureAwait(false);
                if (fps < 30 && last != 0 && Stopwatch.GetElapsedTime(last).TotalSeconds < 1d / fps) continue;
                last = Stopwatch.GetTimestamp();
                await publish(frame).ConfigureAwait(false);
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return process.ExitCode;
        }
        finally { await StopAsync(process).ConfigureAwait(false); }
    }

    private static async Task StopAsync(Process process)
    {
        if (process.HasExited) return;
        if (process.StartInfo.RedirectStandardInput)
        {
            // Let AVFoundation release the capture session before another viewer connects.
            process.StandardInput.Close();
            process.StandardOutput.Close();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException) { }
        }
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        await process.WaitForExitAsync().ConfigureAwait(false);
    }

    public void Dispose() => folder.Delete(true);
}
