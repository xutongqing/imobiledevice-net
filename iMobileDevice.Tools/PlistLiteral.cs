namespace iMobileDevice.Tools;

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Plist;

/// <summary>Reads Python scalar and container literals accepted by the property-list protocol.</summary>
internal sealed class PlistLiteral
{
    private readonly string input;
    private int at;
    private readonly bool allowNone;
    private PlistLiteral(string input, bool allowNone) { this.input = input; this.allowNone = allowNone; }
    private char Current => at < input.Length ? input[at] : '\0';
    private FormatException Error(string reason) => new($"{reason} at offset {at}.");
    private void Skip()
    {
        while (at < input.Length)
        {
            if (char.IsWhiteSpace(Current)) { at++; continue; }
            if (Current != '#') break;
            while (at < input.Length && Current != '\n') at++;
        }
    }
    private bool Eat(char symbol) { Skip(); if (Current != symbol) return false; at++; return true; }
    internal static PlistNode Parse(string text) => Parse(text, false);
    internal static object? ParseArchived(string text) => ArchivedValue(Parse(text, true));

    // None is valid in an NSKeyedArchive, while a Lockdown property list cannot represent it.
    private static object? ArchivedValue(PlistNode value) => value switch
    {
        PlistUid => null,
        PlistArray a => a.Select(ArchivedValue).ToArray(),
        PlistDictionary d => d.ToDictionary(p => p.Key, p => ArchivedValue(p.Value)),
        _ => DeviceCommands.Value(value),
    };

    private static PlistNode Parse(string text, bool allowNone)
    {
        var parser = new PlistLiteral(text, allowNone);
        var result = parser.Value(0);
        if (parser.Eat(','))
        {
            var tuple = new PlistArray { result };
            parser.Skip();
            while (parser.at < text.Length)
            {
                tuple.Add(parser.Value(0));
                if (!parser.Eat(',')) break;
                parser.Skip();
            }
            result = tuple;
        }
        parser.Skip();
        if (parser.at != text.Length) throw parser.Error("Unexpected trailing input");
        return result;
    }
    private PlistNode Value(int depth)
    {
        Skip();
        if (depth > 128) throw Error("Literal nesting is too deep");
        if (Eat('{'))
        {
            var map = new PlistDictionary();
            if (Eat('}')) return map;
            do
            {
                if (Value(depth + 1) is not PlistString key || !Eat(':')) throw Error("Expected a string dictionary key and ':'");
                map[key.Value] = Value(depth + 1);
            } while (Eat(',') && Peek() != '}');
            if (!Eat('}')) throw Error("Expected '}'");
            return map;
        }
        if (Current is '[' or '(')
        {
            char end = input[at++] == '[' ? ']' : ')';
            var items = new PlistArray();
            if (Eat(end)) return items;
            items.Add(Value(depth + 1));
            if (end == ')' && Eat(end)) return items[0];
            while (Eat(',') && Peek() != end) items.Add(Value(depth + 1));
            if (!Eat(end)) throw Error($"Expected '{end}'");
            return items;
        }
        if (StringStart())
        {
            var (content, bytes) = String();
            var joined = new StringBuilder(content);
            while (StringStart())
            {
                var next = String();
                if (next.Bytes != bytes) throw Error("Cannot mix text and byte strings");
                joined.Append(next.Content);
            }
            return bytes ? new PlistData(Encoding.Latin1.GetBytes(joined.ToString())) : new PlistString(joined.ToString());
        }
        if (input.AsSpan(at).StartsWith("True")) { at += 4; return true; }
        if (input.AsSpan(at).StartsWith("False")) { at += 5; return false; }
        if (allowNone && input.AsSpan(at).StartsWith("None")) { at += 4; return new PlistUid(0); }
        return Number();
    }
    private char Peek() { Skip(); return Current; }

