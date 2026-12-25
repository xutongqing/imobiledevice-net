using iMobileDevice.Managed.Backup;
using Microsoft.Data.Sqlite;

namespace iMobileDevice.Tools;

internal static class BackupUnpack
{
    internal static async Task<string> RunAsync(string snapshot, string? password, CancellationToken token)
    {
        await using var backup = await OfflineBackup.OpenAsync(snapshot, SqliteFactory.Instance, password, token);
        return await backup.UnpackAsync(replaceExisting: true, cancellationToken: token);
    }
}
