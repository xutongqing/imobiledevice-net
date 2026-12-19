namespace iMobileDevice.Managed.Recovery;

using System.Diagnostics;
using System.IO.Compression;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;

public enum RestoreOperation { BootRamdisk, Update, Erase }

/// <summary>An IPSW and build identity selected for a specific device. Dispose before replacing the archive.</summary>
public sealed class FirmwareRestore : IDisposable
{
    private readonly ZipArchive archive;
    private readonly Dictionary<string, ZipArchiveEntry> components = new(StringComparer.Ordinal);
    private readonly string path;
    private readonly PlistDictionary identity;
    public ulong Ecid { get; }
    public string HardwareModel { get; }
    public RestoreOperation Operation { get; }
    public string? Variant { get; }
    public IReadOnlyDictionary<string, long> ComponentSizes => components.ToDictionary(pair => pair.Key, pair => pair.Value.Length);

    private FirmwareRestore(ZipArchive archive, string path, ulong ecid, string model, RestoreOperation operation, PlistDictionary identity)
    {
        this.archive = archive;
        this.path = path;
        this.identity = identity;
        Ecid = ecid;
        HardwareModel = model;
        Operation = operation;
        Variant = identity.GetDictionary("Info")?.GetString("Variant");
        var manifest = identity.GetDictionary("Manifest") ?? throw new InvalidDataException("Missing component manifest.");
        var files = archive.Entries.ToLookup(e => e.FullName, StringComparer.Ordinal);
        foreach (var (key, node) in manifest)
        {
            if ((node as PlistDictionary)?.GetDictionary("Info")?.GetString("Path") is not string filename) continue;
            var matches = files[filename].Take(2).ToArray();
            if (matches.Length > 1) throw new InvalidDataException($"Duplicate firmware component {filename}.");
            if (matches.Length == 1 && matches[0].Length > 0) components.Add(key, matches[0]);
        }
        if (!components.ContainsKey("RestoreRamDisk")) throw new InvalidDataException("Missing restore RAM disk.");
        if (operation != RestoreOperation.BootRamdisk && !components.ContainsKey("OS"))
            throw new InvalidDataException("Missing OS image.");
    }

    public static async Task<FirmwareRestore> OpenAsync(string path, ulong ecid, string hardwareModel,
        RestoreOperation operation, string? variant = null, CancellationToken token = default)
    {
        if (ecid == 0 || !Enum.IsDefined(operation)) throw new ArgumentException("Expected a target ECID and restore operation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(hardwareModel);
        path = Path.GetFullPath(path);
        var zip = ZipFile.OpenRead(path);
        try
        {
            if (zip.Entries.Count(e => e.FullName == "BuildManifest.plist") != 1)
                throw new InvalidDataException("Expected one BuildManifest.plist.");
            string behavior = operation == RestoreOperation.Erase ? "Erase" : "Update";
            var identity = await FirmwareSigning.ReadBuildIdentityAsync(zip, hardwareModel, behavior, variant, token).ConfigureAwait(false);
            if (identity.GetDictionary("Info")?.GetString("RestoreBehavior") != behavior)
                throw new InvalidDataException("The requested variant does not match the restore behavior.");
            return new FirmwareRestore(zip, path, ecid, hardwareModel, operation, identity);
        }
        catch { zip.Dispose(); throw; }
    }

    public async Task CopyComponentAsync(string name, Stream destination, CancellationToken token = default)
    {
        if (!components.TryGetValue(name, out var entry)) throw new InvalidDataException($"Missing component {name}.");
        await using var input = entry.Open();
        await input.CopyToAsync(destination, token).ConfigureAwait(false);
    }

    /// <summary>Answers a restored request on a caller-provided data port for the preselected build.</summary>
    public async Task HandleDataRequestAsync(PlistDictionary request, Stream channel, IProgress<long>? progress = null, CancellationToken token = default)
    {
        var args = request.GetDictionary("Arguments");
        if (args?.GetBoolean("IsRecoveryOS") == true) throw new NotSupportedException("A separate RecoveryOS identity is required.");
        switch (request.GetString("DataType"))
        {
            case "BuildIdentityDict":
                await new PlistServiceWire(channel).SendAsync(new PlistDictionary
                {
                    ["BuildIdentityDict"] = identity, ["Variant"] = args?.GetString("Variant") ?? (Operation == RestoreOperation.Erase ? "Erase" : "Update")
                }, token).ConfigureAwait(false);
                return;
            case "SystemImageData" when Operation != RestoreOperation.BootRamdisk:
                await using (var image = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
                {
                    await CopyComponentAsync("OS", image, token).ConfigureAwait(false);
                    await AppleSoftwareRestore.TransferAsync(channel, image, progress, token).ConfigureAwait(false);
                }
                return;
            default: throw new NotSupportedException("Unsupported restored data request.");
        }
    }

    internal static ProcessStartInfo Command(string backend, ulong ecid, RestoreOperation operation, PlistDictionary identity,
        string? variant, string path)
    {
        var meta = identity.GetDictionary("Info") ?? throw new InvalidDataException("Missing build metadata.");
        if (ecid == 0 || !Enum.IsDefined(operation) || meta.GetString("RestoreBehavior") != (operation == RestoreOperation.Erase ? "Erase" : "Update"))
            throw new InvalidDataException("The build behavior does not match the requested operation.");
        var start = new ProcessStartInfo(backend) { UseShellExecute = false };
        start.ArgumentList.Add("--ecid");
        start.ArgumentList.Add($"0x{ecid:X}");
        if (operation == RestoreOperation.BootRamdisk) start.ArgumentList.Add("--no-restore");
        if (operation == RestoreOperation.Erase) start.ArgumentList.Add("--erase");
        if (variant != null)
        {
            if (variant != meta.GetString("Variant") || string.IsNullOrWhiteSpace(variant)) throw new InvalidDataException("Wrong firmware variant.");
            start.ArgumentList.Add("--variant");
            start.ArgumentList.Add(variant);
        }
        start.ArgumentList.Add(Path.GetFullPath(path));
        return start;
    }

    /// <summary>Invokes idevicerestore in the foreground. After startup the backend owns confirmation, progress and cancellation.</summary>
    public async Task ExecuteAsync(string backend, CancellationToken token = default)
    {
        if (!Path.IsPathFullyQualified(backend) || !File.Exists(backend)) throw new FileNotFoundException("Specify the full path of idevicerestore.");
        var start = Command(backend, Ecid, Operation, identity, Variant, path);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start idevicerestore.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0) throw new IOException($"idevicerestore exited with status {process.ExitCode}.");
    }

    public void Dispose() => archive.Dispose();
}
