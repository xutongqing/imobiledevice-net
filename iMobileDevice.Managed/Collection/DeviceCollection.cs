namespace iMobileDevice.Managed.Collection;

using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;

/// <summary>Collects only the requested sources from an already paired USB device.</summary>
public static class DeviceCollection
{
    public static async Task<CollectionManifest> CollectAsync(CollectionRequest request, string output,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Udid);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ObserveSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.ObserveSeconds, (int)((uint.MaxValue - 1) / 1000));
        if (request.MonitorBundle != null && request.ObserveSeconds == 0)
            throw new ArgumentException("App monitoring requires an observation duration.");
        foreach (var path in request.AfcPaths)
            if (!path.StartsWith('/') || path.Contains('\0') || path.Contains('\\') || path.Split('/').Any(p => p is "." or ".."))
                throw new ArgumentException("AFC paths must be absolute device paths without '.' or '..' components.");
        foreach (var bundle in request.DocumentBundles) ArgumentException.ThrowIfNullOrWhiteSpace(bundle);

        if (request.IncrementalFrom is { } previous && BackupStorage.ContainsPath(previous, output))
            throw new ArgumentException("The output must be outside the previous collection.");
        using var writer = new CollectionWriter(output, request);
        async Task RunAsync(string service, string source, Func<LockdownClient, Task> collect, string? bundle = null)
        {
            var entry = new CollectionEntry(service, source, "error") { BundleId = bundle };
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var device = await LockdownClient.ConnectByUdidAsync(request.Udid,
                    connectionType: UsbmuxdConnectionType.Usb, cancellationToken: cancellationToken);
                await collect(device);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                writer.Record(entry with { Error = ex.Message });
            }
        }

        await RunAsync("com.apple.mobile.lockdown", "GetValue", async device =>
        {
            var source = new CollectionEntry("com.apple.mobile.lockdown", "GetValue", "file");
            var info = await device.GetAllValuesAsync(cancellationToken: cancellationToken);
            await writer.CaptureAsync(source, stream => stream.WriteAsync(PlistSerializer.WriteXml(info), cancellationToken).AsTask());
        });

        foreach (string path in request.AfcPaths.Distinct(StringComparer.Ordinal))
            await RunAsync(AfcClient.ServiceName, path, async device =>
            {
                await using var afc = await AfcClient.ConnectAsync(device, cancellationToken);
                await ReadTreeAsync(writer, afc, AfcClient.ServiceName, path, null, cancellationToken);
            });

        if (request.Apps || request.DocumentBundles.Length != 0)
            await RunAsync(InstallationProxyClient.ServiceName, "Lookup", async device =>
            {
                var source = new CollectionEntry(InstallationProxyClient.ServiceName, "Lookup", "file");
                await using var apps = await InstallationProxyClient.ConnectAsync(device, cancellationToken);
                var list = request.Apps ? await apps.ListAsync(cancellationToken: cancellationToken)
                    : await apps.QueryAsync(request.DocumentBundles, cancellationToken: cancellationToken);
                var plist = new PlistDictionary();
                foreach (var app in list) plist[app.BundleIdentifier] = app.Properties;
                await writer.CaptureAsync(source, stream => stream.WriteAsync(PlistSerializer.WriteXml(plist), cancellationToken).AsTask());
            });

        foreach (string bundle in request.DocumentBundles.Distinct(StringComparer.Ordinal))
            await RunAsync(AppContainer.ServiceName, "/Documents", async device =>
            {
                await using var afc = await AppContainer.OpenAsync(device, bundle, cancellationToken: cancellationToken);
                await ReadTreeAsync(writer, afc, AppContainer.ServiceName, "/Documents", bundle, cancellationToken);
            }, bundle);

        if (request.CrashReports)
            await RunAsync(CrashReportsClient.CopyServiceName, "/", async device =>
            {
                await using var crash = await CrashReportsClient.ConnectAsync(device, cancellationToken: cancellationToken);
                await ReadTreeAsync(writer, crash.Afc, CrashReportsClient.CopyServiceName, "/", null, cancellationToken);
            });

        if (request.Backup || request.IncrementalFrom != null)
            await RunAsync(MobileBackupClient.ServiceName, "Backup", async device =>
            {
                var client = new MobileBackupClient(device);
                string directory = CollectionBundle.Resolve(writer.Root, "backup");
                string snapshot = request.IncrementalFrom is string previous
                    ? await client.BackupCoreAsync(directory, false, (destination, token) =>
                        SeedBackupAsync(previous, destination, device.Device.SerialNumber, writer, token), null, cancellationToken)
                    : await client.BackupAsync(directory, full: true, cancellationToken: cancellationToken);
                await IndexBackupAsync(writer, snapshot, cancellationToken);
            });

        if (request.ObserveSeconds > 0)
            await LiveCollection.ObserveAsync(writer, request, cancellationToken);
        return await writer.FinishAsync();
    }

    internal static async Task SeedBackupAsync(string previous, string destination, string udid, CollectionWriter writer, CancellationToken token)
    {
        var parent = CollectionBundle.ReadManifest(previous);
        if (!string.Equals(UsbmuxdClient.NormalizeUdid(parent.Request.Udid), UsbmuxdClient.NormalizeUdid(udid), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The base snapshot belongs to another device.");
        var check = await CollectionBundle.VerifyAsync(previous, cancellationToken: token);
        if (check.CollectionStatus != "complete" || check.IntegrityErrors != 0)
            throw new InvalidDataException("Incremental backup requires a complete, verified base collection.");
        BackupStorage.CreatePrivateDirectory(destination);
        foreach (var file in CollectionBundle.ReadEntries(previous).Where(e => e.Service == MobileBackupClient.ServiceName && e.File != null))
        {
            string target = CollectionBundle.Resolve(destination, file.Source);
            BackupStorage.CreatePrivateDirectory(Path.GetDirectoryName(target)!);
            await BackupStorage.CopyAsync(CollectionBundle.Resolve(previous, file.File!), target, token);
            await using var copied = File.OpenRead(target);
            if (copied.Length != file.Bytes || await CollectionBundle.HashAsync(copied, token) != file.Sha256)
                throw new InvalidDataException($"Base snapshot changed while copying {file.Source}.");
        }
        BackupStorage.ValidateSnapshot(destination);
        writer.Record(new(MobileBackupClient.ServiceName, "BaseSnapshot", "directory") {
            DeviceAttributes = new Dictionary<string, string> { ["BaseIndexSha256"] = parent.IndexSha256! } });
    }

    internal static async Task IndexBackupAsync(CollectionWriter writer, string snapshot, CancellationToken token)
    {
        var manifest = BackupStorage.ValidateSnapshot(snapshot);
        bool? encrypted = manifest.GetBoolean("IsEncrypted");
        var settings = new Dictionary<string, string> { ["IsEncrypted"] = encrypted?.ToString() ?? "unknown" };
        writer.Record(new(MobileBackupClient.ServiceName, "Backup", "directory") { DeviceAttributes = settings });
        foreach (string path in Directory.EnumerateFiles(snapshot, "*", new EnumerationOptions {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(writer.Root, path).Replace(Path.DirectorySeparatorChar, '/');
            var entry = new CollectionEntry(MobileBackupClient.ServiceName,
                Path.GetRelativePath(snapshot, path).Replace(Path.DirectorySeparatorChar, '/'), "file");
            await using var file = File.OpenRead(CollectionBundle.Resolve(writer.Root, relative));
            writer.Record(entry with { File = relative, Bytes = file.Length, Sha256 = await CollectionBundle.HashAsync(file, token) });
        }
    }

    internal static async Task ReadTreeAsync(CollectionWriter writer, AfcClient afc, string service, string root,
        string? bundle, CancellationToken token)
    {
        var pending = new Stack<(string Path, string ReadPath, bool Leaving)>();
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        pending.Push((root, root, false));
        while (pending.TryPop(out var item))
        {
            var (path, readPath, leaving) = item;
            if (leaving)
            {
                ancestors.Remove(readPath);
                continue;
            }
            var source = new CollectionEntry(service, path, "file") { BundleId = bundle };
            try
            {
                token.ThrowIfCancellationRequested();
                var info = await afc.GetFileInfoAsync(readPath, token);
                if (info.IsSymbolicLink)
                {
                    writer.Record(source with { Kind = "link", DeviceAttributes = info.RawProperties });
                    (readPath, info) = await afc.ResolveRemoteEntryAsync(readPath, token);
                }
                source = source with { DeviceAttributes = info.RawProperties, ResolvedSource = readPath == path ? null : readPath };
                if (info.IsDirectory)
                {
                    readPath = AfcClient.CanonicalizeRemotePath(readPath);
                    if (ancestors.Contains(readPath))
                    {
                        writer.Record(source with { Kind = "error", Error = $"Directory link cycle at {readPath}." });
                        continue;
                    }
                    var names = await afc.ReadDirectoryAsync(readPath, token);
                    var validator = new AfcClient.DirectoryEntryValidator(names, path);
                    var children = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (string name in names)
                        if (validator.TryAccept(name) && !children.Add(name))
                            throw new InvalidDataException($"Duplicate entry '{name}' under '{path}'.");
                    writer.Record(source with { Kind = "directory" });
                    ancestors.Add(readPath);
                    pending.Push((path, readPath, true));
                    foreach (string name in children.Reverse())
                        pending.Push((AfcClient.JoinRemotePath(path, name), AfcClient.JoinRemotePath(readPath, name), false));
                }
                else if (info.IsRegularFile)
                    await writer.CaptureAsync(source, stream => afc.CopyFileToAsync(readPath, stream, token), info.Size);
                else throw new InvalidDataException($"Unsupported AFC entry type '{info.FileType}'.");
            }
            catch (AfcException ex) when (ex.ErrorCode is AfcErrorCode.PermDenied or AfcErrorCode.ObjectNotFound or AfcErrorCode.ObjectBusy or AfcErrorCode.ReadError or AfcErrorCode.OpNotSupported)
            {
                writer.Record(source with { Kind = "error", Error = ex.Message });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                writer.Record(source with { Kind = "error", Error = ex.Message });
                return; // The root is incomplete. A later source opens its own transport.
            }
        }
    }
}
