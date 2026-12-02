namespace iMobileDevice.Managed.Tests;

using System.Security.Cryptography;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Collection;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;

[Collection("USB device")]
public class CollectionDeviceTests
{
    [UsbDeviceFact]
    public async Task CollectKnownFileFromPairedUsbDeviceAndVerifyOffline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var mux = new UsbmuxdClient();
        string udid = Environment.GetEnvironmentVariable("IMOBILEDEVICE_UDID") ??
            (await mux.ListDevicesByConnectionTypeAsync(UsbmuxdConnectionType.Usb, token)).Single().SerialNumber;
        string path = $"/collection-test-{Guid.NewGuid():N}";
        var root = Directory.CreateTempSubdirectory("collection-device-");
        byte[] data = RandomNumberGenerator.GetBytes(1024 * 1024 + 1);
        try
        {
            await using (var device = await LockdownClient.ConnectByUdidAsync(udid, mux, UsbmuxdConnectionType.Usb, cancellationToken: token))
            await using (var afc = await AfcClient.ConnectAsync(device, token))
            {
                await afc.WriteAllBytesAsync(path, data, token);
                try
                {
                    var manifest = await DeviceCollection.CollectAsync(new(udid) { AfcPaths = [path] }, root.FullName, token);
                    Assert.Equal("complete", manifest.Status);
                }
                finally
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await afc.RemovePathAsync(path, cleanup.Token);
                }
            }
            Assert.Equal(new VerificationResult("complete", 2, 0), await CollectionBundle.VerifyAsync(root.FullName, cancellationToken: token));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), CollectionBundle.ReadEntries(root.FullName).Single(e => e.Source == path).Sha256);
        }
        finally { root.Delete(recursive: true); }
    }
}
