namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;
using iMobileDevice.Tools;
using Xunit;

public class CommandCoverageTests
{
    [Theory]
    [InlineData("managed-api-parity.md")]
    [InlineData("managed-parity.md")]
    public void CoverageSummariesMatchIndividualEntries(string file)
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, file));
        var rows = lines.Where(l => l.StartsWith("| [`")).Select(l => l.Split('|')).ToArray();
        Assert.NotEmpty(rows);
        Assert.Equal(rows.Length, rows.Select(r => r[1].Split('`')[1]).Distinct().Count());
        int present = rows.Count(r => r[^4].Trim() == "已有");
        int partial = rows.Count(r => r[^4].Trim() == "部分");
        int missing = rows.Count(r => r[^4].Trim() == "待实现");
        Assert.Equal(rows.Length, present + partial + missing);
        if (file == "managed-api-parity.md")
            Assert.Contains(lines, l => l.StartsWith($"当前 {rows.Length} 项中有 {present} 项已提供对应接口，{partial} 项部分覆盖"));
        else Assert.Contains($"| {present} | {partial} | {missing} | {rows.Length} |", lines);
    }

    [Fact]
    public void EveryImplementedRowResolvesToItsOwnCommand()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "managed-parity.md"))
            .Where(s => s.StartsWith("| [`") && !s.Contains("| 待实现 |")).Select(s => s.Split('`')[1]).ToArray();
        Assert.Equal(rows.Order(), Arguments.Commands.Keys.Order());
        foreach (string name in rows)
        {
            var argv = name.Split(' ').Concat(Arguments.Commands[name].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(x => !x.StartsWith("--") && !x.StartsWith('[')).Select(_ => "value"));
            Assert.Equal(name, new Arguments(argv.ToArray()).Command);
        }
    }

    [Theory]
    [InlineData("profile erase-device")]
    [InlineData("backup2 erase-device directory")]
    public void BothEraseRoutesRequireExplicitConfirmationAndSelection(string command)
    {
        UsbmuxdDeviceInfo[] devices = [new(1, "a", 1, UsbmuxdConnectionType.Usb)];
        var args = new Arguments(command.Split(' '));
        Assert.True(DeviceSelection.RequiresUniqueTarget(args));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(args, devices));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(new([..command.Split(' '), "--udid", "a"]), devices));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(new([..command.Split(' '), "--confirm-erase"]), devices));
        Assert.Same(devices[0], DeviceSelection.ForDataChange(new([..command.Split(' '), "--confirm-erase", "--udid", "a"]), devices));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/Documents/.")]
    [InlineData("/Documents/../Library")]
    [InlineData("\0")]
    [InlineData("dir\\..\\")]
    public void CannotRemoveContainerRootOrTraverse(string input) =>
        Assert.Throws<ArgumentException>(() => FileCommands.RemotePath(input, true, true));

    [Fact]
    public void AppDocumentsPathsAndLogs()
    {
        Assert.Equal("/Documents/sub/file", FileCommands.RemotePath("/Documents/sub/file", true, true));
        Assert.Equal("/Documents/sub/file", FileCommands.RemotePath("sub/file", true, false));
        var match = TraceProfileCommands.LineFilter(new(["syslog", "live", "-m", "Foo", "--regex", "bar[0-9]", "--invert-match", "baz"]));
        Assert.True(match("Foo bar7"));
        Assert.False(match("Foo bar7 baz"));
        Assert.False(match("Foo bar"));
    }

    [Fact]
    public async Task WiFiDiagnosticsFallsBackToInterfaceClass()
    {
        var stream = await Script.RepliesAsync(new() { ["Status"] = "Success" }, new() { ["Status"] = "Success" });
        await using var service = new DiagnosticsRelayClient(stream);
        await ServiceCommands.DiagnosticsAsync(new(["diagnostics", "battery", "wifi"]), service, default);
        Assert.Equal("AppleBCMWLANSkywalkInterface", stream.Sent[0].GetString("EntryName"));
        Assert.Equal("IO80211Interface", stream.Sent[1].GetString("EntryClass"));
    }

    [Fact]
    public async Task ProfileStoreAndCloudConfigurationUseTheRequestedParameters()
    {
        var stream = await Script.RepliesAsync(new() { ["Status"] = "Acknowledged" }, new() { ["Status"] = "Acknowledged" });
        await using var service = new MobileConfigClient(stream);
        var temp = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(temp, [1, 2]);
            await ServiceCommands.ProfileAsync(new(["profile", "store", temp]), service, null, default);
            await ServiceCommands.ProfileAsync(new(["profile", "download-cloud-configuration", "--username=test"]), service, null, default);
            Assert.Equal("PostSetupInstallation", stream.Sent[0].GetString("Purpose"));
            Assert.Equal(new byte[] { 1, 2 }, stream.Sent[0].GetData("ProfileData"));
            Assert.Equal("test", stream.Sent[1].GetString("MDMUsername"));
            await Assert.ThrowsAsync<ArgumentException>(() => ServiceCommands.ProfileAsync(new(["profile", "clear-passcode", temp]), service, null, default));
            Assert.Equal(2, stream.Sent.Count);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class Script(byte[] input) : MemoryStream(input)
{
    public List<PlistDictionary> Sent { get; } = [];
    public static async Task<Script> RepliesAsync(params PlistDictionary[] frames)
    {
        using var data = new MemoryStream();
        var wire = new PlistServiceWire(data);
        foreach (var frame in frames) await wire.SendAsync(frame, default);
        return new Script(data.ToArray());
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Sent.Add(PlistSerializer.Parse(buffer[4..].ToArray()).AsDictionary());
        return ValueTask.CompletedTask;
    }
}
