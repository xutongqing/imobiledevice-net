namespace iMobileDevice.Tools;

using System.Diagnostics;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;

internal static class DfuGuide
{
    private enum Buttons { RecentIphone = 1, Iphone7, Home, Ipad }
    private enum WaitFor { Time, Disconnect, Dfu }
    private sealed record Step(string Message, int Seconds, WaitFor Until = WaitFor.Time, bool Restart = false);

    internal static async Task RunAsync(UsbmuxdClient mux, LockdownClient? lockdown, string? udid, ulong ecid, bool manual, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) throw new InvalidOperationException("The DFU guide requires an interactive terminal.");
        string? model = null;
        if (lockdown != null)
        {
            model = await lockdown.GetStringValueAsync("ProductType", cancellationToken: token);
            ecid = (await lockdown.GetValueAsync(key: "UniqueChipID", cancellationToken: token))?.AsUInt64()
                ?? throw new IOException("Cannot identify this device after it leaves normal mode.");
        }
        async Task<bool> InDfu()
        {
            if (OperatingSystem.IsMacOS() && ecid != 0)
                return (await MacRecovery.ListAsync(token)).Any(d => d.Ecid == ecid && d.Product is 0x1881 or 0x1222 or 0x1227 or 0xf014);
            using var recovery = RecoveryDevice.TryOpen(ecid);
            return recovery?.IsDfuMode == true;
        }
        // Ensure the host can observe the target before starting a restart or countdown.
        if (await InDfu()) return;
        Buttons buttons;
        if (model?.StartsWith("iPhone", StringComparison.Ordinal) == true && int.TryParse(model[6..].Split(',')[0], out var major))
            buttons = major >= 10 ? Buttons.RecentIphone : major == 9 ? Buttons.Iphone7 : Buttons.Home;
        else
        {
            if (model != null && !model.StartsWith("iPad") && !model.StartsWith("iPod")) throw new NotSupportedException($"The DFU guide does not recognize {model}.");
            Console.Error.Write("Button layout (1: iPhone 8 or later, 2: iPhone 7, 3: older iPhone/iPad with Home, 4: iPad without Home): ");
            if (!int.TryParse(await Console.In.ReadLineAsync().WaitAsync(token), out var choice) || choice is < 1 or > 4)
                throw new ArgumentException("Unknown button layout.");
            buttons = (Buttons)choice;
        }
        bool assisted = buttons == Buttons.RecentIphone && !manual && lockdown != null;
        while (true)
        {
            Console.Error.Write("Keep the USB cable connected. Press Enter when ready for the DFU button sequence. ");
            if (await Console.In.ReadLineAsync().WaitAsync(token) == null) throw new EndOfStreamException();
            for (int i = 3; i > 0; i--) { Console.Error.WriteLine(i); await Task.Delay(1000, token); }
            foreach (var step in Sequence(buttons, assisted))
            {
                Console.Error.WriteLine($"{step.Message} ({step.Seconds}s)");
                var timer = Stopwatch.StartNew();
                bool disconnected = false;
                while (timer.Elapsed < TimeSpan.FromSeconds(step.Seconds))
                {
                    if (await InDfu()) { Console.Error.WriteLine("DFU detected. Release the buttons."); return; }
                    if (step.Until == WaitFor.Disconnect && udid != null &&
                        await mux.SelectDeviceAsync(udid, UsbmuxdConnectionType.Usb, token) == null) { disconnected = true; break; }
                    await Task.Delay(300, token);
                }
                if (step.Restart)
                {
                    await using (var diagnostics = await DiagnosticsRelayClient.ConnectAsync(lockdown!, token))
                        await diagnostics.RestartAsync(cancellationToken: token);
                    await lockdown!.DisposeAsync();
                    lockdown = null;
                }
                // Do not ask an operator to hold SIDE and VOLUME DOWN together on a still-running modern phone.
                if (buttons == Buttons.RecentIphone && udid != null && step.Until == WaitFor.Disconnect && !disconnected) break;
            }
            Console.Error.Write("DFU was not detected. Try the manual button sequence again? [Y/n] ");
            string? retry = await Console.In.ReadLineAsync().WaitAsync(token);
            if (retry == null || retry.StartsWith("n", StringComparison.OrdinalIgnoreCase)) throw new IOException("DFU mode was not detected.");
            assisted = false;
        }
    }

    private static Step[] Sequence(Buttons model, bool assisted)
    {
        if (assisted) return [
            new("Hold only VOLUME DOWN. The computer will restart the iPhone", 3, Restart: true),
            new("Keep holding VOLUME DOWN while the iPhone restarts", 30, WaitFor.Disconnect),
            new("Keep holding VOLUME DOWN and also hold SIDE", 5),
            new("Release SIDE and keep holding VOLUME DOWN", 13, WaitFor.Dfu)];
        if (model is Buttons.Home or Buttons.Iphone7)
        {
            string button = model == Buttons.Home ? "HOME" : "VOLUME DOWN";
            return [new($"Hold {button} and SIDE/TOP until the screen goes black", 8, WaitFor.Disconnect), new("Keep holding both", 2),
                new($"Release SIDE/TOP and keep holding {button}", 13, WaitFor.Dfu)];
        }
        string power = model == Buttons.Ipad ? "TOP" : "SIDE";
        string start = model == Buttons.Ipad ? "Quickly press and release the volume button nearest TOP, then the other volume button" :
            "Quickly press and release VOLUME UP, then VOLUME DOWN";
        return [new($"{start}, then hold {power} until the screen goes black", 15, WaitFor.Disconnect),
            new($"Keep holding {power} and also hold VOLUME DOWN", 5), new($"Release {power} and keep holding VOLUME DOWN", 13, WaitFor.Dfu)];
    }
}
