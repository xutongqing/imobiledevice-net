namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Tools;
using Xunit;

public class RecoveryWorkflowTests
{
    [Fact]
    public void KisEnumerationAndVdmSelectionRequireMatchingApplePeer()
    {
        var phone = new PlistDictionary { ["idVendor"] = 0x05ac, ["idProduct"] = 0x1881, ["USB Serial Number"] = "CPID:8010 ECID:00FA IBFL:04" };
        var root = new PlistArray { new PlistDictionary { ["IORegistryEntryChildren"] = new PlistArray { phone } } };
        Assert.Equal(250ul, Assert.Single(MacRecovery.Devices(root)).Ecid);
        phone["idVendor"] = 0xab;
        Assert.Empty(MacRecovery.Devices(root));
        var usb = new PlistDictionary { ["IOObjectClass"] = "IOPortTransportStateUSB2",
            ["Metadata"] = new PlistDictionary { ["Vendor ID"] = 0x05ac, ["Serial Number"] = "00000000-00000000000000fa" } };
        var pd = new PlistDictionary { ["IOObjectClass"] = "IOPortTransportComponentCCUSBPDSOP", ["Vendor ID"] = 0x05ac };
        var port = new PlistDictionary { ["IOObjectClass"] = "AppleHPMInterfaceType10", ["IORegistryEntryChildren"] = new PlistArray { usb, pd } };
        var hpm = new PlistArray { new PlistDictionary { ["RID"] = 0, ["IORegistryEntryChildren"] = new PlistArray { port } } };
        Assert.True(MacRecovery.MatchesPowerPort(hpm, 250));
        Assert.False(MacRecovery.MatchesPowerPort(hpm, 251));
        pd["Vendor ID"] = 1;
        Assert.False(MacRecovery.MatchesPowerPort(hpm, 250));
    }

    [Fact]
    public async Task MacRegistryCanBeParsedWithoutOpeningADevice()
    {
        if (OperatingSystem.IsMacOS()) await MacRecovery.ListAsync(default);
    }

    [Fact]
    public void FirmwareCommandPinsChipAndRejectsUnrequestedErase()
    {
        var identity = new PlistDictionary { ["Info"] = new PlistDictionary { ["Variant"] = "Demo Update", ["RestoreBehavior"] = "Update" } };
        var args = new Arguments(["restore", "ramdisk", "--variant", "Demo Update"]);
        var cmd = RecoveryCommands.FirmwareCommand(args, "test", 0xfa, identity, "device.ipsw");
        Assert.Equal(new[] { "--ecid", "0xFA", "--no-restore", "--variant", "Demo Update", Path.GetFullPath("device.ipsw") }, cmd.ArgumentList);
        Assert.False(cmd.UseShellExecute);
        identity.GetDictionary("Info")!["RestoreBehavior"] = "Erase";
        Assert.Throws<InvalidDataException>(() => RecoveryCommands.FirmwareCommand(args, "test", 250, identity, "a"));
        Assert.Throws<InvalidDataException>(() => RecoveryCommands.FirmwareCommand(new(["restore", "update"]), "test", 250, identity, "a"));
        Assert.Contains("--erase", RecoveryCommands.FirmwareCommand(new(["restore", "update", "--erase"]), "test", 250, identity, "a").ArgumentList);
    }

    [Fact]
    public void PreflightAddsBasebandAndEuiccWithoutMutatingManifest()
    {
        var modem = new PlistDictionary { ["Info"] = new PlistDictionary(), ["PSI-PartialDigest"] = new byte[] { 1 }, ["PSI2-PartialDigest"] = new byte[] { 2 } };
        var identity = new PlistDictionary { ["Info"] = new PlistDictionary(), ["Manifest"] = new PlistDictionary {
            ["BasebandFirmware"] = modem, ["eUICC,Main"] = new PlistDictionary { ["Digest"] = new byte[] { 3 } } } };
        var values = new PlistDictionary { ["UniqueChipID"] = 42, ["ApNonce"] = new byte[] { 7 }, ["FirmwarePreflightInfo"] = new PlistDictionary {
            ["ChipID"] = 0x68, ["ChipSerialNo"] = new byte[] { 9 }, ["CertID"] = 0x26F3FACC,
            ["EUICCChipID"] = 5, ["EUICCMainNonce"] = new byte[] { 4 } } };
        var request = FirmwareSigning.BuildRequest(values, identity);
        Assert.Equal(42ul, request.GetUInt64("ApECID"));
        Assert.Equal(new byte[] { 7 }, request.GetData("ApNonce"));
        Assert.Equal(new byte[] { 9 }, request.GetData("BbSNUM"));
        Assert.False(request.GetDictionary("BasebandFirmware")!.ContainsKey("PSI2-PartialDigest"));
        Assert.True(modem.ContainsKey("PSI2-PartialDigest"));
        Assert.True(request.GetBoolean("@eUICC,Ticket"));
        Assert.Equal(new byte[] { 4 }, request.GetDictionary("eUICC,Main")!.GetData("Nonce"));
    }

    [Fact]
    public void RejectsTruncatedAndChainedConsoleCommands()
    {
        RecoveryDevice.ValidateCommand("getenv build-version");
        Assert.Throws<ArgumentException>(() => RecoveryDevice.ValidateCommand("version\nhelp"));
        Assert.Throws<ArgumentException>(() => RecoveryDevice.ValidateCommand("version\0"));
        Assert.Throws<ArgumentException>(() => RecoveryDevice.ValidateCommand(new string('a', 256)));
    }
}
