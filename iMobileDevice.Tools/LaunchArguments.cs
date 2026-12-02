namespace iMobileDevice.Tools;

using System.Text;

internal static class LaunchArguments
{
    // Match the POSIX shlex splitting of the single quoted argument accepted by developer dvt launch.
    internal static IReadOnlyList<string> Split(string command)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        bool started = false;
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote == '\0' && c is ' ' or '\t' or '\r' or '\n')
            {
                if (started) { words.Add(current.ToString()); current.Clear(); started = false; }
                continue;
            }
            started = true;
            if (c == quote) { quote = '\0'; continue; }
            if (quote == '\0' && c is '\'' or '"') { quote = c; continue; }
            if (c == '\\' && quote != '\'')
            {
                if (++i == command.Length) throw new ArgumentException("Trailing backslash in launch arguments.");
                if (quote == '"' && command[i] is not ('"' or '\\')) current.Append(c);
                c = command[i];
            }
            current.Append(c);
        }
        if (quote != '\0') throw new ArgumentException("Unterminated quote in launch arguments.");
        if (started) words.Add(current.ToString());
        if (words.Count == 0 || string.IsNullOrWhiteSpace(words[0])) throw new ArgumentException("Expected an application bundle identifier.");
        return words;
    }
}
