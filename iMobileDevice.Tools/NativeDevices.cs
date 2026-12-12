namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

internal static class NativeDevices
{
    private sealed record Peer(string udid, string? name, string? model, string? kvs);
    private static bool Matches(string? a, string? b) => a != null && b != null &&
        string.Equals(UsbmuxdClient.NormalizeUdid(a), UsbmuxdClient.NormalizeUdid(b), StringComparison.OrdinalIgnoreCase);

    private static async Task<string> ReadAsync(string program, CancellationToken token, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"Cannot start {program}.");
        try
        {
            string text = await process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new IOException($"{program} exited with {process.ExitCode}.");
            return text;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    internal static IEnumerable<string> Neighbors(string table, string link)
    {
        foreach (string line in table.Split('\n'))
        {
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[2] != link || fields[3] == "permanent" || fields[1] == "(incomplete)") continue;
            if (fields[0].EndsWith("%" + link, StringComparison.Ordinal) && IPAddress.TryParse(fields[0].Split('%')[0], out var ip) &&
                ip.IsIPv6LinkLocal) yield return fields[0];
        }
    }

    internal static async Task<List<RsdDevice>> UsbAsync(TimeSpan timeout, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Native discovery requires macOS.");
        var result = new List<RsdDevice>();
        string list = await ReadAsync("/usr/libexec/remotectl", token, "list");
        string neighbors = await ReadAsync("/usr/sbin/ndp", token, "-an");
        foreach (Match entry in Regex.Matches(list, @"\b(ncm-\d+)\b"))
        {
            var info = await ReadAsync("/usr/libexec/remotectl", token, "show", entry.Value);
            var iface = Regex.Match(info, @"InterfaceName\s*=>\s*(\w+)").Groups[1].Value;
            var id = Regex.Match(info, @"UniqueDeviceID\s*=>\s*([a-fA-F0-9-]+)").Groups[1].Value;
            if (iface == "" || id == "") continue;
            var candidates = Neighbors(neighbors, iface).Distinct().ToArray();
            foreach (string address in candidates)
            {
                var device = await ProbeAsync(address, 58783, id, timeout, token);
                if (device != null) result.Add(device);
                else if (candidates.Length == 1 && info.Contains("State: connected", StringComparison.Ordinal))
                {
                    // macOS remoted can hold the exclusive connection. Its own peer properties are authoritative.
                    string Property(string key) => Regex.Match(info, key + @"\s*=>\s*(\S+)").Groups[1].Value;
                    result.Add(new(address, 58783, id, Property("ProductType"), Property("OSVersion")));
                }
            }
        }
        return result;
    }

    private static async Task<RsdDevice?> ProbeAsync(string address, ushort port, string udid, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(address, port, deadline.Token);
            if (Matches(rsd.UniqueDeviceId, udid)) return new(address, port, rsd.UniqueDeviceId!, rsd.ProductType, rsd.OsVersion);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or System.Threading.Channels.ChannelClosedException) { }
        return null;
    }

    internal static IEnumerable<ushort> Ports(string sample, IPAddress expected)
    {
        foreach (Match match in Regex.Matches(sample, @"tcp6\s+\S+?<->([a-fA-F0-9:]+)(?:%\w+)?\.(\d+)\b"))
            if (IPAddress.TryParse(match.Groups[1].Value, out var ip) && expected.Equals(ip) &&
                ushort.TryParse(match.Groups[2].Value, out var port) && port > 0) yield return port;
    }

    public static async Task RunAsync(Arguments args, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("--native requires macOS.");
        if (args.Has("--rsd") || args.Has("--no-native") || args.Has("--protocol") || args.Has("--quic-peer-sha256") || args.Has("--connection-type"))
            throw new ArgumentException("--native selects the Apple transport and cannot be combined with other transport options.");
        bool tunnel = args.Command == "remote start-tunnel";
        string? udid = args.Value("--udid");
        var temp = Directory.CreateTempSubdirectory("imobile-pair-");
        try
        {
            string source = Path.Combine(temp.FullName, "pair.m"), tool = Path.Combine(temp.FullName, "pair");
            await using (var file = File.Create(source))
            await using (var code = typeof(NativeDevices).Assembly.GetManifestResourceStream("NativePairing.m")!)
                await code.CopyToAsync(file, token);
            await ReadAsync("/usr/bin/xcrun", token, "clang", "-fobjc-arc", "-fblocks", "-framework", "Foundation", source, "-o", tool);
            double seconds = double.Parse(args.Value("--timeout") ?? "3", CultureInfo.InvariantCulture);
            if (!(seconds > 0 && seconds <= 600)) throw new ArgumentOutOfRangeException("--timeout");
            var info = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
            info.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
            if (tunnel) info.ArgumentList.Add("hold");
            using var process = Process.Start(info) ?? throw new IOException("Cannot start native discovery.");
            try
            {
                var data = await process.StandardOutput.ReadLineAsync(token) ?? throw new IOException("Native discovery closed.");
                var peers = (JsonSerializer.Deserialize<Peer[]>(data) ?? []).Where(p => udid == null || Matches(p.udid, udid)).ToArray();
                if (args.Command == "remote browse") { Program.Json(peers.Select(p => new { p.udid, p.model, p.name })); return; }
                if (peers.Length != 1) throw new IOException("Select exactly one connected device with --udid.");
                var peer = peers[0];
                if (!tunnel) { DeviceCommands.Print(RemoteServiceDiscoveryClient.DecodeAuxiliaryMetadata(peer.kvs)); return; }
                await process.StandardInput.WriteLineAsync(peer.udid);
                var response = await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), token);
                if (response == null) throw new IOException("Apple could not open a tunnel to the selected paired device.");
                using var json = JsonDocument.Parse(response);
                string host = json.RootElement.GetProperty("address").GetString()!;
                if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) throw new IOException("Invalid tunnel endpoint.");
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    string rows = await ReadAsync("/usr/bin/nettop", token, "-p", "remoted", "-n", "-x", "-L", "1", "-m", "tcp", "-J", "interface,state");
                    foreach (ushort port in Ports(rows, ip).Distinct())
                    {
                        if (await ProbeAsync(host, port, peer.udid, TimeSpan.FromSeconds(2), token) == null) continue;
                        Console.WriteLine(args.Has("--script-mode") ? $"{host} {port}" : $"--rsd {host} {port}");
                        await process.WaitForExitAsync(token);
                        throw new IOException("Apple tunnel ended.");
                    }
                    await Task.Delay(500, token);
                }
                throw new IOException("No RSD endpoint confirmed the paired device's UDID.");
            }
            finally
            {
                process.StandardInput.Close();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { if (!process.HasExited) process.Kill(); }
            }
        }
        finally { temp.Delete(true); }
    }
}
