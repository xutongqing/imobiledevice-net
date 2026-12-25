namespace iMobileDevice.Managed.Services;

using System.Net.Http.Headers;
using System.Text;
using iMobileDevice.Managed.Plist;

internal sealed class SigningRejectedException(string message) : IOException(message);

internal static class AppleSigningService
{
    private static readonly HttpClient SigningClient = new(new HttpClientHandler { AllowAutoRedirect = false });

    internal static async Task<PlistDictionary> RequestAsync(PlistDictionary request, CancellationToken token)
    {
        using var post = new HttpRequestMessage(HttpMethod.Post, "https://gs.apple.com/TSS/controller?action=2");
        post.Content = new ByteArrayContent(PlistSerializer.Serialize(request));
        post.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
        post.Headers.UserAgent.ParseAdd("InetURL/1.0");
        using var response = await SigningClient.SendAsync(post, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        int split = bytes.AsSpan().IndexOf("REQUEST_STRING="u8);
        var fields = Encoding.UTF8.GetString(bytes, 0, split < 0 ? bytes.Length : split).Split('&', StringSplitOptions.RemoveEmptyEntries);
        if (split < 0 || !fields.Contains("MESSAGE=SUCCESS") || !fields.Contains("STATUS=0"))
            throw new SigningRejectedException($"Apple refused the signing request ({fields.FirstOrDefault(x => x.StartsWith("MESSAGE=")) ?? "missing status"}).");
        return PlistSerializer.Parse(bytes.AsSpan(split + "REQUEST_STRING=".Length)).AsDictionary();
    }
}
