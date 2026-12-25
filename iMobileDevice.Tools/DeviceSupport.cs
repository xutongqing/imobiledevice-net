namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.Text.RegularExpressions;

internal static class DeviceSupport
{
    internal static string DefaultPath(string? type, string? version, string? build)
    {
        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(version)) throw new InvalidDataException("Missing device product or OS version.");
        foreach (string segment in new[] { type, version, build ?? "" }.Where(s => s.Length != 0))
            if (segment.IndexOfAny(['/', '\\', ':', '\0']) >= 0 || segment is "." or "..") throw new InvalidDataException("Invalid DeviceSupport path component.");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Developer", "Xcode",
            "iOS DeviceSupport", $"{type} {version} ({build})");
    }

    // The system bundle takes an Objective-C block. Keep that ABI and any native failures in a child process.
    private const string Extractor = """
        #include <dlfcn.h>
        #include <stdio.h>
        typedef int (*extract_t)(const char *, const char *, void (^)(unsigned, unsigned));
        int main(int argc, char **argv) {
            if (argc != 3) return 2;
            void *lib = dlopen("/usr/lib/dsc_extractor.bundle", RTLD_LOCAL | RTLD_NOW);
            if (!lib) { fprintf(stderr,"%s\n",dlerror()); return 3; }
            extract_t extract = (extract_t)dlsym(lib,"dyld_shared_cache_extract_dylibs_progress");
            if (!extract) { fprintf(stderr,"%s\n",dlerror()); return 4; }
            return extract(argv[1],argv[2],^(unsigned done, unsigned total) {});
        }
        """;

    internal static bool IsCache(string path) => Regex.IsMatch(Path.GetFileName(path),
        @"^dyld_shared_cache_(arm64e?|x86_64h?)$", RegexOptions.CultureInvariant);

    internal static async Task ExtractAsync(string folder, IEnumerable<string> files, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Extraction requires macOS. Use --cache-only to keep the raw files.");
        var caches = files.Where(IsCache).Distinct().ToArray();
        if (caches.Length == 0) throw new InvalidDataException("No primary dyld shared cache found.");
        var temp = Directory.CreateTempSubdirectory("imobile-dsc-");
        try
        {
            string source = Path.Combine(temp.FullName, "extract.c"), tool = Path.Combine(temp.FullName, "extract");
            await File.WriteAllTextAsync(source, Extractor, token);
            await RunAsync("/usr/bin/xcrun", token, "clang", "-fblocks", source, "-o", tool);
            foreach (string path in caches) await RunAsync(tool, token, path, folder);
            string frameworks = Path.Combine(folder, "System", "Library", "Frameworks");
            if (!Directory.Exists(frameworks) || !Directory.EnumerateFiles(frameworks, "*", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("Extraction did not produce system frameworks.");
        }
        finally { temp.Delete(true); }
    }

    private static async Task RunAsync(string program, CancellationToken token, params string[] args)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"Cannot launch {program}.");
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(true); throw; }
        if (process.ExitCode != 0) throw new IOException($"{program} exited with {process.ExitCode}. Raw caches retained.");
    }
}
