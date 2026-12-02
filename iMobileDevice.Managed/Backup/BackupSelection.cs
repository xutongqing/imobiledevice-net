namespace iMobileDevice.Managed.Backup;

using System.Text.RegularExpressions;

/// <summary>Filters MobileBackup2 upload names and Files(domain, relativePath) manifest rows.</summary>
public sealed class BackupSelection
{
    private sealed record Rule(string Domain, string Path, bool Recursive = false)
    {
        internal bool Match(string value, string expected) =>
            value == expected || (Recursive && value.StartsWith(expected + "/", StringComparison.Ordinal));
    }

    private static Rule[] Database(string domain, string path) =>
        [new(domain, path), new(domain, path + "-shm"), new(domain, path + "-wal")];

    private static readonly Dictionary<string, Rule[]> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bookmarks"] = Database("HomeDomain", "Library/Safari/Bookmarks.db"),
        ["contacts"] = Database("HomeDomain", "Library/AddressBook/AddressBook.sqlitedb"),
        ["call_history"] = Database("HomeDomain", "Library/CallHistoryDB/CallHistory.storedata"),
        ["messages"] = [new("HomeDomain", "Library/SMS", true), new("MediaDomain", "Library/SMS", true)],
        ["sms"] = [new("HomeDomain", "Library/SMS/sms.db")],
        ["whatsapp"] = [..Database("AppDomain-net.whatsapp.WhatsApp", "Documents/ChatStorage.sqlite"),
            ..Database("AppDomainGroup-group.net.whatsapp.WhatsApp.shared", "ChatStorage.sqlite")],
    };

    private readonly Rule[] rules;
    private readonly Regex[] expressions;

    public BackupSelection(IEnumerable<string>? only = null, IEnumerable<string>? onlyRegex = null)
    {
        rules = (only ?? []).SelectMany(name => Presets.TryGetValue(name, out var group) ? group
            : throw new ArgumentException($"Unknown backup selection '{name}'. Expected one of {string.Join(", ", Presets.Keys)}.")).ToArray();
        expressions = (onlyRegex ?? []).Select(pattern => new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2))).ToArray();
    }

    public bool IsEmpty => rules.Length == 0 && expressions.Length == 0;
    public bool KeepUpload(string fileName, string deviceName)
    {
        if (Path.GetFileName(fileName) is "Info.plist" or "Manifest.plist" or "Manifest.db" or "Status.plist"
            or "Manifest.db-shm" or "Manifest.db-wal" or "Manifest.mbdb" or "Manifest.mbdx") return true;
        return IsEmpty || expressions.Any(r => r.IsMatch(deviceName)) || rules.Any(r =>
            r.Match(deviceName, r.Path) || r.Match(deviceName, r.Domain + "/" + r.Path) || r.Match(deviceName, r.Domain + "-" + r.Path)
            || deviceName.EndsWith("/" + r.Path, StringComparison.Ordinal) || (r.Recursive && deviceName.Contains("/" + r.Path + "/", StringComparison.Ordinal)));
    }

    public bool KeepEntry(string domain, string relativePath) =>
        IsEmpty || rules.Any(r => r.Domain == domain && r.Match(relativePath, r.Path)) ||
        expressions.Any(r => r.IsMatch(relativePath) || r.IsMatch(domain + "/" + relativePath) || r.IsMatch(domain + "-" + relativePath));
}
