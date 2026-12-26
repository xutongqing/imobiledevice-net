using Microsoft.Data.Sqlite;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;

namespace iMobileDevice.Tools;

internal static class BackupCommands
{
    // DeviceLink reports transfer percentages before publication. A late device error can still abort the backup.
    internal sealed class BackupProgress(TextWriter output) : IProgress<double>
    {
        private int last = -1;

        public void Start() => output.WriteLine("Preparing backup. Keep the device connected and confirm on the device if prompted.");

        public void Report(double value)
        {
            if (value is not (>= 0 and <= 100) || (int)value <= last) return;
            last = (int)value;
            output.WriteLine($"Device transfer: {last}%");
        }

        public void Published() => output.WriteLine("Backup snapshot saved.");
    }

    private static async Task<string?> PasswordAsync(Arguments args, CancellationToken token)
    {
        if (!args.Has("--password-stdin")) return args.Value("--password");
        if (args.Has("--password") || !Console.IsInputRedirected)
            throw new ArgumentException("Use --password-stdin with redirected input and without --password.");
        return await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException("Missing backup password on stdin.");
    }

    internal static async Task RunOfflineAsync(Arguments args, CancellationToken token)
    {
        if (args.Has("--udid") || args.Values("--source").Length > 1)
            throw new ArgumentException("Offline access accepts one local --source and no device --udid.");
        string snapshot = args.Command == "backup2 extract" ? args[2] : args[0];
        if (args.Value("--source") is { } source)
        {
            BackupStorage.ValidateIdentifier(source);
            snapshot = BackupStorage.Resolve(snapshot, source);
        }
        if (args.Command == "backup2 info")
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot));
            DeviceCommands.Print(MobileBackupClient.ReadInfo(Path.GetDirectoryName(path)!, Path.GetFileName(path)));
            return;
        }
        await using var backup = await OfflineBackup.OpenAsync(snapshot, SqliteFactory.Instance, await PasswordAsync(args, token), token);
        switch (args.Command)
        {
            case "backup2 list":
                await foreach (var file in backup.ListFilesAsync(token)) Program.Json(file);
                break;
            case "backup2 extract":
                await ExtractToFileAsync(args, Path.GetFileName(args[1]),
                    file => backup.ExtractAsync(args[0], args[1], file, token), token);
                break;
            case "backup2 unback":
                Console.WriteLine(await backup.UnpackAsync(cancellationToken: token));
                break;
            default: throw new ArgumentException("Unsupported offline command.");
        }
    }

    private static async Task ExtractToFileAsync(Arguments args, string fallback, Func<Stream, Task> extract, CancellationToken token)
    {
        string output = args.Value("--output") ?? fallback;
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(temp, options);
        try
        {
            await using (file) await extract(file);
            token.ThrowIfCancellationRequested();
            File.Move(temp, output);
        }
        finally { File.Delete(temp); }
        Console.WriteLine(output);
    }

    internal static async Task RunAsync(Arguments args, MobileBackupClient client, CancellationToken token)
    {
        if (args.Command == "backup2 backup" && args.Has("--check-space"))
        {
            Program.Json(await client.GetBackupSpaceAsync(args[0], token));
            return;
        }
        string? password = await PasswordAsync(args, token), source = args.Value("--source");
        switch (args.Command)
        {
            case "backup2 info": Console.WriteLine(await client.GetInfoAsync(args[0], source, password, token)); return;
            case "backup2 unback": Console.WriteLine(await client.UnpackAsync(args[0], source, password, token)); return;
            case "backup2 change-password":
                ArgumentException.ThrowIfNullOrEmpty(args[0]);
                ArgumentException.ThrowIfNullOrEmpty(args[1]);
                await client.ChangePasswordAsync(args[0], args[1], args.Value("--backup-directory"), token);
                return;
            case "backup2 encryption":
                bool current = await client.GetWillEncryptAsync(token);
                if (args.Optional == null) { Console.WriteLine(current ? "on" : "off"); return; }
                bool enable = DeviceCommands.OnOff(args[0]);
                if (args.Positionals.Count != 2 || string.IsNullOrEmpty(args[1])) throw new ArgumentException("Expected on|off PASSWORD.");
                if (current != enable) await client.ChangePasswordAsync(enable ? null : args[1], enable ? args[1] : null, args.Value("--backup-directory"), token);
                return;
            case "backup2 extract":
                await ExtractToFileAsync(args, Path.Combine(args[2], Path.GetFileName(args[1])),
                    file => client.ExtractAsync(args[2], args[0], args[1], file, source, password, token), token);
                return;
        }
        if (args.Command == "backup2 restore")
        {
            await client.RestoreAsync(args[0], new BackupRestoreOptions
            {
                Password = password, SourceIdentifier = source, Copy = args.Has("--copy"), UseSourceInPlace = !args.Has("--copy"), RestoreSystemFiles = args.Has("--system"),
                Reboot = args.Toggle("--reboot", true), PreserveSettings = args.Toggle("--settings", true),
                RemoveItemsNotRestored = args.Has("--remove"), ReinstallApplications = !args.Has("--skip-apps"),
            }, cancellationToken: token);
            return;
        }
        if (args.Command == "backup2 list") { Console.WriteLine(await client.ListAsync(args[0], source, password, token)); return; }
        if (args.Command != "backup2 backup") throw new ArgumentException(args.Command);
        var selection = new BackupSelection(args.Values("--only"), args.Values("--only-regex"));
        bool patch = args.Has("--patch-manifest"), unpack = args.Has("--unback");
        if (patch && selection.IsEmpty) throw new ArgumentException("--patch-manifest requires a selection.");
        if (unpack && !selection.IsEmpty && !patch) throw new ArgumentException("Filtered --unback requires --patch-manifest.");
        if (patch && string.IsNullOrEmpty(password) && await client.GetWillEncryptAsync(token))
            throw new ArgumentException("The encrypted manifest requires --password.");
        var progress = args.Has("--progress") || !Console.IsErrorRedirected ? new BackupProgress(Console.Error) : null;
        progress?.Start();
        var snapshot = await client.BackupSelectedAsync(args[0], selection, args.Has("--full"),
            patch ? (folder, ct) => PruneAsync(folder, selection, password, ct) : null, progress, token);
        progress?.Published();
        if (!selection.IsEmpty) Console.Error.WriteLine($"Filtered backup saved to {snapshot} (not restorable).");
        if (unpack) Console.WriteLine(await BackupUnpack.RunAsync(snapshot, password, token));
    }

    internal static async Task PruneAsync(string folder, BackupSelection selection, string? password, CancellationToken token)
    {
        string rootManifest = Path.Combine(folder, "Manifest.plist");
        foreach (string directory in new[] { folder, Path.Combine(folder, "Snapshot") })
        {
            string database = Path.Combine(directory, "Manifest.db");
            if (!File.Exists(database))
            {
                if (directory == folder) throw new InvalidDataException("A SQLite Manifest.db is required for --patch-manifest.");
                continue;
            }
            string metadata = Path.Combine(directory, "Manifest.plist");
            if (!File.Exists(metadata) || new FileInfo(metadata).Length == 0)
                metadata = directory == folder ? Path.Combine(folder, "Snapshot", "Manifest.plist") : rootManifest;
            var manifest = PlistSerializer.Parse(await File.ReadAllBytesAsync(metadata, token)).AsDictionary();
            bool encrypted = manifest.GetBoolean("IsEncrypted") == true;
            string plain = encrypted ? Path.Combine(directory, Path.GetRandomFileName()) : database;
            try
            {
                if (encrypted)
                {
                    await using var input = File.OpenRead(database);
                    await using var output = new FileStream(plain, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await MobileBackupClient.CopyManifestDatabaseAsync(input, output, manifest, password, token);
                }
                HashSet<string> allowed = PruneDatabase(plain, directory, selection, token);
                if (encrypted)
                {
                    await using var input = File.OpenRead(plain);
                    await using var output = File.Create(database);
                    await MobileBackupClient.WriteManifestDatabaseAsync(input, output, manifest, password, token);
                }
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    string name = Path.GetFileName(entry);
                    if (name.Length == 2 && name.All(Uri.IsHexDigit) && Directory.Exists(entry))
                    {
                        foreach (var file in Directory.EnumerateFiles(entry))
                        {
                            token.ThrowIfCancellationRequested();
                            if (!allowed.Contains(Path.GetFileName(file))) File.Delete(file);
                        }
                        if (!Directory.EnumerateFileSystemEntries(entry).Any()) Directory.Delete(entry);
                    }
                    else if (name.Length == 40 && name.All(Uri.IsHexDigit) && !allowed.Contains(name)) File.Delete(entry);
                }
            }
            finally { if (encrypted) File.Delete(plain); }
        }
    }

    private static HashSet<string> PruneDatabase(string database, string directory, BackupSelection selection, CancellationToken token)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        using (var setup = connection.CreateCommand()) { setup.CommandText = "PRAGMA trusted_schema=OFF"; setup.ExecuteNonQuery(); }
        using var tx = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        connection.CreateFunction<string,string,bool>("keep_entry", (domain, path) => { token.ThrowIfCancellationRequested(); return selection.KeepEntry(domain, path); });
        command.CommandText = "DELETE FROM Files WHERE NOT keep_entry(domain,relativePath)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT fileID, flags, domain, relativePath FROM Files";
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            string id = rows.GetString(0);
            if (id.Length != 40 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid backup file ID.");
            allowed.Add(id);
            if (rows.GetInt64(1) == 1 && !File.Exists(BackupStorage.Resolve(directory, id[..2] + "/" + id)) &&
                !File.Exists(BackupStorage.Resolve(directory, id)))
                throw new InvalidDataException($"Missing selected file {rows.GetString(2)}/{rows.GetString(3)} ({id}).");
        }
        tx.Commit();
        return allowed;
    }
}
