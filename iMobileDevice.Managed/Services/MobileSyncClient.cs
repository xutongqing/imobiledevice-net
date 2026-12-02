namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

/// <summary>Reads and changes records using one MobileSync DeviceLink session per operation.</summary>
public sealed class MobileSyncClient
{
    public const string ServiceName = "com.apple.mobilesync";
    private const string Empty = "___EmptyParameterString___";
    internal const string EntityName = "com.apple.syncservices.RecordEntityName";
    private readonly Func<CancellationToken, Task<Stream>> open;

    public MobileSyncClient(LockdownClient lockdown) : this(ct => lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: ct)) { }
    public MobileSyncClient(RemoteServiceDiscoveryClient rsd) : this(ct => rsd.OpenCheckedServiceAsync(ServiceName + ".shim.remote", ct)) { }
    internal MobileSyncClient(Func<CancellationToken, Task<Stream>> open) => this.open = open;

    public Task<PlistDictionary> GetAllRecordsAsync(string dataClass, int? version = null, CancellationToken token = default) =>
        RunAsync(dataClass, version, null, null, token);

    /// <summary>A null record deletes its identifier. New records are returned with their assigned identifiers.</summary>
    public Task<PlistDictionary> PushChangesAsync(string dataClass, IReadOnlyDictionary<string, PlistDictionary?> changes,
        int? version = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var records = new PlistDictionary();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (id, record) in changes)
        {
            if (record == null) { records[id] = Empty; continue; }
            names.Add(record.GetString(EntityName) ?? throw new ArgumentException($"Record {id} has no {EntityName}.", nameof(changes)));
            records[id] = record;
        }
        return RunAsync(dataClass, version, records, new PlistArray(names.Select(n => (PlistNode)n)), token);
    }

    private async Task<PlistDictionary> RunAsync(string dataClass, int? version, PlistDictionary? changes, PlistArray? entities, CancellationToken token)
    {
        version ??= dataClass switch
        {
            "com.apple.Contacts" => 106, "com.apple.Calendars" => 107, "com.apple.Bookmarks" or "com.apple.MailAccounts" => 102,
            _ => throw new ArgumentException($"No storage version specified for {dataClass}.", nameof(dataClass)),
        };
        await using var stream = await open(token).ConfigureAwait(false);
        var wire = new PlistServiceWire(stream);
        bool active = false;
        Task Send(params PlistNode[] elements) => wire.SendAsync(new PlistArray(elements), token);
        async Task<PlistArray> Expect(string name, int fields = 1)
        {
            if (await wire.ReceiveAsync(token).ConfigureAwait(false) is not PlistArray { Count: > 0 } msg || msg[0] is not PlistString command)
                throw new InvalidDataException("Expected a MobileSync message.");
            if (command.Value is "SDMessageCancelSession" or "SDMessageRefuseToSyncDataClassWithComputer")
            {
                active = false;
                throw new IOException($"Device refused or cancelled {dataClass}: {msg.ElementAtOrDefault(2)}");
            }
            if (command.Value != name || msg.Count < fields) throw new InvalidDataException($"Expected {name}, received {command.Value}.");
            return msg;
        }
        async Task Cleanup(PlistArray message)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await wire.SendAsync(message, deadline.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        var offer = await Expect("DLMessageVersionExchange", 2).ConfigureAwait(false);
        await Send("DLMessageVersionExchange", "DLVersionsOk", offer[1]).ConfigureAwait(false);
        await Expect("DLMessageDeviceReady").ConfigureAwait(false);
        try
        {
            await Send("SDMessageSyncDataClassWithDevice", dataClass, "---", "pymobiledevice3", version.Value, Empty).ConfigureAwait(false);
            await Expect("SDMessageSyncDataClassWithComputer").ConfigureAwait(false);
            active = true;
            var output = new PlistDictionary();
            await Send(changes == null ? "SDMessageGetAllRecordsFromDevice" : "SDMessageGetChangesFromDevice", dataClass).ConfigureAwait(false);
            bool more;
            do
            {
                var batch = await Expect("SDMessageProcessChanges", 4).ConfigureAwait(false);
                if (batch[2] is PlistDictionary values)
                {
                    if (changes == null) foreach (var pair in values) output[pair.Key] = pair.Value;
                }
                else if (batch[2] is not PlistString { Value: Empty }) throw new InvalidDataException("Invalid MobileSync record batch.");
                more = batch[3] is PlistBoolean flag ? flag.Value : throw new InvalidDataException("Missing MobileSync batch flag.");
                await Send("SDMessageAcknowledgeChangesFromDevice", dataClass).ConfigureAwait(false);
            } while (more);
            await Expect("SDMessageDeviceReadyToReceiveChanges").ConfigureAwait(false);
            if (changes != null)
            {
                await Send("SDMessageProcessChanges", dataClass, changes, false, new PlistDictionary {
                    ["SyncDeviceLinkEntityNamesKey"] = entities!, ["SyncDeviceLinkAllRecordsOfPulledEntityTypeSentKey"] = true }).ConfigureAwait(false);
                var result = await Expect("SDMessageRemapRecordIdentifiers", 3).ConfigureAwait(false);
                if (result[2] is PlistDictionary ids) output = ids;
            }
            await Send("SDMessageFinishSessionOnDevice", dataClass).ConfigureAwait(false);
            await Expect("SDMessageDeviceFinishedSession").ConfigureAwait(false);
            active = false;
            return output;
        }
        catch
        {
            if (active) await Cleanup(new PlistArray { "SDMessageCancelSession", dataClass, "Host ended the sync session" }).ConfigureAwait(false);
            throw;
        }
        finally { await Cleanup(new PlistArray { "DLMessageDisconnect", Empty }).ConfigureAwait(false); }
    }
}