    private bool StringStart()
    {
        Skip();
        int i = at;
        while (i < input.Length && i - at < 2 && "bruBRU".Contains(input[i])) i++;
        return i < input.Length && input[i] is '\'' or '"';
    }
    private (string Content, bool Bytes) String()
    {
        int start = at;
        while (Current is not ('\'' or '"')) at++;
        string prefix = input[start..at].ToLowerInvariant();
        if (prefix is not ("" or "r" or "b" or "br" or "rb" or "u")) throw Error("Invalid string prefix");
        bool raw = prefix.Contains('r'), bytes = prefix.Contains('b');
        char quote = input[at++];
        bool triple = at + 1 < input.Length && input[at] == quote && input[at + 1] == quote;
        if (triple) at += 2;
        var text = new StringBuilder();
        while (at < input.Length)
        {
            char c = input[at++];
            if (c == quote && (!triple || (at + 1 < input.Length && input[at] == quote && input[at + 1] == quote)))
            {
                if (triple) at += 2;
                return (text.ToString(), bytes);
            }
            if (!triple && c is '\n' or '\r') throw Error("Unescaped newline");
            if (bytes && c > 127) throw Error("Non-ASCII byte literal");
            if (c != '\\') { text.Append(c); continue; }
            if (at == input.Length) throw Error("Incomplete escape");
            c = input[at++];
            if (raw) { text.Append('\\').Append(c); continue; }
            if (c == '\n') continue;
            if (c is >= '0' and <= '7')
            {
                int n = c - '0';
                for (int j = 1; j < 3 && Current is >= '0' and <= '7'; j++) n = (n << 3) + input[at++] - '0';
                text.Append((char)(bytes ? n & 255 : n)); continue;
            }
            if (c == 'x' || (!bytes && c is 'u' or 'U'))
            {
                int digits = c == 'x' ? 2 : c == 'u' ? 4 : 8;
                if (at + digits > input.Length || !uint.TryParse(input.AsSpan(at, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint scalar) ||
                    scalar > 0x10ffff) throw Error("Invalid hex escape");
                at += digits;
                if (scalar <= char.MaxValue) text.Append((char)scalar); else text.Append(char.ConvertFromUtf32((int)scalar));
                continue;
            }
            if (!bytes && c == 'N')
            {
                if (Current != '{') throw Error("Expected a Unicode character name in braces");
                int end = input.IndexOf('}', at + 1);
                if (end < 0) throw Error("Unterminated Unicode character name");
                text.Append(UnicodeNames.Resolve(input[(at + 1)..end]));
                at = end + 1;
                continue;
            }
            switch (c)
            {
                case '\\': case '\'': case '"': text.Append(c); break;
                case 'n': text.Append('\n'); break;
                case 'r': text.Append('\r'); break;
                case 't': text.Append('\t'); break;
                case 'b': text.Append('\b'); break;
                case 'f': text.Append('\f'); break;
                case 'a': text.Append('\a'); break;
                case 'v': text.Append('\v'); break;
                default: text.Append('\\').Append(c); break;
            }
        }
        throw Error("Unterminated string");
    }

    private static readonly Regex Numeric = new(@"\G(?:0[xX](?:_?[a-fA-F0-9])+|0[oO](?:_?[0-7])+|0[bB](?:_?[01])+|(?:[0-9](?:_?[0-9])*(?:\.(?:[0-9](?:_?[0-9])*)?)?|\.[0-9](?:_?[0-9])*)(?:[eE][+-]?[0-9](?:_?[0-9])*)?)", RegexOptions.CultureInvariant);
    private PlistNode Number()
    {
        bool negative = Current == '-';
        if (Current is '+' or '-') { at++; Skip(); }
        var match = Numeric.Match(input, at);
        if (!match.Success) throw Error("Expected a property-list literal");
        string s = match.Value.Replace("_", "").ToLowerInvariant();
        at += match.Length;
        int radix = s.StartsWith("0x") ? 16 : s.StartsWith("0o") ? 8 : s.StartsWith("0b") ? 2 : 10;
        if (radix == 10 && (s.Contains('.') || s.Contains('e')))
            return double.Parse((negative ? "-" : "") + s, CultureInfo.InvariantCulture);
        if (radix == 10 && s[0] == '0' && s.Any(c => c != '0')) throw Error("Invalid leading zero in decimal integer");
        BigInteger number = 0;
        foreach (char digit in s.AsSpan(radix == 10 ? 0 : 2))
        {
            number = number * radix + (digit <= '9' ? digit - '0' : digit - 'a' + 10);
            if (number > ulong.MaxValue) throw Error("Integer is outside the plist range");
        }
        if (negative) number = -number;
        if (number < long.MinValue) throw Error("Integer is outside the plist range");
        return number <= long.MaxValue ? new PlistInteger((long)number) : new PlistInteger((ulong)number);
    }
}
