namespace iMobileDevice.Tools;

using System.Globalization;
using iMobileDevice.Managed.RemoteXpc;

internal static class HidCommands
{
    internal delegate Task Gesture(UniversalHidSession session, CancellationToken token);

    internal static async Task RunAsync(Arguments args, CoreDeviceClient device, CancellationToken token)
    {
        string op = args.Command.Split(' ')[^1];
        ulong? touch = args.Value("--touch-service-id") is string id ? DeviceCommands.Unsigned(id) : null;
        ulong pointer = DeviceCommands.Unsigned(args.Value("--gesture-service-id") ?? args.Value("--service-id") ?? "1281");
        Gesture[] actions;
        if (op == "session")
        {
            string text = args.Value("--script") is string path && path != "-" ? await File.ReadAllTextAsync(path, token) : await Console.In.ReadToEndAsync(token);
            actions = ParseScript(text);
        }
        else if (op is "type" or "key")
        {
            var hold = Duration(args.Value("--char-delay") ?? "0.04");
            var gap = Duration(args.Value("--inter-delay") ?? "0.02");
            var count = args.Number("--count", 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
            var keys = op == "type" ? args[0].Select(c => Key(c.ToString())).ToArray() : [Key(args[0])];
            actions = [async (session, ct) => {
                for (int i = 0; i < count; i++)
                    foreach (var key in keys)
                    {
                        await session.PressKeyAsync(key.Usage, key.Shift, hold, ct);
                        await Task.Delay(gap, ct);
                    }
            }];
        }
        else actions = [ParseGesture(op, args.Positionals, args.Value("--steps"), args.Value("--duration") ?? args.Value("--hold"))];
        if (actions.Length == 0) return;

        // UIKit accepts these events only while the associated media stream is running.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var media = DrainAsync();
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            await Task.Delay(500, lifetime.Token);
            await using var session = await device.Hid.OpenSessionAsync(touch, pointer, lifetime.Token);
            foreach (var action in actions) await action(session, lifetime.Token);
        }
        finally
        {
            lifetime.Cancel();
            try { await media; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        async Task DrainAsync()
        {
            try
            {
                await foreach (var packet in device.WatchDisplayPacketsAsync(token: lifetime.Token))
                    if (!packet.IsEmpty) ready.TrySetResult();
                lifetime.Token.ThrowIfCancellationRequested();
                throw new EndOfStreamException("The HID display session ended.");
            }
            finally
            {
                lifetime.Cancel();
                ready.TrySetCanceled();
            }
        }
    }

    internal static Gesture[] ParseScript(string text)
    {
        var actions = new List<Gesture>();
        int line = 0;
        using var input = new StringReader(text);
        while (input.ReadLine() is string raw)
        {
            line++;
            var parts = raw.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            try
            {
                actions.Add(parts[0] switch
                {
                    "sleep" when parts.Length == 2 => Wait(Duration(parts[1])),
                    "move" or "tap" when parts.Length == 3 => ParseGesture(parts[0], parts[1..], null, null),
                    "drag" or "swipe" when parts.Length is >= 5 and <= 7 =>
                        ParseGesture(parts[0], parts[1..5], parts.ElementAtOrDefault(5), parts.ElementAtOrDefault(6)),
                    _ => throw new ArgumentException("Unknown gesture or incorrect argument count.")
                });
            }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
            { throw new ArgumentException($"Line {line} in gesture script: {e.Message}", e); }
        }
        return actions.ToArray();
        static Gesture Wait(TimeSpan time) => (_, ct) => Task.Delay(time, ct);
    }

    private static TimeSpan Duration(string text)
    {
        var seconds = double.Parse(text, CultureInfo.InvariantCulture);
        if (!double.IsFinite(seconds) || seconds < 0 || seconds * 1000 > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(text), "Expected a nonnegative duration in seconds.");
        return TimeSpan.FromSeconds(seconds);
    }

    internal static Gesture ParseGesture(string name, IReadOnlyList<string> coordinates, string? steps, string? seconds)
    {
        bool tap = name is "tap" or "multi-tap";
        int stride = tap || name == "move" ? 2 : 4;
        int fingers = coordinates.Count / stride;
        if (coordinates.Count % stride != 0 || fingers is < 1 or > 5)
            throw new ArgumentException($"Expected {stride} coordinates per finger, for one to five fingers.");
        var p = coordinates.Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        bool pointer = name is "move" or "swipe";
        if (!pointer && p.Any(n => n is < 0 or > 65535)) throw new ArgumentOutOfRangeException(nameof(coordinates));
        if (name == "move") return (s, ct) => s.MoveAsync(p[0], p[1], ct);
        int n = steps == null ? 30 : int.Parse(steps, CultureInfo.InvariantCulture);
        if (n is < 1 or > 100000) throw new ArgumentOutOfRangeException(nameof(steps));
        var duration = Duration(seconds ?? (tap ? "0.05" : pointer ? "0.3" : "0.6"));
        int At(int index, int step) => tap ? p[index] : (int)Math.Round(p[index] + ((double)p[index + 2] - p[index]) * step / n);
        return async (session, token) =>
        {
            try
            {
                var contacts = new TouchPoint[fingers];
                for (int frame = 0; frame <= n; frame++)
                {
                    token.ThrowIfCancellationRequested();
                    if (pointer) await session.MoveAsync(At(0, frame), At(1, frame), token);
                    else
                    {
                        for (int i = 0; i < fingers; i++)
                            contacts[i] = new((ushort)At(i * stride, frame), (ushort)At(i * stride + 1, frame));
                        await session.TouchAsync(contacts, true, token);
                    }
                    if (tap) { await Task.Delay(duration, token); break; }
                    if (frame < n) await Task.Delay(duration / n, token);
                }
            }
            finally { if (!pointer) await session.ReleaseAsync(); }
        };
    }

    // US keyboard layout. Each character is validated before the first report is sent.
    internal static (byte Usage, bool Shift) Key(string key)
    {
        if (key.Length == 1)
        {
            char c = key[0];
            if (char.IsAsciiLetter(c)) return ((byte)(char.ToLowerInvariant(c) - 'a' + 4), char.IsAsciiLetterUpper(c));
            const string plain = "1234567890\n\u001b\b\t -=[]\\\0;'\u0060,./";
            const string upper = "!@#$%^&*()\0\0\0\0\0_+{}|\0:\"~<>?";
            if (c == '\r') return (40, false);
            int code = plain.IndexOf(c);
            if (c != '\0' && code >= 0) return ((byte)(code + 30), false);
            code = upper.IndexOf(c);
            if (c != '\0' && code >= 0) return ((byte)(code + 30), true);
        }
        return (key.ToLowerInvariant() switch
        {
            "backspace" => (byte)42, "enter" or "return" => (byte)40, "escape" or "esc" => (byte)41, "tab" => (byte)43,
            "right" or "arrowright" => (byte)79, "left" or "arrowleft" => (byte)80,
            "down" or "arrowdown" => (byte)81, "up" or "arrowup" => (byte)82, "delete" => (byte)76,
            _ => throw new ArgumentException("Expected printable US ASCII or a supported key name.")
        }, false);
    }
}
