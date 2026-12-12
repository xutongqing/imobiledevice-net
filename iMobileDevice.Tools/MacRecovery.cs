namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Plist;

internal static class MacRecovery
{
    internal static ulong? SerialEcid(string? serial)
    {
        if (serial == null) return null;
        var match = Regex.Match(serial, @"\bECID:([a-fA-F0-9]{1,16})\b");
        string? value = match.Success ? match.Groups[1].Value :
            Regex.IsMatch(serial, @"^[a-fA-F0-9]{8}-?[a-fA-F0-9]{16}$") ? serial[^16..] : null;
        return ulong.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    private static IEnumerable<PlistDictionary> Tree(PlistDictionary node)
    {
        yield return node;
        if (node.GetArray("IORegistryEntryChildren") is { } children)
            foreach (var child in children.OfType<PlistDictionary>())
                foreach (var entry in Tree(child)) yield return entry;
    }

    internal static IEnumerable<(ulong Ecid, ulong Product)> Devices(PlistArray roots)
    {
        foreach (var device in roots.OfType<PlistDictionary>().SelectMany(Tree))
        {
            if (device.GetUInt64("idVendor") != 0x05ac ||
                device.GetUInt64("idProduct") is not ulong product ||
                product is not (0x1881 or 0x1222 or 0x1227 or 0xf014 or >= 0x1280 and <= 0x1283)) continue;
            if (SerialEcid(device.GetString("USB Serial Number")) is ulong ecid) yield return (ecid, product);
        }
    }

    private static async Task<PlistArray> RegistryAsync(CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo("/usr/sbin/ioreg") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Failed to open I/O Registry.");
        using var bytes = new MemoryStream();
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(bytes, token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new IOException("Cannot enumerate Apple USB devices.");
            return PlistSerializer.Parse(bytes.ToArray()) switch
            {
                PlistDictionary root => new PlistArray { root },
                PlistArray roots => roots,
                _ => throw new InvalidDataException("Unexpected I/O Registry root.")
            };
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    public static async Task<(ulong Ecid, ulong Product)[]> ListAsync(CancellationToken token) =>
        Devices(await RegistryAsync(token, "-a", "-l", "-p", "IOUSB")).Distinct().ToArray();

    internal static bool MatchesPowerPort(PlistArray controllers, ulong ecid)
    {
        // macvdmtool addresses RID 0 only. Never forward a reboot to an unverified port.
        var rid = controllers.OfType<PlistDictionary>().Where(x => x.GetUInt64("RID") == 0).ToArray();
        if (rid.Length != 1 || ecid == 0) return false;
        var interfaces = Tree(rid[0]).Where(x => x.GetString("IOObjectClass")?.StartsWith("AppleHPMInterface", StringComparison.Ordinal) == true).ToArray();
        if (interfaces.Length != 1) return false;
        var entries = Tree(interfaces[0]).ToArray();
        var usb = entries.Where(x => x.GetString("IOObjectClass") == "IOPortTransportStateUSB2").ToArray();
        var metadata = usb.Length == 1 ? usb[0].GetDictionary("Metadata") : null;
        return metadata?.GetUInt64("Vendor ID") == 0x05ac && SerialEcid(metadata.GetString("Serial Number")) == ecid &&
            entries.Any(x => x.GetString("IOObjectClass") == "IOPortTransportComponentCCUSBPDSOP" && x.GetUInt64("Vendor ID") == 0x05ac);
    }

    public static async Task RestartAsync(ulong ecid, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("--vdm requires macOS.");
        if (ecid == 0) throw new ArgumentException("Select the connected Apple USB-C device by --ecid.");
        if (!MatchesPowerPort(await RegistryAsync(token, "-a", "-l", "-r", "-c", "AppleHPM"), ecid))
            throw new IOException("The Apple USB-C peer on the macvdmtool port did not match the selected ECID.");
        string path = new[] { "/opt/homebrew/bin/macvdmtool", "/usr/local/bin/macvdmtool" }.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Install macvdmtool in /opt/homebrew/bin or /usr/local/bin.");
        token.ThrowIfCancellationRequested();
        using var tool = Process.Start(new ProcessStartInfo(path, "reboot") { UseShellExecute = false })
            ?? throw new IOException("Could not start macvdmtool.");
        await tool.WaitForExitAsync();
        if (tool.ExitCode != 0) throw new IOException($"macvdmtool exited with status {tool.ExitCode}.");
    }
}
