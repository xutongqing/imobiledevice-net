namespace iMobileDevice.Managed.Dvt;

using System.Globalization;
using System.Text.RegularExpressions;

internal sealed class ActivityFormat
{
    private static readonly Regex Conversion = new(
        @"%(?:\{(?<type>[^}]{0,256})\})?(?<flags>[-+#0' ]*)(?<width>\d*|\*)(?:\.(?<precision>\d*|\*))?(?<size>hh|ll|[hlztjqL])?(?<op>[a-zA-Z@%])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly string[] TcpStates = ["CLOSED", "LISTEN", "SYN_SENT", "SYN_RECEIVED", "ESTABLISHED", "CLOSE_WAIT",
        "FIN_WAIT_1", "CLOSING", "LAST_ACK", "FIN_WAIT_2", "TIME_WAIT"];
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
        if (spec["precision"].Success && spec["precision"].Length == 0) precision = 0;
        string? kind = spec["type"].Value.Split(',', StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part is not ("public" or "private" or "sensitive" or ""));
        string prefix = "", text;
        bool numeric = true;
        if (value is ulong n)
        {
            if (kind == "network:tcp_state" && n < (ulong)TcpStates.Length) return TcpStates[n];
            if (kind == "network:tcp_flags") return "[" + new string("FSRP.UEC".Where((_, i) => (n & (1ul << i)) != 0).ToArray()) + "]";
            if (kind == "mdns:dn_hash")
            {
                Span<byte> hash = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hash, (uint)n);
                return "<dn:" + Convert.ToBase64String(hash).TrimEnd('=') + ">";
            }
            if (kind == "mdns:yesno" && n <= 1) return n == 0 ? "no" : "yes";
            if (kind == "mdns:addrmv" && n == 1) return "add";
            if (kind == "mdns:nreason" && n is 1 or 3) return n == 1 ? "no-data" : "query-suppressed";
            if (kind == "mdns:rrtype") return n switch
            {
                1 => "A", 2 => "NS", 5 => "CNAME", 6 => "SOA", 12 => "PTR", 15 => "MX", 16 => "TXT", 28 => "AAAA",
                33 => "SRV", 64 => "SVCB", 65 => "HTTPS", _ => n.ToString(inv)
            };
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
            int bits = op == "c" ? 8 : spec["size"].Value switch { "hh" => 8, "h" => 16, "" when op != "p" => 32, _ => 64 };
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
            if (op is "e" or "E") text = Regex.Replace(text, @"([eE][+-])0(\d\d)$", "$1$2");
            precision = -1;
        }
        else
        {
            numeric = false;
            text = Fallback();
            if (type == "data" && kind is "uuid" or "uuid_t" && Guid.TryParseExact(text, "N", out var uuid))
                return uuid.ToString("D").ToUpperInvariant();
            if (type == "string" && kind == "location:escape_only")
                return System.Text.Json.JsonSerializer.Serialize(text, new System.Text.Json.JsonSerializerOptions
                    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Replace("/", "\\/");
            if (op == "s" && precision >= 0 && precision < text.Length) text = text[..precision];
            if (op == "@" && text.Length == 0) text = "(null)";
        }
        if (flags.Contains('-')) return (prefix + text).PadRight(width);
        if (numeric && flags.Contains('0') && precision < 0) return prefix + text.PadLeft(Math.Max(0, width - prefix.Length), '0');
        return (prefix + text).PadLeft(width);
    }
}
