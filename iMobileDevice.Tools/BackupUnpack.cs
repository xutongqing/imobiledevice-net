using System.Buffers.Binary;
using System.Security.Cryptography;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Dvt;
using Microsoft.Data.Sqlite;

namespace iMobileDevice.Tools;

internal static class BackupUnpack
{
    internal static async Task<string> RunAsync(string snapshot, string? password, CancellationToken token)
    {
        string parent = Path.GetDirectoryName(Path.GetFullPath(snapshot))!, source = Path.GetFileName(snapshot);
        using var store = new BackupStorage(parent, source);
        var manifest = BackupStorage.ValidateSnapshot(store.Snapshot);
        bool encrypted = manifest.GetBoolean("IsEncrypted") == true;
        string output = BackupStorage.Resolve(parent, source + ".unback");
        string previous = BackupStorage.Resolve(Path.GetDirectoryName(store.WorkRoot)!, "previous-unback");
        if (Directory.Exists(previous))
        {
            if (Directory.Exists(output)) Directory.Delete(previous, true);
            else Directory.Move(previous, output);
        }
        string tree = BackupStorage.Resolve(store.WorkRoot, "unpacked");
        BackupStorage.CreatePrivateDirectory(tree);
        string dbPath = BackupStorage.Resolve(store.WorkRoot, "index.db");
        string manifestDb = BackupStorage.Resolve(snapshot, "Manifest.db");
        if (!File.Exists(manifestDb)) throw new NotSupportedException("Local --unback requires a SQLite Manifest.db.");
        await using (var input = File.OpenRead(manifestDb))
        await using (var plain = File.Create(dbPath))
            await MobileBackupClient.CopyManifestDatabaseAsync(input, plain, manifest, password, token);
        if (!encrypted)
            foreach (var ext in new[] { "-wal", "-shm" })
                if (File.Exists(BackupStorage.Resolve(snapshot, "Manifest.db" + ext))) File.Copy(manifestDb + ext, dbPath + ext);
        var keys = new Dictionary<uint,byte[]>();
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON";
            query.ExecuteNonQuery();
            query.CommandText = "SELECT fileID, domain, relativePath, file FROM Files WHERE flags = 1";
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                string id = rows.GetString(0), domain = rows.GetString(1), path = rows.GetString(2);
                if (id.Length != 40 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid backup file ID.");
                BackupStorage.ValidateIdentifier(domain);
                string dest = BackupStorage.Resolve(BackupStorage.Resolve(tree, domain), path);
                BackupStorage.CreatePrivateDirectory(Path.GetDirectoryName(dest)!);
                string hashed = BackupStorage.Resolve(snapshot, id[..2] + "/" + id);
                await using var file = File.OpenRead(File.Exists(hashed) ? hashed : BackupStorage.Resolve(snapshot, id));
                await using var clear = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                if (!encrypted) { await file.CopyToAsync(clear, token); continue; }
                if (rows.IsDBNull(3) || NsKeyedArchiver.Unarchive((byte[])rows[3]) is not Dictionary<string,object?> attrs ||
                    attrs.GetValueOrDefault("EncryptionKey") is not byte[] wrapped || wrapped.Length != 44)
                    throw new InvalidDataException("Missing per-file encryption key.");
                var protection = BinaryPrimitives.ReadUInt32LittleEndian(wrapped);
                if (!keys.TryGetValue(protection, out var key))
                    keys[protection] = key = BackupManifest.UnlockClassKey(manifest, password!, protection);
                byte[] secret = BackupManifest.Unwrap(key, wrapped.AsSpan(4));
                try
                {
                    using var aes = Aes.Create();
                    aes.Key = secret;
                    aes.IV = new byte[16];
                    using var decryptor = aes.CreateDecryptor();
                    using var decrypt = new CryptoStream(file, decryptor, CryptoStreamMode.Read);
                    await decrypt.CopyToAsync(clear, token);
                }
                finally { CryptographicOperations.ZeroMemory(secret); }
            }
        }
        finally { foreach (var key in keys.Values) CryptographicOperations.ZeroMemory(key); }
        token.ThrowIfCancellationRequested();
        if (Directory.Exists(output)) Directory.Move(output, previous);
        try { Directory.Move(tree, output); }
        catch { if (Directory.Exists(previous)) Directory.Move(previous, output); throw; }
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
        return output;
    }
}
