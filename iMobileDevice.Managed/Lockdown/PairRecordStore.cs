namespace iMobileDevice.Managed.Lockdown;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

/// <summary>Read-only lookup of existing Lockdown pairing records. The first available source wins.</summary>
public sealed class PairRecordStore
{
    public static PairRecordStore Default { get; } = new();
    public string SystemDirectory { get; }
    public string LocalDirectory { get; }

    public PairRecordStore(string? systemDirectory = null, string? localDirectory = null)
    {
        SystemDirectory = Path.GetFullPath(systemDirectory ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Apple", "Lockdown")
            : OperatingSystem.IsMacOS() ? "/var/db/lockdown" : "/var/lib/lockdown"));
        LocalDirectory = Path.GetFullPath(localDirectory ?? RemotePairingRecords.DefaultFolder());
    }

    /// <summary>Use usbmuxd, then the system (iTunes) directory, then local storage. Pass null for disk only.
    /// Missing sources are skipped. Rejected, ambiguous or corrupt credentials are not silently substituted.</summary>
    public async Task<PairRecord?> FindAsync(string udid, UsbmuxdClient? usbmuxd, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        udid = udid.Trim();
        string normalized = UsbmuxdClient.NormalizeUdid(udid)!;
        if (!normalized.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("Expected a single UDID.", nameof(udid));
        if (usbmuxd != null)
        {
            var record = await usbmuxd.ReadPairRecordAsync(udid, cancellationToken).ConfigureAwait(false);
            if (record != null) return record;
        }
        return await ReadAsync(SystemDirectory, normalized, cancellationToken).ConfigureAwait(false)
            ?? await ReadAsync(LocalDirectory, normalized, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PairRecord?> ReadAsync(string directory, string normalized, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            string? match = null;
            foreach (string path in Directory.EnumerateFiles(directory, "*.plist", new EnumerationOptions
                { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileNameWithoutExtension(path).Replace("-", "");
                if (!string.Equals(name, normalized, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) throw new InvalidDataException("Multiple pairing records match the same device.");
                match = path;
            }
            if (match == null) return null;
            var info = new FileInfo(match);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > 4 * 1024 * 1024)
                throw new InvalidDataException("Expected a regular pairing record file.");
            var plist = PlistSerializer.Parse(await File.ReadAllBytesAsync(match, token).ConfigureAwait(false)).AsDictionary();
            if (plist.GetString("UniqueDeviceID") is string id &&
                !string.Equals(UsbmuxdClient.NormalizeUdid(id), normalized, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The pairing record belongs to a different device.");
            return PairRecord.FromPlist(plist);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
