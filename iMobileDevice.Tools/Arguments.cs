namespace iMobileDevice.Tools;

internal sealed class Arguments
{
    // Positional arguments are uppercase. Brackets denote optional values and '=' denotes option values.
    internal static readonly Dictionary<string, string> Commands = new()
    {
        ["developer core-device display start-video-stream"] = "OUTPUT --display-id=ID --duration=SECONDS --port=PORT --rsd=HOST,PORT",
        ["developer core-device display start-audio-stream"] = "OUTPUT --duration=SECONDS --port=PORT --rsd=HOST,PORT",
        ["developer dvt core-profile-session events"] = "[PATTERN] --bsc --dyld --class-filters=CLASS --subclass-filters=SUBCLASS --syscall=NAME --event=NAME --fs --net --proc --io --mem --signal --cred --sync --mach --xpc --dispatch --runloop",
        ["developer dvt core-profile-session live"] = "--count=N --bsc --class-filters=CLASS --subclass-filters=SUBCLASS --tid=TID --timestamp --no-timestamp --event-name --no-event-name --func-qual --no-func-qual --show-tid --no-show-tid --process-name --no-process-name --args --no-args --rsd=HOST,PORT",
        ["developer dvt core-profile-session save"] = "OUTPUT --bsc --class-filters=CLASS --subclass-filters=SUBCLASS --rsd=HOST,PORT",
        ["developer dvt core-profile-session callstacks-live"] = "--count=N --tid=TID --process=PID_OR_NAME --show-tid --no-show-tid --rsd=HOST,PORT",
        ["developer dvt core-profile-session parse-live"] = "--count=N --tid=TID --process=PID_OR_NAME --show-tid --no-show-tid --bsc --syscall=NAME --event=NAME --json --match=TEXT --invert-match=TEXT --match-insensitive=TEXT --invert-match-insensitive=TEXT --regex=PATTERN --insensitive-regex=PATTERN --rsd=HOST,PORT",
        ["developer dvt xcuitest"] = "BUNDLE --target-bundle-id=BUNDLE --output-log=FILE --timeout=SECONDS --env=KEY=VALUE --rsd=HOST,PORT",
        ["developer dvt har"] = "--rsd=HOST,PORT",
        ["developer dvt oslog"] = "--pid=PID --format=FORMAT --rsd=HOST,PORT",
        ["developer dvt launch"] = "COMMAND --env=KEY=VALUE --kill-existing --no-kill-existing --suspended --no-suspended --stream --no-stream --rsd=HOST,PORT",
        ["developer dvt signal"] = "PID [SIGNAL] --signal-name=NAME --rsd=HOST,PORT",
        ["developer dvt kill"] = "PID --rsd=HOST,PORT",
        ["developer dvt pkill"] = "EXPRESSION... --bundle --rsd=HOST,PORT",
        ["developer dvt netstat"] = "--format=FORMAT --rsd=HOST,PORT",
        ["developer dvt dyld-metrics"] = "PID --at-main --rsd=HOST,PORT",
        ["developer dvt vm-regions"] = "PID --rsd=HOST,PORT",
        ["developer dvt memgraph"] = "PID OUTPUT --leaked-only --rsd=HOST,PORT",
        ["developer dvt allocations"] = "BUNDLE --duration=SECONDS --kind=KIND --events --rsd=HOST,PORT",
        ["restore shell"] = "--ecid=ID",
        ["restore enter-dfu"] = "--ecid=ID --manual",
        ["restore enter"] = "--ecid=ID",
        ["restore exit"] = "--ecid=ID",
        ["restore restart"] = "--ecid=ID",
        ["amfi reveal-developer-mode"] = "--rsd=HOST,PORT",
        ["amfi enable-developer-mode"] = "",
        ["pcap"] = "--out=FILE --count=COUNT --process=PID_OR_NAME --interface=IFACE --rsd=HOST,PORT",
        ["btlogger"] = "OUTPUT --format=FORMAT --rsd=HOST,PORT",
        ["remote start-tunnel"] = "--connection-type=TYPE --protocol=PROTOCOL --script-mode --no-native",
        ["remote browse"] = "--timeout=SECONDS --no-native",
        ["remote delete-pair"] = "UDID",
        ["bonjour rsd"] = "",
        ["remote auxiliary-metadata"] = "--rsd=HOST,PORT",
        ["developer fetch-symbols list"] = "--rsd=HOST,PORT",
        ["developer fetch-symbols download"] = "[OUTPUT] --force --rsd=HOST,PORT",
        ["developer debugserver applist"] = "--rsd=HOST,PORT",
        ["webinspector shell"] = "--timeout=SECONDS --rsd=HOST,PORT",
        ["webinspector launch"] = "URL --timeout=SECONDS --rsd=HOST,PORT",
        ["webinspector opened-tabs"] = "--timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda launch"] = "BUNDLE --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda status"] = "--xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda window-size"] = "--session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda tap"] = "SELECTOR --using=STRATEGY --session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda press"] = "NAME... --session-id=ID --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda unlock"] = "--session-id=ID --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda type"] = "TEXT --session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda swipe"] = "X1 Y1 X2 Y2 --duration=SECONDS --session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda list-items"] = "--session-id=ID --hittable-only --clickable --types=TYPES --with-rect --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda screenshot"] = "OUT --session-id=ID --xctrunner=BUNDLE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["afc webdav"] = "[PATH] --mount --host=HOST --bind-port=PORT --readonly --rsd=HOST,PORT",
        ["apps webdav"] = "BUNDLE [PATH] --documents --mount --host=HOST --bind-port=PORT --readonly --rsd=HOST,PORT",
        ["crash webdav"] = "[PATH] --mount --host=HOST --bind-port=PORT --readonly --rsd=HOST,PORT",
        ["mobilesync dump"] = "CLASS --rsd=HOST,PORT",
        ["mobilesync push"] = "CLASS FILE --rsd=HOST,PORT",
        ["mobilesync delete"] = "CLASS IDENTIFIER... --rsd=HOST,PORT",
        ["idam configuration-inquiry"] = "--rsd=HOST,PORT",
        ["idam enable"] = "--rsd=HOST,PORT",
        ["idam disable"] = "--rsd=HOST,PORT",
        ["cryptex list"] = "--rsd=HOST,PORT",
        ["cryptex personalization-identifiers"] = "--rsd=HOST,PORT",
        ["cryptex nonce"] = "--nonce-domain=INDEX --nonce-domain-handle=HANDLE --rsd=HOST,PORT",
        ["cryptex roll-nonce"] = "--nonce-domain=INDEX --nonce-domain-handle=HANDLE --rsd=HOST,PORT",
        ["cryptex uninstall"] = "IDENTIFIER --version=VERSION --rsd=HOST,PORT",
        ["activation state"] = "",
        ["activation activate"] = "--now",
        ["activation deactivate"] = "",
        ["activation itunes"] = "",
        ["companion list"] = "",
        ["power-assertion"] = "TYPE NAME SECONDS [DETAILS]",
        ["lockdown remove"] = "DOMAIN KEY",
        ["lockdown recovery"] = "",
        ["lockdown pair-supervised"] = "KEYBAG",
        ["lockdown remotepairing"] = "--raw",
        ["lockdown heartbeat"] = "",
        ["lockdown auto-answer"] = "on|off",
        ["restore preflight"] = "",
        ["amfi developer-mode-status"] = "",
        ["backup2 cloud"] = "on|off",
        ["backup2 erase-device"] = "DIRECTORY",
        ["profile create-keybag"] = "PEM ORGANIZATION",
        ["crash watch"] = "[NAME] --raw --format=FORMAT",
        ["crash sysdiagnose"] = "OUTPUT --erase --timeout=SECONDS",
        ["developer screenshot"] = "FILE --rsd=HOST,PORT",
        ["apps install-record"] = "BUNDLE --rsd=HOST,PORT",
        ["notification get-state"] = "NAME... --rsd=HOST,PORT",
        ["notification set-state"] = "NAME STATE --post --no-post --rsd=HOST,PORT",
        ["mounter list"] = "--rsd=HOST,PORT",
        ["mounter lookup"] = "TYPE --rsd=HOST,PORT",
        ["mounter query-developer-mode-status"] = "--rsd=HOST,PORT",
        ["mounter query-nonce"] = "--image-type=TYPE --rsd=HOST,PORT",
        ["mounter query-personalization-identifiers"] = "--rsd=HOST,PORT",
        ["mounter query-personalization-manifest"] = "--rsd=HOST,PORT",
        ["mounter roll-personalization-nonce"] = "--rsd=HOST,PORT",
        ["mounter roll-cryptex-nonce"] = "--rsd=HOST,PORT",
        ["mounter umount-developer"] = "--rsd=HOST,PORT",
        ["mounter umount-personalized"] = "--rsd=HOST,PORT",
        ["mounter mount-personalized"] = "IMAGE TRUST_CACHE BUILD_MANIFEST --rsd=HOST,PORT",
        ["mounter auto-mount"] = "--xcode=PATH --version=VERSION --image=TYPE --replace --rsd=HOST,PORT",
        ["mounter mount-developer"] = "IMAGE SIGNATURE --rsd=HOST,PORT",
        ["developer arbitration version"] = "--rsd=HOST,PORT",
        ["developer arbitration check-in"] = "HOSTNAME --force --rsd=HOST,PORT",
        ["developer arbitration check-out"] = "--rsd=HOST,PORT",
        ["developer accessibility capabilities"] = "--rsd=HOST,PORT",
        ["developer accessibility supported-audit-types"] = "--rsd=HOST,PORT",
        ["developer accessibility run-audit"] = "TYPE... --rsd=HOST,PORT",
        ["developer accessibility shell"] = "--rsd=HOST,PORT",
        ["developer accessibility settings show"] = "--rsd=HOST,PORT",
        ["developer accessibility settings reset"] = "--rsd=HOST,PORT",
        ["developer accessibility settings set"] = "SETTING VALUE --rsd=HOST,PORT",
        ["developer accessibility list-items"] = "--rsd=HOST,PORT",
        ["developer accessibility element-attributes"] = "[ATTRIBUTE...] --direction=DIRECTION --rsd=HOST,PORT",
        ["developer accessibility notifications"] = "--format=FORMAT --rsd=HOST,PORT",
        ["lockdown set"] = "VALUE [DOMAIN] [KEY]",
        ["developer dvt device-information"] = "--rsd=HOST,PORT",
        ["developer dvt condition list"] = "--rsd=HOST,PORT",
        ["developer dvt condition set"] = "PROFILE --rsd=HOST,PORT",
        ["developer dvt condition clear"] = "--rsd=HOST,PORT",
        ["developer dvt sysmon system"] = "--fields=KEYS --rsd=HOST,PORT",
        ["developer dvt sysmon process monitor threshold"] = "MIN_CPU --duration=MS --human --key=KEY --output=FILE --rsd=HOST,PORT",
        ["developer dvt graphics"] = "--rsd=HOST,PORT",
        ["developer dvt fps"] = "--rsd=HOST,PORT",
        ["developer dvt notifications"] = "--rsd=HOST,PORT",
        ["developer dvt energy"] = "PID... --rsd=HOST,PORT",
        ["developer dvt network-statistics"] = "PID... --interval=MS --rsd=HOST,PORT",
        ["developer simulate-location play"] = "FILE JITTER --disable-sleep",
        ["developer simulate-location set"] = "LAT LONG",
        ["developer simulate-location clear"] = "",
        ["developer dvt simulate-location play"] = "FILE [JITTER] --disable-sleep --rsd=HOST,PORT",
        ["developer dvt simulate-location set"] = "LAT LONG --rsd=HOST,PORT",
        ["developer dvt simulate-location clear"] = "--rsd=HOST,PORT",
        ["developer dvt applist"] = "--rsd=HOST,PORT",
        ["developer dvt is-running-pid"] = "PID --rsd=HOST,PORT",
        ["developer dvt process-id-for-bundle-id"] = "BUNDLE --rsd=HOST,PORT",
        ["developer dvt name-for-uid"] = "UID --rsd=HOST,PORT",
        ["developer dvt name-for-gid"] = "GID --rsd=HOST,PORT",
        ["developer dvt trace-codes"] = "--rsd=HOST,PORT",
        ["developer core-device launch-application"] = "BUNDLE [ARG...] --kill-existing --no-kill-existing --suspended --no-suspended --env=KEY=VALUE --console --no-console --rsd=HOST,PORT",
        ["developer core-device sysdiagnose"] = "OUTPUT --rsd=HOST,PORT",
        ["developer core-device copy"] = "[TEXT] --pasteboard=NAME --rsd=HOST,PORT",
        ["developer core-device paste"] = "--raw --pasteboard=NAME --rsd=HOST,PORT",
        ["developer core-device hid button"] = "NAME [STATE] --rsd=HOST,PORT",
        ["developer core-device hid raw-button"] = "PAGE CODE [STATE] --rsd=HOST,PORT",
        ["developer core-device universal-hid-service list-connected"] = "--rsd=HOST,PORT",
        ["developer core-device universal-hid-service send-report"] = "SERVICE_ID REPORT_HEX --rsd=HOST,PORT",
        ["developer dvt ls"] = "PATH --recursive --rsd=HOST,PORT",
        ["developer core-device list-directory"] = "DOMAIN PATH --identifier=ID --rsd=HOST,PORT",
        ["developer core-device read-file"] = "DOMAIN PATH --output=FILE --identifier=ID --rsd=HOST,PORT",
        ["developer core-device propose-empty-file"] = "DOMAIN PATH --file-permissions=MODE --uid=UID --gid=GID --creation-time=SECONDS --last-modification-time=SECONDS --identifier=ID --rsd=HOST,PORT",
        ["developer core-device create-directory"] = "DOMAIN PATH --identifier=ID --rsd=HOST,PORT",
        ["developer core-device remove-directory"] = "DOMAIN PATH --identifier=ID --rsd=HOST,PORT",
        ["developer core-device remove-file"] = "DOMAIN PATH --identifier=ID --rsd=HOST,PORT",
        ["developer core-device rename"] = "DOMAIN OLD NEW --identifier=ID --rsd=HOST,PORT",
        ["developer core-device create-symlink"] = "DOMAIN PATH TARGET --identifier=ID --rsd=HOST,PORT",
        ["developer core-device stat"] = "DOMAIN PATH --follow-symlinks --no-follow-symlinks --identifier=ID --rsd=HOST,PORT",
        ["developer core-device write-file"] = "DOMAIN PATH FILE --identifier=ID --rsd=HOST,PORT",
        ["developer core-device watch"] = "DOMAIN [PATH...] --identifier=ID --rsd=HOST,PORT",
        ["developer core-device get-device-info"] = "--rsd=HOST,PORT",
        ["developer core-device get-display-info"] = "--rsd=HOST,PORT",
        ["developer core-device monitor-display-info"] = "--rsd=HOST,PORT",
        ["developer core-device get-lockstate"] = "--rsd=HOST,PORT",
        ["developer core-device query-mobilegestalt"] = "KEY... --rsd=HOST,PORT",
        ["developer core-device list-apps"] = "--rsd=HOST,PORT",
        ["developer core-device list-processes"] = "--rsd=HOST,PORT",
        ["developer core-device stream-processes"] = "--rsd=HOST,PORT",
        ["developer core-device uninstall"] = "BUNDLE --rsd=HOST,PORT",
        ["developer core-device send-signal-to-process"] = "PID SIGNAL --rsd=HOST,PORT",
        ["developer core-device fetch-app-icon"] = "BUNDLE FILE --width=POINTS --height=POINTS --scale=FACTOR --no-placeholder --rsd=HOST,PORT",
        ["developer core-device screen-capture screenshot"] = "FILE --display-unique-id=ID --rsd=HOST,PORT",
        ["developer core-device rotate"] = "[left|right] --rsd=HOST,PORT",
        ["developer core-device user-interface-style"] = "[dark|light] --rsd=HOST,PORT",
        ["developer core-device location available-scenarios"] = "--rsd=HOST,PORT",
        ["developer core-device display get-media-support-info"] = "--rsd=HOST,PORT",
        ["developer core-device display get-media-stream-server-status"] = "--rsd=HOST,PORT",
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
    internal IReadOnlyList<string> Positionals => positional;
    internal string? Optional => positional.FirstOrDefault();
    internal string? Value(string key) => Values(key).LastOrDefault();
    internal string[] Values(string key) => options.TryGetValue(key, out var values) ? values.ToArray() : [];
    private readonly List<string> flags = [];
    internal bool Toggle(string key, bool fallback) => flags.LastOrDefault(f => f == key || f == "--no-" + key[2..]) is { } last ? last == key : fallback;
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
            if (literal || arg == "-" || !arg.StartsWith('-') || (arg.Length > 1 && char.IsDigit(arg[1]))) { positional.Add(arg); continue; }
            string[] pair = arg.Split('=', 2);
            string key = pair[0] switch {
                "-m" when Command.EndsWith(" parse-live") => "--match", "-v" when Command.EndsWith(" parse-live") => "--invert-match",
                "-mi" when Command.EndsWith(" parse-live") => "--match-insensitive", "-vi" when Command.EndsWith(" parse-live") => "--invert-match-insensitive",
                "-r" when Command.EndsWith(" parse-live") => "--regex", "-ri" when Command.EndsWith(" parse-live") => "--insensitive-regex", "--output-format" when Command is "crash watch" or "developer accessibility notifications" or "developer dvt netstat" or "developer dvt oslog" => "--format", "-t" when Command == "remote start-tunnel" => "--connection-type", "-p" when Command == "remote start-tunnel" => "--protocol", "-i" when Command == "pcap" => "--interface", "-c" when Command == "pcap" || Command.StartsWith("developer dvt core-profile-session ") => "--count", "-f" when Command == "btlogger" => "--format", "-cf" when Command.StartsWith("developer dvt core-profile-session ") => "--class-filters", "-sf" when Command.StartsWith("developer dvt core-profile-session ") => "--subclass-filters", "-x" when Command == "mounter auto-mount" => "--xcode", "-s" when Command is "developer dvt core-profile-session events" or "developer dvt core-profile-session parse-live" => "--syscall", "-e" when Command is "developer dvt core-profile-session events" or "developer dvt core-profile-session parse-live" => "--event", "-xc" when Command.StartsWith("developer wda ") => "--xctrunner", "-s" when Command == "developer dvt signal" => "--signal-name", "-s" when Command.StartsWith("developer wda ") => "--session-id", "-u" when Command == "developer wda tap" => "--using", "-f" when Command == "developer dvt sysmon system" => "--fields", "-f" when Command == "developer arbitration check-in" => "--force", "-f" => "--filter", "-r" when Command == "developer dvt ls" => "--recursive", "-r" when Command == "crash watch" => "--raw",
                "-e" when Command == "crash sysdiagnose" => "--erase", "-t" when Command is "crash sysdiagnose" or "webinspector opened-tabs" or "webinspector launch" or "webinspector shell" => "--timeout", "-k" or "--keys" => "--key", "-d" => Command == "usbmux forward" ? "--daemonize" : "--duration", "-i" when Command == "developer dvt network-statistics" => "--interval", "-o" => "--output", "--serial" => "--udid", _ => pair[0] };
            if (!allowed.TryGetValue(key, out var form)) throw new ArgumentException($"Unknown option {key} for {Command}.");
            if (!options.TryGetValue(key, out var list)) options[key] = list = [];
            if (!form.Contains('=')) { if (pair.Length > 1) throw new ArgumentException($"{key} takes no value."); flags.Add(key); continue; }
            string v = pair.Length == 2 ? pair[1] : ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {key}.");
            if (key == "--rsd" && !v.Contains(',')) v += "," + (++i < args.Length ? args[i] : throw new ArgumentException("Expected --rsd HOST PORT."));
            list.Add(v);
        }
        var parameters = spec.Where(s => !s.StartsWith("--")).ToArray();
        if (positional.Count < parameters.Count(p => !p.StartsWith('[')) || (positional.Count > parameters.Length && parameters.LastOrDefault()?.TrimEnd(']').EndsWith("...", StringComparison.Ordinal) != true))
            throw new ArgumentException($"Usage: {Command} {Commands[Command]}");
    }
}
