namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Plist;

public static class DeveloperAppList
{
    public const string ServiceName = "com.apple.debugserver.DVTSecureSocketProxy.applist";

    public static async Task<PlistDictionary> ReadAsync(Stream stream, CancellationToken token = default)
    {
        using var output = new MemoryStream();
        var block = new byte[8192];
        const int max = 64 * 1024 * 1024;
        while (output.Length < max)
        {
            int previous = (int)output.Length;
            int n = await stream.ReadAsync(block, token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Incomplete application list.");
            output.Write(block, 0, n);
            int start = Math.Max(0, previous - 7);
            int end = output.GetBuffer().AsSpan(start, (int)output.Length - start).IndexOf("</plist>"u8);
            if (end >= 0) return PlistSerializer.ParseXml(output.GetBuffer().AsSpan(0, start + end + 8)).AsDictionary();
        }
        throw new InvalidDataException("Application list exceeded the plist size limit.");
    }
}
