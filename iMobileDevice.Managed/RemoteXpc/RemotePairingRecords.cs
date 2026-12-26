namespace iMobileDevice.Managed.RemoteXpc;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;

public static class RemotePairingRecords
{
    internal static string DefaultFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var legacy = Path.Combine(home, ".pymobiledevice3");
        if (!OperatingSystem.IsLinux() || Directory.Exists(legacy)) return legacy;
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(xdg != null && Path.IsPathFullyQualified(xdg) ? xdg : Path.Combine(home, ".local", "share"), "pymobiledevice3");
    }

    internal static string? ResolveSelector(string? selector, string? folder = null)
    {
        if (selector == null) return null;
        string wanted = UsbmuxdClient.NormalizeUdid(selector)!;
        folder ??= DefaultFolder();
        if (!Directory.Exists(folder)) return wanted;
        // FromSelector normalizes punctuation. Match filenames without reading unrelated records.
        var matches = Directory.EnumerateFiles(folder, "remote_*.plist")
            .Select(path => Path.GetFileNameWithoutExtension(path)["remote_".Length..])
            .Where(name => string.Equals(wanted, name.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length > 1) throw new InvalidDataException("Ambiguous remote pairing identifier.");
        return matches.Length == 1 ? SavedUdid(matches[0], folder) ?? wanted : wanted;
    }

    // A tunneld directory may be keyed by a pairing record rather than an RSD UDID.
    // Only local records can supply this mapping. Never trust a directory's device-info.
    internal static string? SavedUdid(string identifier, string? folder = null)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return null;
        var path = Path.Combine(folder ?? DefaultFolder(), $"remote_{identifier}.plist");
        if (!File.Exists(path)) return null;
        var file = new FileInfo(path);
        if (file.LinkTarget != null || file.Length > 1024 * 1024)
            throw new InvalidDataException("Invalid remote pairing record.");
        byte[] data = File.ReadAllBytes(path);
        try
        {
            var udid = PlistSerializer.Parse(data).AsDictionary().GetString("peer_udid");
            return string.IsNullOrWhiteSpace(udid) ? null : UsbmuxdClient.NormalizeUdid(udid);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(data); }
    }

    public static void Delete(string deviceId, string? folder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        if (deviceId is "." or ".." || deviceId.IndexOfAny(['/', '\\', '\0']) >= 0 ||
            deviceId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Expected a single device identifier.", nameof(deviceId));
        var path = Path.Combine(folder ?? DefaultFolder(), $"remote_{deviceId}.plist");
        if (!File.Exists(path)) throw new FileNotFoundException($"No remote pairing record for {deviceId}.", path);
        File.Delete(path);
    }
}
