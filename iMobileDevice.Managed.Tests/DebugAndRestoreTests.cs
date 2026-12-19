namespace iMobileDevice.Managed.Tests;

using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.Services;
using iMobileDevice.Tools;
using Xunit;

public class DebugAndRestoreTests
{
    [Fact]
    public async Task AppSignerPassesOneProfileUuidAndChecksTheReply()
    {
        var uuid = Guid.NewGuid().ToString();
        using var stream = await Script.RepliesAsync(new() { ["success"] = true, ["status"] = false }, new() { ["Error"] = "Rejected" });
        await Assert.ThrowsAsync<ArgumentException>(() => DeveloperSettings.TrustAppSignerAsync(stream, "invalid"));
        Assert.False(await DeveloperSettings.TrustAppSignerAsync(stream, uuid));
        Assert.Equal(4, Assert.Single(stream.Sent).GetInt64("action"));
        Assert.Equal(uuid, stream.Sent[0].GetString("input_profile_uuid"));
        await Assert.ThrowsAsync<IOException>(() => DeveloperSettings.TrustAppSignerAsync(stream, uuid));
    }

    [Fact]
    public void DebuggerForwardsLocallyAndUsesOrderedLldbArguments()
    {
        Assert.Throws<ArgumentException>(() => DebugCommands.Endpoint(new(["developer", "debugserver", "start-server", "--host=0.0.0.0"])));
        var args = new Arguments(["developer", "debugserver", "lldb", "org.demo", "-b", "main", "-b", "viewDidLoad", "--launch", "-c", "bt"]);
        var info = DebugCommands.Lldb(args, new IPEndPoint(IPAddress.Loopback, 1234), 42);
        Assert.False(info.UseShellExecute);
        Assert.Equal(new[] { "platform select remote-ios", "process connect connect://127.0.0.1:1234", "process attach --pid 42",
            "breakpoint set --name \"main\"", "breakpoint set --name \"viewDidLoad\"", "process continue", "bt" }, info.ArgumentList.Where((_, i) => i % 2 == 1));
    }

    [Fact]
    public async Task BootstrapChangesAreCommittedOnlyOnSuccessfulWebKitReply()
    {
        var calls = new List<(string, JsonNode?)>();
        var cdp = new WebKitCdp((method, args, _) =>
        {
            calls.Add((method, args));
            return Task.FromResult(new JsonObject { [calls.Count == 2 ? "error" : "result"] = new JsonObject() });
        });
        const string add = "Page.addScriptToEvaluateOnNewDocument";
        var first = await cdp.CommandAsync(add, new() { ["source"] = "first()" }, default);
        Assert.NotNull((await cdp.CommandAsync(add, new() { ["source"] = "failed()" }, default))["error"]);
        var second = await cdp.CommandAsync(add, new() { ["source"] = "second()" }, default);
        Assert.Equal("Page.setBootstrapScript", calls.Last().Item1);
        Assert.Equal("first()\n;\nsecond()", (string?)calls.Last().Item2!["source"]);
        foreach (var reply in new[] { first, second })
            await cdp.CommandAsync("Page.removeScriptToEvaluateOnNewDocument", reply["result"]!.AsObject(), default);
        Assert.Empty(calls.Last().Item2!.AsObject());
        Assert.NotNull((await cdp.CommandAsync(add, new() { ["worldName"] = "isolated", ["source"] = "no()" }, default))["error"]);
        Assert.Equal(5, calls.Count);
    }

    [Fact]
    public async Task FirmwarePlanPinsBehaviorAndStreamsOnlySelectedComponents()
    {
        string path = Path.GetTempFileName();
        try
        {
            var manifest = new PlistDictionary { ["RestoreRamDisk"] = new PlistDictionary { ["Info"] = new PlistDictionary { ["Path"] = "ram.dmg" } } };
            var build = new PlistDictionary { ["Info"] = new PlistDictionary { ["Variant"] = "Demo", ["DeviceClass"] = "demo", ["RestoreBehavior"] = "Update" }, ["Manifest"] = manifest };
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                using (var file = zip.CreateEntry("BuildManifest.plist").Open())
                    file.Write(PlistSerializer.WriteXml(new PlistDictionary { ["BuildIdentities"] = new PlistArray { build } }));
                using var image = zip.CreateEntry("ram.dmg").Open();
                image.Write([1, 2, 3]);
            }
            string[] offline = ["restore", "ramdisk", "--hardware-model", "demo", "--ecid", "1", "--ipsw", path];
            await Assert.ThrowsAsync<ArgumentException>(() => RecoveryCommands.RunAsync(new(offline), new(), default));
            await RecoveryCommands.RunAsync(new([..offline, "--dry-run"]), new(), default);
            using var restore = await FirmwareRestore.OpenAsync(path, 1, "demo", RestoreOperation.BootRamdisk, "Demo");
            using var copy = new MemoryStream();
            await restore.CopyComponentAsync("RestoreRamDisk", copy);
            Assert.Equal(new byte[] { 1, 2, 3 }, copy.ToArray());
            await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareRestore.OpenAsync(path, 1, "demo", RestoreOperation.Update));
            await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareRestore.OpenAsync(path, 1, "demo", RestoreOperation.Erase, "Demo"));
        }
        finally { File.Delete(path); }
    }
}
