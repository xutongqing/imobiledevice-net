namespace iMobileDevice.Managed.RemoteXpc;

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
