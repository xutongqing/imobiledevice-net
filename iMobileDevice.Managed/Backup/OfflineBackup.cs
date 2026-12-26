namespace iMobileDevice.Managed.Backup;

using System.Buffers.Binary;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;

/// <summary>A regular file in a MobileBackup2 SQLite manifest.</summary>
public sealed record BackupFileEntry(string FileId, string Domain, string RelativePath);

/// <summary>
/// A finished local snapshot opened without a device. Supply a SQLite ADO.NET provider such as
/// Microsoft.Data.Sqlite.SqliteFactory.Instance. Use one operation at a time and dispose promptly
/// to release the snapshot lease and remove the temporary readable index.
/// </summary>
public sealed class OfflineBackup : IAsyncDisposable
{
    private readonly BackupStorage store;
    private readonly DbConnection database;
    private readonly PlistDictionary manifest;
    private readonly Dictionary<uint, byte[]> keys = new();
    private string? password;
    private bool disposed;

    public bool IsEncrypted => manifest.GetBoolean("IsEncrypted") == true;
    public string Snapshot => store.Snapshot;

    private OfflineBackup(BackupStorage store, DbConnection database, PlistDictionary manifest, string? password)
    {
        this.store = store;
        this.database = database;
        this.manifest = manifest;
        this.password = password;
    }

