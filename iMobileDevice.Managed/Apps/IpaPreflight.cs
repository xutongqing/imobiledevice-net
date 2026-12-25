namespace iMobileDevice.Managed.Apps;

using System.Buffers.Binary;
using System.IO.Compression;
using iMobileDevice.Managed.Plist;

/// <summary>Avoid creating an iOS placeholder for an obviously unsigned local IPA.
/// Signature validity and provisioning are still decided by the device.</summary>
internal static class IpaPreflight
{
    internal static void CheckFile(string path)
    {
        if (!path.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)) return;
        using var zip = ZipFile.OpenRead(path);
        CheckArchive(zip);
    }

    internal static void CheckArchive(ZipArchive zip)
    {
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.Split('/') is not ["Payload", var app, "Info.plist"] ||
                !app.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || entry.Length is <= 0 or > 1024 * 1024) continue;
            string root = $"Payload/{app}/";
            if (zip.GetEntry(root + "_CodeSignature/CodeResources") != null) continue;
            byte[] data = new byte[entry.Length];
            using (var input = entry.Open()) input.ReadExactly(data);
            PlistDictionary? info;
            try { info = PlistSerializer.Parse(data) as PlistDictionary; }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException or FormatException) { continue; }
            if (info?.GetString("CFBundleExecutable") is not { Length: > 0 } name ||
                name.Contains('/') || zip.GetEntry(root + name) is not { Length: >= 32 } executable) continue;
            using var binary = executable.Open();
            if (IsUnsignedExecutable(binary))
                throw new AppsException("Unsigned IPA. Sign the app in Xcode with a provisioning profile for this device before installing.", "UnsignedPackage");
        }
    }

    // Limit inspection to a well-formed, thin, little-endian 64-bit Mach-O executable.
    // Universal binaries and other layouts go through the device's normal validation.
    internal static bool IsUnsignedExecutable(Stream binary)
    {
        Span<byte> header = stackalloc byte[32];
        binary.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0xfeedfacf ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 2) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
        if (size > 1024 * 1024 || count > size / 8) return false;
        byte[] commands = new byte[size];
        binary.ReadExactly(commands);
        var remaining = commands.AsSpan();
        for (int i = 0; i < count; i++)
        {
            if (remaining.Length < 8) return false;
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(remaining);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(remaining[4..]);
            if (length < 8 || length > remaining.Length || kind == 0x1d /* LC_CODE_SIGNATURE */) return false;
            remaining = remaining[(int)length..];
        }
        return remaining.IsEmpty;
    }
}
