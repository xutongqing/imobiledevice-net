namespace iMobileDevice.Managed.Services;

using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using iMobileDevice.Managed.Dvt;

public static class CrashSymbols
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 32 * 1024 * 1024 };

    /// <summary>Resolve selected stacks. Only an explicit server receives build IDs, image IDs and offsets.</summary>
    public static async Task<CrashAnalysis> SymbolicateAsync(this CrashAnalysis analysis, string? symbols = null,
        string? kernelcache = null, string? signatures = null, Uri? server = null, CancellationToken token = default)
    {
        if (signatures != null && kernelcache == null) throw new ArgumentException("--kernel-signatures requires --kernelcache.");
        var frames = analysis.Processes.SelectMany(p => p.Threads).SelectMany(t => t.Frames)
            .Where(f => string.IsNullOrEmpty(f.Symbol)).Distinct().ToArray();
        var resolved = new Dictionary<CrashFrame,string>();
        if (symbols != null)
        {
            var index = new TraceSymbols(symbols);
            foreach (var f in frames.Where(f => !f.Kernel))
                if (index.ResolveCrash(f.ImageId, f.Offset, null) is string name) resolved[f] = name;
        }
        if (kernelcache != null)
        {
            var temp = Directory.CreateTempSubdirectory("imobile-kernel-");
            try
            {
                string file = Path.GetFullPath(kernelcache);
                using (var stream = File.OpenRead(file))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt32() != 0xfeedfacf)
                    {
                        string root = Path.Combine(temp.FullName, "unpacked");
                        await IpswAsync(token, "dec", file, "--output", root);
                        file = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Single();
                    }
                }
                var index = new TraceSymbols(file);
                if (!index.HasImages) throw new InvalidDataException("No Mach-O kernel image with a UUID and executable segment.");
                var names = new SortedList<ulong, string>();
                if (signatures != null)
                {
                    var output = Path.Combine(temp.FullName, "symbols");
                    await IpswAsync(token, "symbolicate", "--signatures", Path.GetFullPath(signatures), "--json", "--output", output, file);
                    foreach (var path in Directory.EnumerateFiles(output, "*.json", SearchOption.AllDirectories))
                    {
                        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, token));
                        foreach (var property in document.RootElement.EnumerateObject())
                            if (ulong.TryParse(property.Name, out ulong address)) names[address] = property.Value.ToString();
                    }
                }
                foreach (var f in frames.Where(f => f.Kernel))
                    if (index.ResolveCrash(f.ImageId, f.Offset, f.UnslidAddress, names) is string name) resolved[f] = name;
            }
            finally { temp.Delete(true); }
        }
        if (server != null)
            await QueryAsync(server, analysis, frames.Where(f => !resolved.ContainsKey(f)).ToArray(), resolved, token);
        return analysis with { Processes = analysis.Processes.Select(p => p with {
            Threads = p.Threads.Select(t => t with {
                Frames = t.Frames.Select(f => resolved.TryGetValue(f, out var name) ? f with { Symbol = name } : f).ToArray()
            }).ToArray()
        }).ToArray() };
    }

    private static async Task IpswAsync(CancellationToken token, params string[] args)
    {
        var info = new ProcessStartInfo("ipsw") { UseShellExecute = false, RedirectStandardOutput = true };
        info.ArgumentList.Add("kernel");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Install ipsw for compressed kernelcaches and signature matching.");
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new IOException($"ipsw kernel {args[0]} failed ({process.ExitCode}).");
        }
        catch { if (!process.HasExited) process.Kill(true); throw; }
    }

    internal static async Task QueryAsync(Uri server, CrashAnalysis analysis, CrashFrame[] frames,
        Dictionary<CrashFrame,string> resolved, CancellationToken token)
    {
        if (!server.IsAbsoluteUri || server.Scheme is not ("http" or "https") ||
            server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0)
            throw new ArgumentException("Expected an HTTP(S) symbol server URL.");
        var grouped = frames.Where(f => f.ImageId != null && f.UnslidAddress == null)
            .GroupBy(f => (f.Kernel, Id: f.ImageId!.Value.ToString("D")));
        var absolute = frames.Where(f => f.UnslidAddress.HasValue).ToArray();
        if (absolute.Length == 0 && !grouped.Any()) return;
        var request = new {
            device = analysis.Product, build = analysis.Build,
            images = grouped.Where(g => !g.Key.Kernel).ToDictionary(g => g.Key.Id, g => g.Select(f => f.Offset)),
            kernel_images = grouped.Where(g => g.Key.Kernel).ToDictionary(g => g.Key.Id, g => g.Select(f => f.Offset)),
            kernel_addresses = absolute.Select(f => f.UnslidAddress!.Value & long.MaxValue),
            kernelcache = (string?)null, shared_cache_addresses = Array.Empty<ulong>(), shared_cache_offsets = Array.Empty<ulong>()
        };
        using var response = await Http.PostAsJsonAsync(server.AbsoluteUri.TrimEnd('/') + "/functions", request, token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = document.RootElement;
        foreach (var group in grouped)
        {
            if (!root.TryGetProperty(group.Key.Kernel ? "kernelcache" : "dsc", out var source) || source.ValueKind != JsonValueKind.Object ||
                !source.TryGetProperty("images", out var lookup) || !lookup.TryGetProperty(group.Key.Id.ToUpperInvariant(), out var image) ||
                !source.TryGetProperty("functions", out var functions) || !functions.TryGetProperty(group.Key.Id, out var results)) continue;
            ulong start = image[1].GetUInt64();
            foreach (var (f, entry) in group.Zip(results.EnumerateArray()))
                if (f.Offset <= ulong.MaxValue - start) Apply(f, start + f.Offset, entry);
        }
        if (absolute.Length > 0 && root.TryGetProperty("kernelcache", out var kc) && kc.ValueKind == JsonValueKind.Object &&
            kc.TryGetProperty("addresses", out var locations))
            foreach (var (f, entry) in absolute.Zip(locations.EnumerateArray()))
                if (entry.ValueKind == JsonValueKind.Array) Apply(f, f.UnslidAddress!.Value & long.MaxValue, entry[1]);

        void Apply(CrashFrame frame, ulong pc, JsonElement function)
        {
            if (function.ValueKind != JsonValueKind.Array || function.GetArrayLength() != 3 ||
                function[2].ValueKind != JsonValueKind.String) return;
            ulong begin = function[0].GetUInt64();
            if (pc >= begin && pc < function[1].GetUInt64()) resolved[frame] = $"{function[2].GetString()} + {pc - begin}";
        }
    }
}
