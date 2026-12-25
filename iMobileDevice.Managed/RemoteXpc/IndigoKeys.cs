namespace iMobileDevice.Managed.RemoteXpc;

internal static class IndigoKeys
{
    // US keyboard layout. Each character is validated before the first report is sent.
    internal static (byte Usage, bool Shift) Key(string key)
    {
        if (key.Length == 1)
        {
            char c = key[0];
            if (char.IsAsciiLetter(c)) return ((byte)(char.ToLowerInvariant(c) - 'a' + 4), char.IsAsciiLetterUpper(c));
            const string plain = "1234567890\n\u001b\b\t -=[]\\\0;'\u0060,./";
            const string upper = "!@#$%^&*()\0\0\0\0\0_+{}|\0:\"~<>?";
            if (c == '\r') return (40, false);
            int code = plain.IndexOf(c);
            if (c != '\0' && code >= 0) return ((byte)(code + 30), false);
            code = upper.IndexOf(c);
            if (c != '\0' && code >= 0) return ((byte)(code + 30), true);
        }
        return (key.ToLowerInvariant() switch
        {
            "backspace" => (byte)42, "enter" or "return" => (byte)40, "escape" or "esc" => (byte)41, "tab" => (byte)43,
            "right" or "arrowright" => (byte)79, "left" or "arrowleft" => (byte)80,
            "down" or "arrowdown" => (byte)81, "up" or "arrowup" => (byte)82, "delete" => (byte)76,
            _ => throw new ArgumentException("Expected printable US ASCII or a supported key name.")
        }, false);
    }
}
