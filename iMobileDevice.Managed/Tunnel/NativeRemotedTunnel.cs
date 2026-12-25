namespace iMobileDevice.Managed.Tunnel;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

/// <summary>Opt-in macOS remoted discovery and assertion lifetime. Requires Xcode command line tools.</summary>
public static class NativeRemotedTunnel
{
    public sealed record NativePeer(string Udid, string? Name, string? Model);
    internal sealed record Peer(string udid, string? name, string? model, string? kvs);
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

    private static Task<string> ReadRemotedConnectionsAsync(CancellationToken token) =>
        ReadAsync("/usr/bin/nettop", token, "-p", "remoted", "-n", "-x", "-L", "1", "-m", "tcp", "-J", "interface,state");

    // An NCM peer can be absent from ndp even while remoted holds its RSD socket.
    // Require the established remote endpoint and its scope to match this USB interface.
    internal static IEnumerable<string> ConnectedUsbPeers(string sample, string link)
    {
        foreach (string line in sample.Split('\n'))
        {
            string[] fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length < 3 || fields[1] != link || fields[2] != "Established") continue;
            var match = Regex.Match(fields[0], @"^tcp6\s+\S+?<->([a-fA-F0-9:]+)%(\w+)\.58783$");
            if (match.Success && match.Groups[2].Value == link && IPAddress.TryParse(match.Groups[1].Value, out var ip)
                && ip.IsIPv6LinkLocal) yield return $"{ip}%{link}";
        }
    }

    public static async Task<List<RsdDevice>> DiscoverUsbAsync(TimeSpan timeout, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Native discovery requires macOS.");
        var result = new List<RsdDevice>();
        string list = await ReadAsync("/usr/libexec/remotectl", token, "list");
        string? neighbors = null;
        string? connections = null;
        foreach (Match entry in Regex.Matches(list, @"\b(ncm-\d+)\b"))
        {
            var info = await ReadAsync("/usr/libexec/remotectl", token, "show", entry.Value);
            var iface = Regex.Match(info, @"InterfaceName\s*=>\s*(\w+)").Groups[1].Value;
            var id = Regex.Match(info, @"UniqueDeviceID\s*=>\s*([a-fA-F0-9-]+)").Groups[1].Value;
            if (iface == "" || id == "") continue;
            bool connected = info.Contains("State: connected", StringComparison.Ordinal);
            string Property(string key) => Regex.Match(info, key + @"\s*=>\s*(\S+)").Groups[1].Value;
            RsdDevice FromRemoted(string address) => new(address, 58783, id, Property("ProductType"), Property("OSVersion"));

            if (connected)
            {
                try { connections ??= await ReadRemotedConnectionsAsync(token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { connections = ""; }
                var peers = ConnectedUsbPeers(connections, iface).Distinct().ToArray();
                // Reopening the active remoted socket can interrupt its exclusive RSD session.
                if (peers.Length == 1) result.Add(FromRemoted(peers[0]));
                if (peers.Length != 0) continue;
            }

            neighbors ??= await ReadAsync("/usr/sbin/ndp", token, "-an").ConfigureAwait(false);
            var candidates = Neighbors(neighbors, iface).Distinct().ToArray();
            foreach (string address in candidates)
            {
                // Only use the system's fallback when the endpoint did not answer,
                // never after an identity mismatch.
                var fallback = candidates.Length == 1 && connected ? FromRemoted(address) : null;
                var device = await ProbeAsync(address, 58783, id, timeout, token, fallback);
                if (device != null) result.Add(device);
            }
        }
        return result;
    }

    private static async Task<RsdDevice?> ProbeAsync(string address, ushort port, string udid, TimeSpan timeout, CancellationToken token,
        RsdDevice? unavailable = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(address, port, deadline.Token);
            return Matches(rsd.UniqueDeviceId, udid) ? new(address, port, rsd.UniqueDeviceId!, rsd.ProductType, rsd.OsVersion) : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or System.Threading.Channels.ChannelClosedException) { }
        token.ThrowIfCancellationRequested();
        return unavailable;
    }

    internal static IEnumerable<ushort> Ports(string sample, IPAddress expected)
    {
        foreach (Match match in Regex.Matches(sample, @"tcp6\s+\S+?<->([a-fA-F0-9:]+)(?:%\w+)?\.(\d+)\b"))
            if (IPAddress.TryParse(match.Groups[1].Value, out var ip) && expected.Equals(ip) &&
                ushort.TryParse(match.Groups[2].Value, out var port) && port > 0) yield return port;
    }

    public static async Task<IReadOnlyList<NativePeer>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken token = default)
    {
        await using var helper = await Helper.StartAsync(timeout ?? BonjourClient.DefaultTimeout, false, token).ConfigureAwait(false);
        return helper.Peers.Select(p => new NativePeer(p.udid, p.name, p.model)).ToArray();
    }

    public static async Task<RsdTunnel> OpenAsync(string udid, TimeSpan? timeout = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        var helper = await Helper.StartAsync(timeout ?? BonjourClient.DefaultTimeout, true, token).ConfigureAwait(false);
        return await RsdTunnel.AttachAsync(udid, RsdTransport.Native, helper, async ct =>
        {
            var (peer, host, port) = await helper.OpenEndpointAsync(udid, ct).ConfigureAwait(false);
            return await RemoteServiceDiscoveryClient.ConnectWithMetadataAsync(host, port,
                RemoteServiceDiscoveryClient.DecodeAuxiliaryMetadata(peer.kvs), ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    internal sealed class Helper(Process process, DirectoryInfo temp) : IAsyncDisposable
    {
        internal Peer[] Peers { get; private set; } = [];
        internal Task WaitForExitAsync(CancellationToken token) => process.WaitForExitAsync(token);

        internal static async Task<Helper> StartAsync(TimeSpan window, bool hold, CancellationToken token)
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Native discovery requires macOS.");
            if (window.TotalSeconds is <= 0 or > 600) throw new ArgumentOutOfRangeException(nameof(window));
            token.ThrowIfCancellationRequested();
            var temp = Directory.CreateTempSubdirectory("imobile-pair-");
            Helper? helper = null;
            try
            {
                string source = Path.Combine(temp.FullName, "pair.m"), tool = Path.Combine(temp.FullName, "pair");
                await using (var file = File.Create(source))
                await using (var code = typeof(NativeRemotedTunnel).Assembly.GetManifestResourceStream("NativePairing.m")!)
                    await code.CopyToAsync(file, token).ConfigureAwait(false);
                await ReadAsync("/usr/bin/xcrun", token, "clang", "-fobjc-arc", "-fblocks", "-framework", "Foundation", source, "-o", tool).ConfigureAwait(false);
                var info = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
                info.ArgumentList.Add(window.TotalSeconds.ToString(CultureInfo.InvariantCulture));
                if (hold) info.ArgumentList.Add("hold");
                var process = Process.Start(info) ?? throw new IOException("Cannot start native discovery.");
                helper = new(process, temp);
                var data = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) ?? throw new IOException("Native discovery closed.");
                helper.Peers = JsonSerializer.Deserialize<Peer[]>(data) ?? [];
                return helper;
            }
            catch
            {
                if (helper != null) await helper.DisposeAsync().ConfigureAwait(false);
                else temp.Delete(true);
                throw;
            }
        }

        internal async Task<(Peer Peer, string Address, ushort Port)> OpenEndpointAsync(string? udid, CancellationToken token)
        {
            var matches = Peers.Where(p => udid == null || Matches(p.udid, udid)).ToArray();
            if (matches.Length != 1) throw new IOException("Select exactly one connected device by UDID.");
            var peer = matches[0];
            await process.StandardInput.WriteLineAsync(peer.udid).ConfigureAwait(false);
            var response = await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            if (response == null) throw new IOException("Apple could not open a tunnel to the selected paired device.");
            using var json = JsonDocument.Parse(response);
            string host = json.RootElement.GetProperty("address").GetString()!;
            if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) throw new IOException("Invalid tunnel endpoint.");
            for (int attempt = 0; attempt < 4; attempt++)
            {
                string rows = await ReadRemotedConnectionsAsync(token).ConfigureAwait(false);
                foreach (ushort port in Ports(rows, ip).Distinct())
                    if (await ProbeAsync(host, port, peer.udid, TimeSpan.FromSeconds(2), token).ConfigureAwait(false) != null)
                        return (peer, host, port);
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            throw new IOException("No RSD endpoint confirmed the paired device's UDID.");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                process.StandardInput.Close();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            finally { process.Dispose(); temp.Delete(true); }
        }
    }
}
