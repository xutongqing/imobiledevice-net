namespace iMobileDevice.Tools;

using System.Globalization;
using System.IO.Compression;

/// <summary>Unicode canonical names and control aliases, loaded only for Python \N escapes.</summary>
internal sealed class UnicodeNames
{
    private static readonly Lazy<UnicodeNames> Database = new(() => new UnicodeNames());
    private readonly Dictionary<string, int> names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Prefix, int First, int Last)> ranges = [];

    private UnicodeNames()
    {
        using var source = typeof(UnicodeNames).Assembly.GetManifestResourceStream("UnicodeNames.gz")
            ?? throw new InvalidDataException("Missing Unicode character name table.");
        using var compressed = new GZipStream(source, CompressionMode.Decompress);
        using var reader = new StreamReader(compressed);
        while (reader.ReadLine() is { } line)
        {
            int split = line.IndexOf(';');
            string code = line[..split], name = line[(split + 1)..];
            if (name.EndsWith('*'))
            {
                var limits = code.Split("..", StringSplitOptions.None);
                ranges.Add((name[..^1], Hex(limits[0]), Hex(limits[^1])));
            }
            else names.Add(name, Hex(code));
        }
    }

    private static int Hex(string code) => int.Parse(code, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    internal static string Resolve(string name)
    {
        var db = Database.Value;
        bool hangul = name.StartsWith("HANGUL SYLLABLE ", StringComparison.OrdinalIgnoreCase);
        if (db.names.TryGetValue(name, out int scalar) && (!hangul || name == name.ToUpperInvariant()))
            return char.ConvertFromUtf32(scalar);
        foreach (var (prefix, first, last) in db.ranges)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var digits = name.AsSpan(prefix.Length);
            if (int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out scalar) &&
                scalar >= first && scalar <= last && digits.SequenceEqual(scalar.ToString("X4", CultureInfo.InvariantCulture)))
                return char.ConvertFromUtf32(scalar);
        }
        throw new FormatException($"Unknown Unicode character name '{name}'.");
    }
}
