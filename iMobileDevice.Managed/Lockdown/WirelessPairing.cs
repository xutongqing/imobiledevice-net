namespace iMobileDevice.Managed.Lockdown;

using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

public sealed record WirelessPairingOptions(IWirelessPairingCrypto Crypto, Func<CancellationToken, Task<string>> ReadPin);

public sealed partial class LockdownClient
{
    /// <summary>Pairs with a wireless Lockdown endpoint using the PIN displayed by the device and saves the resulting host record.</summary>
    public async Task<PairRecord> PairWirelessAsync(IWirelessPairingCrypto crypto, Func<CancellationToken, Task<string>> readPin,
        string? recordsDirectory = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(readPin);
        if (networkHost == null || SessionId != null) throw new InvalidOperationException("Use an unpaired wireless Lockdown connection.");
        string directory = recordsDirectory ?? RemotePairingRecords.DefaultFolder();
        BackupStorage.CreatePrivateDirectory(directory);
        // TCP Lockdown uses this identifier when a usbmuxd host identity is not involved.
        const string systemBuid = "30142955-444094379208051516";
        await ioLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            async Task<Dictionary<byte, byte[]>> Step(byte state, params (byte, byte[])[] fields)
            {
                var reply = await RequestLockedAsync(new PlistDictionary
                {
                    ["Request"] = "CUPairingCreate", ["Flags"] = state == 1 ? 1 : 0, ["ProtocolVersion"] = 2,
                    ["Payload"] = PairingWire.Tlv([.. fields, (6, [state])])
                }, token).ConfigureAwait(false);
                var response = PairingWire.ReadTlv(reply.GetDictionary("ExtendedResponse")?.GetData("Payload")
                    ?? throw new InvalidDataException("Missing CU Pair-Setup reply."));
                if (response.TryGetValue(7, out var error)) throw new LockdownException($"Device rejected wireless pairing (code {Convert.ToHexString(error)}).");
                if (!response.TryGetValue(6, out var step) || step.Length != 1 || step[0] != state + 1)
                    throw new InvalidDataException("Unexpected CU Pair-Setup state.");
                return response;
            }

            var challenge = await Step(1, (0, [0])).ConfigureAwait(false);
            var pin = await readPin(token).ConfigureAwait(false);
            using var setup = crypto.Begin(pin, challenge[2], challenge[3]);
            var verified = await Step(3, (3, setup.PublicKey), (4, setup.Proof)).ConfigureAwait(false);
            setup.Verify(verified[4]);
            byte[] controller = Encoding.UTF8.GetBytes(systemBuid);
            byte[] prefix = setup.Derive("Pair-Setup-Controller-Sign-Salt", "Pair-Setup-Controller-Sign-Info");
            (byte[] publicKey, byte[] signature) signed;
            try { signed = crypto.SignController(prefix, controller); }
            finally { CryptographicOperations.ZeroMemory(prefix); }
            byte[] mac = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetPhysicalAddress().GetAddressBytes()).FirstOrDefault(b => b.Length == 6) ?? RandomNumberGenerator.GetBytes(6);
            byte[] info = PairingWire.PackInfo(("accountID", systemBuid), ("model", "computer-model"), ("name", Dns.GetHostName()), ("mac", mac));
            byte[] acl = PairingWire.PackInfo(("com.apple.ScreenCapture", true), ("com.apple.developer", true));
            byte[] host = PairingWire.Tlv((1, controller), (3, signed.publicKey), (10, signed.signature), (18, acl), (17, info));
            using var exchange = setup.Cipher("Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");
            byte[] encrypted = PairingWire.Encrypt(exchange, "\0\0\0\0PS-Msg05"u8.ToArray(), host);
            var peer = await Step(5, (5, encrypted)).ConfigureAwait(false);
            PairingWire.Decrypt(exchange, "\0\0\0\0PS-Msg06"u8.ToArray(), peer[5]);

            using var write = setup.Cipher("WriteKeySaltMDLD", "WriteKeyInfoMDLD");
            using var read = setup.Cipher("ReadKeySaltMDLD", "ReadKeyInfoMDLD");
            async Task<PlistDictionary> Exchange(string name, PlistDictionary payload)
            {
                byte[] nonce = RandomNumberGenerator.GetBytes(12);
                var reply = await RequestLockedAsync(new PlistDictionary {
                    ["Request"] = name, ["Payload"] = PairingWire.Encrypt(write, nonce, PlistSerializer.WriteBinary(payload)),
                    ["Nonce"] = nonce, ["ProtocolVersion"] = 2
                }, token).ConfigureAwait(false);
                if (reply.GetData("Nonce") is not { Length: >= 12 } responseNonce || reply.GetData("Payload") is not byte[] data)
                    throw new InvalidDataException("Incomplete CU reply.");
                var decoded = PlistSerializer.Parse(PairingWire.Decrypt(read, responseNonce[..12], data)).AsDictionary();
                if (decoded.GetString("Error") is { } reason) throw new LockdownException($"CU {name} failed: {reason}", reason);
                return decoded;
            }

            var key = (await Exchange("GetValueCU", new() { ["Key"] = "DevicePublicKey" }).ConfigureAwait(false)).GetData("Value")
                ?? throw new InvalidDataException("Device did not provide its lockdown public key.");
            var wifi = (await Exchange("GetValueCU", new() { ["Key"] = "WiFiAddress" }).ConfigureAwait(false)).GetString("Value");
            var record = PairRecord.GenerateForDevice(key, Guid.NewGuid().ToString().ToUpperInvariant(), systemBuid, wifi);
            var publicRecord = record.ToPlist(false);
            publicRecord.Remove("WiFiMACAddress");
            var paired = await Exchange("PairCU", new()
            {
                ["PairRecord"] = publicRecord, ["PairingOptions"] = new PlistDictionary { ["ExtendedPairingErrors"] = true }
            }).ConfigureAwait(false);
            var udid = paired.GetString("UDID") ?? (device.SerialNumber != networkHost ? device.SerialNumber : null)
                ?? throw new InvalidDataException("Accepted wireless pairing without a device identifier.");
            if (device.SerialNumber != networkHost && !string.Equals(device.SerialNumber, udid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("PairCU returned a different device identifier.");
            device = device with { SerialNumber = udid };
            var saved = record.ToPlist();
            if (paired.GetData("EscrowBag") is byte[] escrow) saved["EscrowBag"] = escrow;
            PairRecord = PairRecord.FromPlist(saved);
            // Pairing has committed. Preserve the accepted credentials even if the caller was cancelled.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                BackupStorage.ValidateIdentifier(udid);
                await PairRecord.WriteFileAsync(BackupStorage.Resolve(directory, udid + ".plist"), PlistSerializer.WriteXml(saved), deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { throw new PairRecordSaveException(device, PairRecord, ex, "the wireless pairing records directory"); }
            return PairRecord;
        }
        finally { ioLock.Release(); }
    }
}
