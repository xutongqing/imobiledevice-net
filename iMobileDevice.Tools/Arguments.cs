namespace iMobileDevice.Tools;

internal sealed class Arguments
{
    // Positional arguments are uppercase. Brackets denote optional values and '=' denotes option values.
    internal static readonly Dictionary<string, string> Commands = new()
    {
        ["afc shell"] = "--tool=NAME", ["apps afc"] = "BUNDLE --documents --tool=NAME", ["crash shell"] = "--tool=NAME",
        ["backup2 backup"] = "DIRECTORY --full --only=PRESET --only-regex=REGEX --patch-manifest --password=PASSWORD --unback",
        ["backup2 restore"] = "DIRECTORY --source=UDID --password=PASSWORD --copy --system --no-reboot --no-settings --remove --skip-apps",
        ["backup2 list"] = "DIRECTORY --source=UDID --password=PASSWORD",
        ["bonjour mobdev2"] = "--timeout=SECONDS --pair-records=PATH", ["bonjour remotepairing"] = "--timeout=SECONDS",
        ["bonjour remotepairing-manual-pairing"] = "--timeout=SECONDS",
        ["developer dvt shell"] = "--rsd=HOST,PORT", ["developer dvt screenshot"] = "FILE --rsd=HOST,PORT",
        ["developer dvt sysmon process single"] = "--rsd=HOST,PORT --filter=KEY=VALUE --key=KEY --human --output=FILE",
        ["developer dvt sysmon process monitor process"] = "--rsd=HOST,PORT --filter=KEY=VALUE --key=KEY --human --output=FILE --duration=MS --interval=MS --choose=MODE --keep-monitoring",
        ["diagnostics battery monitor"] = "", ["doctor"] = "--json --timeout=SECONDS",
        ["lockdown service"] = "SERVICE", ["lockdown developer-service"] = "SERVICE", ["lockdown unpair"] = "[HOST_ID]",
        ["lockdown save-pair-record"] = "OUTPUT", ["lockdown date"] = "", ["lockdown language"] = "[LANGUAGE]",
        ["lockdown locale"] = "[LOCALE]", ["lockdown device-name"] = "[NAME]", ["lockdown wifi-connections"] = "[on|off]",
        ["lockdown assistive-touch"] = "[on|off]", ["lockdown start-tunnel"] = "--script-mode",
        ["profile supervise"] = "ORGANIZATION --keybag=PEM", ["profile install-wifi-profile"] = "SECURITY SSID PASSWORD --keybag=PEM",
        ["profile install-http-proxy"] = "SERVER PORT --keybag=PEM", ["profile remove-http-proxy"] = "",
        ["profile install-restrictions-profile"] = "--enforced-software-update-delay=DAYS --keybag=PEM",
        ["remote rsd-info"] = "--rsd=HOST,PORT", ["remote service"] = "SERVICE --rsd=HOST,PORT",
        ["springboard shell"] = "", ["usbmux forward"] = "LOCAL_PORT DEVICE_PORT --host=ADDRESS --usbmux=ENDPOINT --daemonize",
    };

    internal string Command { get; }
    private readonly List<string> positional = [];
    private readonly Dictionary<string,List<string>> options = new();
    internal string this[int index] => positional[index];
    internal string? Optional => positional.FirstOrDefault();
    internal string? Value(string key) => Values(key).LastOrDefault();
    internal string[] Values(string key) => options.TryGetValue(key, out var values) ? values.ToArray() : [];
    internal bool Has(string key) => options.ContainsKey(key);
    internal int Number(string key, int fallback) => Value(key) is { } s ? int.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : fallback;
    internal Arguments(string[] args)
    {
        Command = Commands.Keys.FirstOrDefault(key => args.Take(key.Split(' ').Length).SequenceEqual(key.Split(' ')))
            ?? throw new ArgumentException("Unknown command. Use --help for the command list.");
        var spec = Commands[Command].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var allowed = spec.Where(s => s.StartsWith("--")).Append("--udid=UDID").ToDictionary(s => s.Split('=')[0]);
        bool literal = false;
        for (int i = Command.Split(' ').Length; i < args.Length; i++)
        {
            string arg = args[i];
            if (!literal && arg == "--") { literal = true; continue; }
            if (literal || !arg.StartsWith('-')) { positional.Add(arg); continue; }
            string[] pair = arg.Split('=', 2);
            string key = pair[0] switch { "-f" => "--filter", "-k" or "--keys" => "--key", "-d" => Command == "usbmux forward" ? "--daemonize" : "--duration", "-o" => "--output", "--serial" => "--udid", _ => pair[0] };
            if (!allowed.TryGetValue(key, out var form)) throw new ArgumentException($"Unknown option {key} for {Command}.");
            if (!options.TryGetValue(key, out var list)) options[key] = list = [];
            if (!form.Contains('=')) { if (pair.Length > 1) throw new ArgumentException($"{key} takes no value."); continue; }
            string v = pair.Length == 2 ? pair[1] : ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {key}.");
            if (key == "--rsd" && !v.Contains(',')) v += "," + (++i < args.Length ? args[i] : throw new ArgumentException("Expected --rsd HOST PORT."));
            list.Add(v);
        }
        var parameters = spec.Where(s => !s.StartsWith("--")).ToArray();
        if (positional.Count < parameters.Count(p => !p.StartsWith('[')) || positional.Count > parameters.Length)
            throw new ArgumentException($"Usage: {Command} {Commands[Command]}");
    }
}
