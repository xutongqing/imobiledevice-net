namespace iMobileDevice.Managed.Dvt;

using System.Globalization;
using System.Text.RegularExpressions;

internal sealed class ActivityFormat
{
    private static readonly Regex Conversion = new(
        @"%(?:\{(?<type>[^}]{0,256})\})?(?<flags>[-+#0 ]*)(?<width>\d*|\*)(?:\.(?<precision>\d*|\*))?(?<size>hh|ll|[hlztj])?(?<op>[diuoxXpcfFeEgGs@%])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly Match[] formats;
    private int index;

    public ActivityFormat(string format, int count)
    {
        formats = Conversion.Matches(format).Where(m => m.Groups["op"].Value != "%").ToArray();
        if (count > formats.Length) formats = [];
        if (formats.Length > count)
        {
            var filtered = formats.Where(m => !m.Value.Contains("signpost.description:begin_time") &&
                !m.Value.Contains("signpost.description:end_time")).ToArray();
            if (filtered.Length == count) formats = filtered;
        }
    }

    public string Render(string type, object? value)
    {
        var spec = index < formats.Length ? formats[index++].Groups : null;
        if (value == null) return "<private>";
        var inv = CultureInfo.InvariantCulture;
        string Fallback() => value is ulong hex && (type.Contains("hex") || type == "address")
            ? $"0x{hex:x}" : Convert.ToString(value, inv) ?? "";
        if (spec == null) return Fallback();
        string flags = spec["flags"].Value, op = spec["op"].Value;
        int Limit(string key, int fallback) => int.TryParse(spec[key].Value, out int n) ? Math.Min(512, n) : fallback;
        int width = Limit("width", 0), precision = Limit("precision", -1);
        string prefix = "", text;
        bool numeric = true;
        if (value is ulong n)
        {
            string kind = spec["type"].Value.Split(',').Last().Trim();
            if (kind == "bool") return n != 0 ? "true" : "false";
            if (kind == "BOOL") return n != 0 ? "YES" : "NO";
            if (kind == "network:in_addr") return new System.Net.IPAddress((uint)n).ToString();
            if (kind is "errno" or "darwin.errno")
            {
                var error = n switch { 0 => "Undefined error: 0", 1 => "Operation not permitted", 2 => "No such file or directory",
                    9 => "Bad file descriptor", 13 => "Permission denied", 22 => "Invalid argument", 60 => "Operation timed out",
                    61 => "Connection refused", _ => $"Unknown error: {n}" };
                return $"[{n}: {error}]";
            }
            int bits = spec["size"].Value switch { "hh" => 8, "h" => 16, "" when op != "p" => 32, _ => 64 };
            if (bits < 64) n &= (1ul << bits) - 1;
            if (op is "d" or "i")
            {
                if ((n & (1ul << (bits - 1))) != 0)
                {
                    prefix = "-";
                    n = bits == 64 ? unchecked(0ul - n) : (1ul << bits) - n;
                }
                else prefix = flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : "";
            }
            if (op == "p" || flags.Contains('#') && n != 0 && op is "x" or "X")
                prefix = op == "X" ? "0X" : "0x";
            text = op switch
            {
                "x" or "X" => n.ToString(op, inv), "p" => n.ToString("x", inv),
                "o" => Convert.ToString(unchecked((long)n), 8), "c" => ((char)n).ToString(),
                "d" or "i" or "u" => n.ToString(inv), _ => Fallback()
            };
            if (precision == 0 && n == 0 && op != "c") text = "";
            if (precision > 0 && op != "c") text = text.PadLeft(precision, '0');
            if (op == "o" && flags.Contains('#') && !text.StartsWith('0')) prefix = "0";
        }
        else if (value is double number && op is "f" or "F" or "e" or "E" or "g" or "G")
        {
            prefix = double.IsNegative(number) ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : "";
            text = Math.Abs(number).ToString(op + (precision < 0 ? 6 : precision), inv);
            precision = -1;
        }
        else
        {
            numeric = false;
            text = Fallback();
            if (op == "s" && precision >= 0 && precision < text.Length) text = text[..precision];
            if (op == "@" && text.Length == 0) text = "(null)";
        }
        if (flags.Contains('-')) return (prefix + text).PadRight(width);
        if (numeric && flags.Contains('0') && precision < 0) return prefix + text.PadLeft(Math.Max(0, width - prefix.Length), '0');
        return (prefix + text).PadLeft(width);
    }
}
