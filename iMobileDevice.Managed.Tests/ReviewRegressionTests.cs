namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Usbmuxd;
using iMobileDevice.Tools;
using Xunit;

public class ReviewRegressionTests
{
    private static readonly UsbmuxdDeviceInfo A = new(1, "AA-01", 0, UsbmuxdConnectionType.Usb);
    private static readonly UsbmuxdDeviceInfo B = new(2, "BB-02", 0, UsbmuxdConnectionType.Usb);

    [Theory]
    [InlineData("lockdown unpair")]
    [InlineData("lockdown recovery")]
    [InlineData("activation deactivate")]
    [InlineData("developer core-device remove-file documents file")]
    [InlineData("developer dvt kill 1234")]
    [InlineData("profile install-wifi-profile WPA2 Fake test")]
    [InlineData("mounter umount-personalized")]
    [InlineData("crash sysdiagnose dir --erase")]
    [InlineData("afc shell")]
    [InlineData("apps afc example")]
    [InlineData("afc webdav")]
    [InlineData("lockdown wifi-connections on")]
    public void WriteRoutesRequireUnambiguousIdentity(string command)
    {
        var argv = command.Split(' ');
        var args = new Arguments(argv);
        Assert.True(DeviceSelection.RequiresUniqueTarget(args));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(args, [A, B]));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(args, [B, A]));
        Assert.Throws<ArgumentException>(() => new Arguments([.. argv, "--udid", "AA01", "--udid", "BB02"]));
        Assert.Equal(B, DeviceSelection.ForDataChange(new([.. argv, "--udid", "bb02"]), [A, B]));
        Assert.Equal(A, DeviceSelection.ForDataChange(args, [A with { ConnectionType = UsbmuxdConnectionType.Network }, A]));
    }

    [Fact]
    public void ForwardingTracksTheOriginalPhoneAcrossHotplug()
    {
        var args = new Arguments(["usbmux", "forward", "1234", "1235"]);
        Assert.Throws<ArgumentException>(() => ForwardCommand.PinTarget(args, [A, B]));
        var select = ForwardCommand.PinTarget(args, [A]);
        Assert.Equal(A, select([A]));
        Assert.Throws<IOException>(() => select([B]));
        var returned = A with { DeviceId = 5, SerialNumber = "aa01" };
        Assert.Equal(returned, select([B, returned]));
    }

    [Fact]
    public void RestoreSourceDoesNotImplicitlySelectTheTarget()
    {
        var restore = new Arguments(["backup2", "restore", "snapshot", "--source", "BB-02"]);
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(restore, [A, B]));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(restore, [B, A]));
        var network = A with { DeviceId = 3, SerialNumber = "aa01", ConnectionType = UsbmuxdConnectionType.Network };
        Assert.Equal(A, DeviceSelection.ForDataChange(restore, [network, A]));
        Assert.Equal(B, DeviceSelection.ForDataChange(new(["backup2", "restore", "dir", "--udid", "bb02"]), [A, B]));
    }

    [Fact]
    public void EraseNeedsOneExplicitMatchingDeviceAndConfirmation()
    {
        Arguments Erase(params string[] options) => new(["backup2", "erase-device", "dir", .. options]);
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(Erase(), [A]));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(Erase("--confirm-erase"), [A, B]));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(Erase("--udid", "aa01"), [A]));
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(Erase("--udid", "aa01", "--udid", "bb02", "--confirm-erase"), [A, B]));
        var confirmed = Erase("--udid", "aa01", "--confirm-erase");
        Assert.Throws<IOException>(() => DeviceSelection.ForDataChange(confirmed, [B]));
        Assert.Equal(A, DeviceSelection.ForDataChange(confirmed, [B, A]));
    }

    [Fact]
    public async Task ControlDeadlineIsRetryableButCallerCancellationStopsTunneld()
    {
        var endpoint = new PairedRemoteEndpoint("::1", 1, "TEST");
        static Task<Stream> Expired(string host, ushort port, CancellationToken token) => Task.FromCanceled<Stream>(token);
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        await Assert.ThrowsAsync<TimeoutException>(() => WirelessTunnel.ConnectControlAsync(endpoint, Expired, deadline.Token, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WirelessTunnel.ConnectControlAsync(endpoint, Expired, deadline.Token, deadline.Token));
    }

    [Theory]
    [InlineData("close", "BSC_sys_close")]
    [InlineData("fcntl", "BSC_sys_fcntl")]
    [InlineData("read", "BSC_read")]
    public void BothSyscallFiltersUseCatalogNamesAndAliases(string name, string canonical)
    {
        var catalog = KdebugEvents.TraceNames().Values.ToHashSet();
        var selected = KdebugEvents.ResolveSyscall(name, catalog);
        Assert.Contains(canonical, selected);
        Assert.Contains(canonical + "_nocancel", selected);
        Assert.Equal(selected, KdebugEvents.ResolveSyscall(canonical[4..], catalog));
        Assert.Throws<ArgumentException>(() => KdebugEvents.ResolveSyscall("not_a_syscall", catalog));
    }
}