    /// <summary>Open the directory containing Manifest.db. Encrypted backups require the existing backup password.</summary>
    public static async Task<OfflineBackup> OpenAsync(string snapshot, DbProviderFactory sqlite,
        string? password = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot);
        ArgumentNullException.ThrowIfNull(sqlite);
        cancellationToken.ThrowIfCancellationRequested();
        snapshot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot));
        string parent = Path.GetDirectoryName(snapshot) ?? throw new ArgumentException("Expected a snapshot directory.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        var store = new BackupStorage(parent, Path.GetFileName(snapshot));
        DbConnection? database = null;
        try
        {
            var manifest = BackupStorage.ValidateSnapshot(store.Snapshot);
            string source = BackupStorage.Resolve(store.Snapshot, "Manifest.db");
            if (!File.Exists(source)) throw new NotSupportedException("Offline access requires a SQLite Manifest.db.");
            string index = BackupStorage.Resolve(store.WorkRoot, "index.db");
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(index, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await MobileBackupClient.CopyManifestDatabaseAsync(input, output, manifest, password, cancellationToken).ConfigureAwait(false);
            if (manifest.GetBoolean("IsEncrypted") != true)
            {
                string wal = BackupStorage.Resolve(store.Snapshot, "Manifest.db-wal");
                if (File.Exists(wal)) await BackupStorage.CopyAsync(wal, index + "-wal", cancellationToken).ConfigureAwait(false);
            }
            database = sqlite.CreateConnection() ?? throw new ArgumentException("A SQLite connection is required.", nameof(sqlite));
            // Do not pool file handles to a temporary, potentially sensitive, database.
            database.ConnectionString = new DbConnectionStringBuilder
            {
                ["Data Source"] = index, ["Mode"] = "ReadWrite", ["Pooling"] = false
            }.ConnectionString;
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = database.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return new OfflineBackup(store, database, manifest, password);
        }
        catch
        {
            try { if (database != null) await database.DisposeAsync().ConfigureAwait(false); }
            finally { store.Dispose(); }
            throw;
        }
    }

    public async IAsyncEnumerable<BackupFileEntry> ListFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var cmd = database.CreateCommand();
        cmd.CommandText = "SELECT fileID, domain, relativePath FROM Files WHERE flags = 1";
        await using var rows = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return ReadEntry(rows);
        }
    }

    private static BackupFileEntry ReadEntry(DbDataReader rows)
    {
        string id = rows.GetString(0);
        if (id.Length != 40 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid backup file ID.");
        return new BackupFileEntry(id, rows.GetString(1), rows.GetString(2));
    }

    /// <summary>Copy exactly one matching file to a caller-owned stream. Discard partial output on failure.</summary>
    public async Task ExtractAsync(string domain, string relativePath, Stream destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(destination);
        using var cmd = database.CreateCommand();
        cmd.CommandText = "SELECT fileID, domain, relativePath, file FROM Files WHERE flags = 1 AND domain = @domain AND relativePath = @path LIMIT 2";
        void Bind(string name, string value)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            cmd.Parameters.Add(parameter);
        }
        Bind("@domain", domain);
        Bind("@path", relativePath);
        await using var rows = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new FileNotFoundException("The requested file is not in the backup manifest.");
        var entry = ReadEntry(rows);
        byte[]? metadata = Metadata(rows);
        if (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Ambiguous backup file.");
        await CopyAsync(entry, metadata, destination, cancellationToken).ConfigureAwait(false);
    }

    private static byte[]? Metadata(DbDataReader rows) => !rows.IsDBNull(3) ? (byte[])rows[3] : null;

    private async Task CopyAsync(BackupFileEntry entry, byte[]? metadata, Stream output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string id = entry.FileId;
        string hashed = BackupStorage.Resolve(Snapshot, id[..2] + "/" + id);
        await using var input = File.OpenRead(File.Exists(hashed) ? hashed : BackupStorage.Resolve(Snapshot, id));
        if (!IsEncrypted)
        {
            if (metadata is { Length: > 0 } && NsKeyedArchiver.Unarchive(metadata) is Dictionary<string, object?> values &&
                values.TryGetValue("Size", out var size))
            {
                long expected = size switch
                {
                    long n when n >= 0 => n,
                    ulong n when n <= long.MaxValue => (long)n,
                    _ => throw new InvalidDataException("Invalid file size in backup metadata.")
                };
                if (input.Length != expected)
                    throw new InvalidDataException($"Backup file {id} has {input.Length} bytes, expected {expected}.");
            }
            await input.CopyToAsync(output, token).ConfigureAwait(false);
            return;
        }
        if (metadata == null || NsKeyedArchiver.Unarchive(metadata) is not Dictionary<string,object?> attrs ||
            attrs.GetValueOrDefault("EncryptionKey") is not byte[] wrapped || wrapped.Length != 44)
            throw new InvalidDataException("Missing per-file encryption key.");
        uint protection = BinaryPrimitives.ReadUInt32LittleEndian(wrapped);
        if (!keys.TryGetValue(protection, out var key))
            keys[protection] = key = BackupManifest.UnlockClassKey(manifest, password!, protection);
        byte[] secret = BackupManifest.Unwrap(key, wrapped.AsSpan(4));
        try
        {
            using var aes = Aes.Create();
            aes.Key = secret;
            aes.IV = new byte[16];
            using var decryptor = aes.CreateDecryptor();
            await using var decrypt = new CryptoStream(input, decryptor, CryptoStreamMode.Read);
            await decrypt.CopyToAsync(output, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    /// <summary>Publish a complete sibling directory named &lt;snapshot&gt;.unback only after all files succeed.</summary>
    public async Task<string> UnpackAsync(bool replaceExisting = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        string output = BackupStorage.Resolve(Path.GetDirectoryName(Snapshot)!, Path.GetFileName(Snapshot) + ".unback");
        string previous = BackupStorage.Resolve(Path.GetDirectoryName(store.WorkRoot)!, "previous-unback");
        if (Directory.Exists(previous))
        {
            if (Directory.Exists(output)) Directory.Delete(previous, true);
            else Directory.Move(previous, output);
        }
        if (!replaceExisting && Directory.Exists(output)) throw new IOException("The unpacked output already exists.");
        string tree = BackupStorage.Resolve(store.WorkRoot, Path.GetRandomFileName());
        BackupStorage.CreatePrivateDirectory(tree);
        using var cmd = database.CreateCommand();
        cmd.CommandText = "SELECT fileID, domain, relativePath, file FROM Files WHERE flags = 1";
        await using var rows = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = ReadEntry(rows);
            BackupStorage.ValidateIdentifier(entry.Domain);
            string destination = BackupStorage.Resolve(BackupStorage.Resolve(tree, entry.Domain), entry.RelativePath);
            BackupStorage.CreatePrivateDirectory(Path.GetDirectoryName(destination)!);
            await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await CopyAsync(entry, Metadata(rows), file, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (replaceExisting && Directory.Exists(output)) Directory.Move(output, previous);
        try { Directory.Move(tree, output); }
        catch { if (Directory.Exists(previous)) Directory.Move(previous, output); throw; }
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        password = null;
        foreach (var key in keys.Values) CryptographicOperations.ZeroMemory(key);
        keys.Clear();
        try { await database.DisposeAsync().ConfigureAwait(false); }
        finally { store.Dispose(); }
    }
}
