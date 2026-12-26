namespace iMobileDevice.Tools;

internal sealed class Arguments
{
    // Positional arguments are uppercase. Brackets denote optional values and '=' denotes option values.
    internal static readonly Dictionary<string, string> Commands = new()
    {
        ["developer core-device display start-video-stream"] = "OUTPUT --display-id=ID --duration=SECONDS --port=PORT --rsd=HOST,PORT",
        ["developer core-device display start-audio-stream"] = "OUTPUT --duration=SECONDS --port=PORT --rsd=HOST,PORT",
        ["developer core-device display serve-web"] = "--mjpeg --https --ltrp --rtcp-fb --rctl --no-rctl --motion-idr --no-motion-idr --compensate --no-compensate --connection-type=TYPE --source=SOURCE --fps=FPS --low-latency --control --bind=ADDRESS --http-port=PORT --password=PASSWORD --display-id=ID --no-audio --rsd=HOST,PORT",
        ["developer core-device display serve-vnc"] = "--decoder=DECODER --ltrp --rtcp-fb --low-latency --share-clipboard --audio --control --bind=ADDRESS --port=PORT --password=PASSWORD --display-id=ID --rsd=HOST,PORT",
        ["developer dvt core-profile-session events"] = "[PATTERN] --bsc --dyld --class-filters=CLASS --subclass-filters=SUBCLASS --syscall=NAME --event=NAME --fs --net --proc --io --mem --signal --cred --sync --mach --xpc --dispatch --runloop",
        ["developer dvt core-profile-session live"] = "--count=N --bsc --class-filters=CLASS --subclass-filters=SUBCLASS --tid=TID --timestamp --no-timestamp --event-name --no-event-name --func-qual --no-func-qual --show-tid --no-show-tid --process-name --no-process-name --args --no-args --rsd=HOST,PORT",
        ["developer dvt core-profile-session save"] = "OUTPUT --bsc --class-filters=CLASS --subclass-filters=SUBCLASS --rsd=HOST,PORT",
        ["developer dvt core-profile-session callstacks-live"] = "--symbols=DIR --cache-slide=HEX --count=N --tid=TID --process=PID_OR_NAME --show-tid --no-show-tid --rsd=HOST,PORT",
        ["developer dvt core-profile-session stackshot"] = "--symbols=DIR --cache-slide=HEX --out=FILE --json --process=PID_OR_NAME --rsd=HOST,PORT",
        ["developer dvt core-profile-session parse-live"] = "--max-lag=SECONDS --skip-behind --no-skip-behind --color --no-color --count=N --tid=TID --process=PID_OR_NAME --show-tid --no-show-tid --bsc --syscall=NAME --event=NAME --json --match=TEXT --invert-match=TEXT --match-insensitive=TEXT --invert-match-insensitive=TEXT --regex=PATTERN --insensitive-regex=PATTERN --rsd=HOST,PORT",
        ["developer dvt xcuitest"] = "BUNDLE --target-bundle-id=BUNDLE --runner=MODE --output-log=FILE --timeout=SECONDS --env=KEY=VALUE --rsd=HOST,PORT",
        ["developer dvt har"] = "--rsd=HOST,PORT",
        ["developer dvt oslog"] = "--pid=PID --format=FORMAT --rsd=HOST,PORT",
        ["developer dvt launch"] = "COMMAND --env=KEY=VALUE --kill-existing --no-kill-existing --suspended --no-suspended --stream --no-stream --rsd=HOST,PORT",
        ["developer dvt signal"] = "PID [SIGNAL] --signal-name=NAME --rsd=HOST,PORT",
        ["developer shell"] = "SERVICE --rsd=HOST,PORT",
        ["developer dvt memlimitoff"] = "PID --rsd=HOST,PORT",
        ["developer dvt kill"] = "PID --rsd=HOST,PORT",
        ["developer dvt pkill"] = "EXPRESSION... --bundle --rsd=HOST,PORT",
        ["developer dvt netstat"] = "--format=FORMAT --rsd=HOST,PORT",
        ["developer dvt dyld-metrics"] = "PID --at-main --rsd=HOST,PORT",
        ["developer dvt vm-regions"] = "PID --rsd=HOST,PORT",
        ["developer dvt memgraph"] = "PID OUTPUT --leaked-only --rsd=HOST,PORT",
        ["developer dvt allocations"] = "BUNDLE --duration=SECONDS --kind=KIND --events --rsd=HOST,PORT",
        ["restore ramdisk"] = "--dry-run --hardware-model=MODEL --variant=NAME --ecid=ID --ipsw=FILE_OR_URL --ipsw-dir=DIR --beta",
        ["restore update"] = "--dry-run --hardware-model=MODEL --variant=NAME --ecid=ID --ipsw=FILE_OR_URL --ipsw-dir=DIR --beta --erase",
        ["restore shell"] = "--iboot --ecid=ID",
        ["restore tss"] = "--peripheral-request=PLIST --ecid=ID --ipsw=FILE_OR_URL --ipsw-dir=DIR --beta --out=FILE --behavior=BEHAVIOR --variant=NAME",
        ["restore preflight-requests"] = "--ipsw=FILE_OR_URL --ipsw-dir=DIR --beta --updater=NAME --rsd=HOST,PORT",
        ["restore enter-dfu"] = "--ecid=ID --manual",
        ["restore enter"] = "--ecid=ID",
        ["restore exit"] = "--ecid=ID",
        ["restore restart"] = "--vdm --ecid=ID --rsd=HOST,PORT",
        ["amfi reveal-developer-mode"] = "--rsd=HOST,PORT",
        ["amfi enable-developer-mode"] = "--enable-post-restart --no-enable-post-restart --reconnect-timeout=SECONDS",
        ["pcap"] = "--out=FILE --count=COUNT --process=PID_OR_NAME --interface=IFACE --rsd=HOST,PORT",
        ["btlogger"] = "OUTPUT --format=FORMAT --rsd=HOST,PORT",
        ["remote start-tunnel"] = "--max-idle-timeout=SECONDS --rsd=HOST,PORT --connection-type=TYPE --protocol=PROTOCOL --quic-peer-sha256=HEX --script-mode --native --no-native",
        ["remote tunneld"] = "--max-idle-timeout=SECONDS --upstream=URL --userspace --usb --no-usb --wifi --no-wifi --mobdev2 --no-mobdev2 --no-usbmux --usbmux-address=ENDPOINT --daemonize --websocket --connection-type=TYPE --host=HOST --port=PORT --protocol=PROTOCOL --quic-peer-sha256=HEX --usbmux=ENDPOINT",
        ["remote browse"] = "--timeout=SECONDS --native --no-native",
        ["remote delete-pair"] = "UDID",
        ["bonjour rsd"] = "--native --no-native --timeout=SECONDS",
        ["remote auxiliary-metadata"] = "--native --rsd=HOST,PORT",
        ["developer fetch-symbols list"] = "--rsd=HOST,PORT",
        ["developer fetch-symbols download"] = "[OUTPUT] --force --extract --cache-only --rsd=HOST,PORT",
        ["developer debugserver applist"] = "--rsd=HOST,PORT",
        ["webinspector cdp"] = "--host=ADDRESS --port=PORT --rsd=HOST,PORT",
        ["webinspector js-shell"] = "[URL] --automation --page=ID --bundle-id=BUNDLE --timeout=SECONDS --rsd=HOST,PORT",
        ["webinspector shell"] = "--timeout=SECONDS --rsd=HOST,PORT",
        ["webinspector launch"] = "URL --timeout=SECONDS --rsd=HOST,PORT",
        ["webinspector opened-tabs"] = "--timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda launch"] = "BUNDLE --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda status"] = "--xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda window-size"] = "--session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda tap"] = "SELECTOR --using=STRATEGY --session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda press"] = "NAME... --session-id=ID --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda unlock"] = "--session-id=ID --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda type"] = "TEXT --session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda swipe"] = "X1 Y1 X2 Y2 --duration=SECONDS --session-id=ID --bundle-id=BUNDLE --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda list-items"] = "--session-id=ID --hittable-only --clickable --types=TYPES --with-rect --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["developer wda screenshot"] = "OUT --session-id=ID --xctrunner=BUNDLE --runner=MODE --port=PORT --timeout=SECONDS --rsd=HOST,PORT",
        ["afc webdav"] = "[PATH] --mount --host=HOST --bind-port=PORT --readonly --rsd=HOST,PORT",
        ["apps webdav"] = "BUNDLE [PATH] --documents --mount --host=HOST --bind-port=PORT --readonly --rsd=HOST,PORT",
        ["crash webdav"] = "[PATH] --mount --host=HOST --bind-port=PORT --readonly --rsd=HOST,PORT",
        ["mobilesync dump"] = "CLASS --rsd=HOST,PORT",
        ["mobilesync push"] = "CLASS FILE --rsd=HOST,PORT",
        ["mobilesync delete"] = "CLASS IDENTIFIER... --rsd=HOST,PORT",
        ["idam configuration-inquiry"] = "--rsd=HOST,PORT",
        ["idam enable"] = "--rsd=HOST,PORT",
        ["idam disable"] = "--rsd=HOST,PORT",
        ["remote pair"] = "--name=NAME --remote-unlock",
        ["remote pair-host"] = "--name=NAME --model=MODEL --port=PORT --timeout=SECONDS",
        ["lockdown pair-wireless"] = "[HOST] --pair-records=DIR",
        ["cryptex auto-install"] = "--restore-dir=DIR --rsd=HOST,PORT",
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
        ["lockdown remotepairing"] = "--raw --pair --remote-unlock",
        ["lockdown heartbeat"] = "",
        ["lockdown auto-answer"] = "on|off",
        ["restore preflight"] = "",
        ["amfi developer-mode-status"] = "",
        ["backup2 cloud"] = "on|off",
        ["backup2 erase-device"] = "DIRECTORY --confirm-erase",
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
        ["developer core-device sysdiagnose"] = "OUTPUT --xpc --rsd=HOST,PORT",
        ["developer core-device copy"] = "[TEXT] --pasteboard=NAME --rsd=HOST,PORT",
        ["developer core-device paste"] = "--raw --pasteboard=NAME --rsd=HOST,PORT",
        ["developer core-device hid button"] = "NAME [STATE] --rsd=HOST,PORT",
        ["developer core-device hid raw-button"] = "PAGE CODE [STATE] --rsd=HOST,PORT",
        ["developer core-device universal-hid-service list-connected"] = "--rsd=HOST,PORT",
        ["developer core-device universal-hid-service tap"] = "X Y --touch-service-id=ID --rsd=HOST,PORT",
        ["developer core-device universal-hid-service drag"] = "X1 Y1 X2 Y2 --steps=N --duration=SECONDS --touch-service-id=ID --rsd=HOST,PORT",
        ["developer core-device universal-hid-service multi-tap"] = "COORDINATES... --hold=SECONDS --touch-service-id=ID --rsd=HOST,PORT",
        ["developer core-device universal-hid-service multi-drag"] = "COORDINATES... --steps=N --duration=SECONDS --touch-service-id=ID --rsd=HOST,PORT",
        ["developer core-device universal-hid-service swipe"] = "X1 Y1 X2 Y2 --steps=N --duration=SECONDS --service-id=ID --rsd=HOST,PORT",
        ["developer core-device universal-hid-service session"] = "--script=FILE --gesture-service-id=ID --touch-service-id=ID --rsd=HOST,PORT",
        ["developer core-device universal-hid-service type"] = "TEXT --char-delay=SECONDS --inter-delay=SECONDS --rsd=HOST,PORT",
        ["developer core-device universal-hid-service key"] = "NAME --count=N --char-delay=SECONDS --inter-delay=SECONDS --rsd=HOST,PORT",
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
        ["developer core-device monitor-standby-state"] = "--rsd=HOST,PORT",
        ["developer core-device get-auth-listing-identifiers"] = "--rsd=HOST,PORT",
        ["developer core-device get-motion-capabilities"] = "--rsd=HOST,PORT",
        ["developer core-device monitor-motion-state"] = "--rsd=HOST,PORT",
        ["developer core-device monitor-hinge-angle"] = "--threshold=DEGREES --interval=SECONDS --rsd=HOST,PORT",
        ["developer core-device monitor-spatial-orientation"] = "--threshold=DEGREES --interval=SECONDS --rsd=HOST,PORT",
        ["developer core-device screen-capture record"] = "OUTPUT --duration=SECONDS --codec=CODEC --rsd=HOST,PORT --source=SOURCE --fps=FPS --ffmpeg=PATH --connection-type=TYPE",
        ["developer core-device hid tap"] = "X Y --hold=SECONDS --target=ID --rsd=HOST,PORT",
        ["developer core-device hid drag"] = "X1 Y1 X2 Y2 --duration=SECONDS --steps=N --edge=EDGE --second=COORDINATES --target=ID --rsd=HOST,PORT",
        ["developer core-device get-display-info"] = "--rsd=HOST,PORT",
        ["developer core-device monitor-display-info"] = "--rsd=HOST,PORT",
        ["developer core-device get-lockstate"] = "--rsd=HOST,PORT",
        ["developer core-device query-mobilegestalt"] = "KEY... --rsd=HOST,PORT",
        ["developer core-device list-apps"] = "--rsd=HOST,PORT",
        ["developer core-device list-processes"] = "--rsd=HOST,PORT",
        ["developer core-device stream-processes"] = "--rsd=HOST,PORT",
        ["developer core-device uninstall"] = "BUNDLE --rsd=HOST,PORT",
        ["developer core-device send-signal-to-process"] = "PID SIGNAL --rsd=HOST,PORT",
        ["developer core-device fetch-app-icon"] = "BUNDLE_OR_PATH FILE --app-path --width=POINTS --height=POINTS --scale=FACTOR --no-placeholder --rsd=HOST,PORT",
        ["developer core-device screen-capture screenshot"] = "FILE --display-unique-id=ID --rsd=HOST,PORT --source=SOURCE --ffmpeg=PATH --connection-type=TYPE",
        ["developer core-device rotate"] = "[left|right] --rsd=HOST,PORT",
        ["developer core-device user-interface-style"] = "[dark|light] --rsd=HOST,PORT",
        ["developer core-device location available-scenarios"] = "--rsd=HOST,PORT",
        ["developer core-device display get-media-support-info"] = "--rsd=HOST,PORT",
        ["developer core-device display get-media-stream-server-status"] = "--rsd=HOST,PORT",
        ["afc shell"] = "--tool=NAME", ["apps afc"] = "BUNDLE --documents --tool=NAME", ["crash shell"] = "--tool=NAME",
        ["backup2 backup"] = "DIRECTORY --check-space --progress --full --only=PRESET --only-regex=REGEX --patch-manifest --password=PASSWORD --password-stdin --unback",
        ["backup2 restore"] = "DIRECTORY --source=UDID --password=PASSWORD --password-stdin --copy --system --reboot --no-reboot --settings --no-settings --remove --skip-apps",
        ["backup2 list"] = "DIRECTORY --source=UDID --password=PASSWORD --password-stdin --offline",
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
        ["afc pull"] = "REMOTE LOCAL --ignore-errors",
        ["afc push"] = "LOCAL REMOTE",
        ["afc ls"] = "[REMOTE] --recursive --depth=N",
        ["afc rm"] = "REMOTE",
        ["apps list"] = "--type=TYPE --calculate-sizes --show-placeholders",
        ["apps query"] = "BUNDLE... --calculate-sizes",
        ["apps uninstall"] = "BUNDLE",
        ["apps install"] = "PACKAGE --developer --upgrade --streaming",
        ["apps pull"] = "BUNDLE REMOTE LOCAL --documents --ignore-errors",
        ["apps push"] = "BUNDLE LOCAL REMOTE --documents",
        ["apps rm"] = "BUNDLE REMOTE --documents",
        ["backup2 info"] = "DIRECTORY --source=UDID --password=PASSWORD --password-stdin --offline",
        ["backup2 unback"] = "DIRECTORY --source=UDID --password=PASSWORD --password-stdin --offline",
        ["backup2 extract"] = "DOMAIN PATH DIRECTORY --output=FILE --source=UDID --password=PASSWORD --password-stdin --offline",
        ["backup2 encryption"] = "[on|off] [PASSWORD] --backup-directory=DIR",
        ["backup2 change-password"] = "OLD_PASSWORD NEW_PASSWORD --backup-directory=DIR",
        ["crash clear"] = "[REMOTE] --flush --match=REGEX",
        ["crash parse"] = "REMOTE --raw --symbols=DIR --process=NAME_OR_PID --running --all --kernelcache=FILE --kernel-signatures=DIR --symbol-server=URL",
        ["crash parse-latest"] = "[REMOTE] --raw --symbols=DIR --process=NAME_OR_PID --running --all --kernelcache=FILE --kernel-signatures=DIR --symbol-server=URL --match=REGEX --match-insensitive=REGEX --count=N",
        ["crash pull"] = "OUT [REMOTE] --match=REGEX --ignore-errors --erase",
        ["crash ls"] = "[REMOTE] --depth=N",
        ["crash flush"] = "",
        ["developer dvt proclist"] = "--rsd=HOST,PORT",
        ["diagnostics restart"] = "--reconnect --timeout=SECONDS --wait-for-disconnect --display-pass",
        ["diagnostics shutdown"] = "--wait-for-disconnect --display-pass",
        ["diagnostics sleep"] = "",
        ["diagnostics info"] = "[TYPE]",
        ["diagnostics ioregistry"] = "--plane=PLANE --entry-name=NAME --entry-class=CLASS",
        ["diagnostics mg"] = "KEY...",
        ["diagnostics battery single"] = "",
        ["diagnostics battery wifi"] = "",
        ["lockdown info"] = "--rsd=HOST,PORT",
        ["lockdown get"] = "--rsd=HOST,PORT [DOMAIN] [KEY] --domain=DOMAIN --key=KEY",
        ["lockdown pair"] = "--timeout=SECONDS",
        ["notification post"] = "NAME... --insecure --remotexpc --rsd=HOST,PORT",
        ["notification observe"] = "NAME... --insecure --remotexpc --rsd=HOST,PORT",
        ["notification observe-all"] = "--insecure --names=FILE --remotexpc --rsd=HOST,PORT",
        ["processes ps"] = "",
        ["processes pgrep"] = "EXPRESSION",
        ["profile list"] = "",
        ["profile install"] = "PROFILE... --keybag=PEM",
        ["profile cloud-configuration"] = "[PLIST]",
        ["profile download-cloud-configuration"] = "--username=USER --password=PASSWORD",
        ["profile store"] = "PROFILE...",
        ["profile remove"] = "IDENTIFIER",
        ["profile set-wifi-power"] = "on|off",
        ["profile erase-device"] = "--confirm-erase --preserve-data-plan --disallow-proximity-setup",
        ["profile request-unlock-token"] = "OUTPUT --keybag=PEM",
        ["profile clear-passcode"] = "TOKEN --keybag=PEM",
        ["profile clear-restrictions-password"] = "--keybag=PEM",
        ["profile security-info"] = "--keybag=PEM",
        ["profile set-wallpaper"] = "IMAGE --keybag=PEM --screen=TARGET",
        ["provision install"] = "PROFILE",
        ["provision remove"] = "UUID",
        ["provision clear"] = "",
        ["provision list"] = "",
        ["provision dump"] = "DIRECTORY --uuid=UUID",
        ["springboard icon"] = "BUNDLE OUTPUT",
        ["springboard orientation"] = "",
        ["springboard wallpaper-home-screen"] = "OUTPUT",
        ["springboard wallpaper-preview-image"] = "homescreen|lockscreen OUTPUT",
        ["springboard homescreen-icon-metrics"] = "",
        ["springboard state get"] = "",
        ["syslog sandbox"] = "--format=FORMAT --pid=PID --process-name=NAME",
        ["syslog live-old"] = "",
        ["syslog live"] = "[OUT] --out=FILE --activities --label --start-after=TEXT --image-offset --symbolicate --symbols=DIR --pid=PID --process-name=NAME --match=TEXT --invert-match=TEXT --match-insensitive=TEXT --invert-match-insensitive=TEXT --regex=PATTERN --insensitive-regex=PATTERN --subsystem=NAME --category=NAME --no-debug --no-info --format=FORMAT",
        ["syslog collect"] = "OUT --size-limit=BYTES --age-limit=SECONDS --start-time=UNIX",
        ["usbmux list"] = "--usbmux=ENDPOINT --usb --network",
        ["amfi trust-app-signer"] = "PROFILE_UUID",
        ["developer debugserver start-server"] = "--local-port=PORT --host=LOOPBACK --rsd=HOST,PORT",
        ["developer debugserver lldb"] = "BUNDLE_OR_PACKAGE --configuration=NAME --lldb-command=PATH --launch --break=NAME --command=COMMAND --rsd=HOST,PORT",
        ["version"] = "",
    };

    // These commands use the same service handlers over Lockdown or an RSD shim.
    internal static readonly HashSet<string> RemoteLockdown = Commands.Where(pair =>
        !pair.Value.Contains("--rsd=") &&
        (pair.Key.Split(' ')[0] is "activation" or "amfi" or "afc" or "apps" or "backup2" or "crash" or "diagnostics"
            or "lockdown" or "power-assertion" or "profile" or "provision" or "processes" or "springboard" or "syslog" or "companion"
            || pair.Key.StartsWith("developer simulate-location ", StringComparison.Ordinal)) &&
        pair.Key is not ("lockdown recovery" or "lockdown unpair" or "lockdown pair" or "lockdown pair-wireless"
            or "lockdown pair-supervised" or "lockdown save-pair-record" or "profile create-keybag"))
        .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);

    static Arguments()
    {
        foreach (var command in RemoteLockdown) Commands[command] = (Commands[command] + " --rsd=HOST,PORT").TrimStart();
    }

    internal static readonly string[] Transports = ["--userspace", "--native", "--remotepairing", "--remotepairing-host", "--mobdev2", "--mobdev2-host"];
    internal bool CommonTransport => Commands[Command].Contains("--rsd=") && Command != "remote start-tunnel";
    internal bool Reconnecting { get; private set; }
    internal bool AppendOutput { get; set; }

    internal void EnableReconnect()
    {
        if (Command is not ("syslog live" or "syslog live-old" or "syslog sandbox" or "crash watch" or
            "diagnostics battery monitor" or "notification observe" or "notification observe-all")
            && !Command.StartsWith("developer core-device monitor-", StringComparison.Ordinal))
            throw new ArgumentException("Global --reconnect requires a read-only subscription. For one restart use diagnostics restart --reconnect.");
        Reconnecting = true;
    }

    internal void Pin(string? id)
    {
        if (!Reconnecting) return;
        Program.CheckIdentity(Value("--udid"), id);
        PinVerifiedDevice(id!);
    }

    internal void PinVerifiedDevice(string id)
    {
        // Preserve the distinction between implicit selection and an explicit UDID for erase.
        if (Reconnecting || (Has("--udid") && !Command.EndsWith(" erase-device", StringComparison.Ordinal)))
            options["--udid"] = [id];
    }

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
        if (allowed.ContainsKey("--rsd")) allowed.Add("--tunnel", "--tunnel=SELECTOR");
        if (CommonTransport)
        {
            foreach (var name in Transports) allowed[name] = name.EndsWith("-host") ? name + "=HOST" : name;
            allowed["--usbmux"] = "--usbmux=ENDPOINT";
            allowed["--usbmux-address"] = "--usbmux-address=ENDPOINT";
        }
        bool literal = false;
        for (int i = Command.Split(' ').Length; i < args.Length; i++)
        {
            string arg = args[i];
            if (!literal && arg == "--") { literal = true; continue; }
            if (literal || arg == "-" || !arg.StartsWith('-') || (arg.Length > 1 && char.IsDigit(arg[1]))) { positional.Add(arg); continue; }
            string[] pair = arg.Split('=', 2);
            string key = pair[0] switch
            {
                "-i" when Command is "restore tss" or "restore preflight-requests" or "restore ramdisk" or "restore update" => "--ipsw",
                "--name" when Command == "diagnostics ioregistry" => "--entry-name",
                "--ioclass" when Command == "diagnostics ioregistry" => "--entry-class",
                "-p" when Command == "remote tunneld" => "--protocol",
                "-m" when Command is "crash parse-latest" or "crash pull" or "crash clear" or "syslog live" || Command.EndsWith(" parse-live") => "--match",
                "-v" when Command.EndsWith(" parse-live") => "--invert-match",
                "-n" when Command == "crash parse-latest" => "--count",
                "-mi" when Command == "crash parse-latest" || Command.EndsWith(" parse-live") => "--match-insensitive",
                "-vi" when Command.EndsWith(" parse-live") => "--invert-match-insensitive",
                "-r" when Command.EndsWith(" parse-live") => "--regex",
                "-ri" when Command.EndsWith(" parse-live") => "--insensitive-regex",
                "--output-format" when Command is "crash watch" or "developer accessibility notifications" or "developer dvt netstat" or "developer dvt oslog" or "syslog live" => "--format",
                "-t" when Command == "remote start-tunnel" => "--connection-type",
                "-p" when Command == "remote start-tunnel" => "--protocol",
                "-i" when Command == "pcap" => "--interface",
                "-c" when Command == "developer debugserver lldb" => "--command",
                "-b" when Command is "backup2 encryption" or "backup2 change-password" => "--backup-directory",
                "-b" when Command == "developer debugserver lldb" => "--break",
                "-c" when Command == "pcap" || Command.StartsWith("developer dvt core-profile-session ") => "--count",
                "-f" when Command == "btlogger" => "--format",
                "-cf" when Command.StartsWith("developer dvt core-profile-session ") => "--class-filters",
                "-sf" when Command.StartsWith("developer dvt core-profile-session ") => "--subclass-filters",
                "-x" when Command == "mounter auto-mount" => "--xcode",
                "-s" when Command is "developer dvt core-profile-session events" or "developer dvt core-profile-session parse-live" => "--syscall",
                "-e" when Command is "developer dvt core-profile-session events" or "developer dvt core-profile-session parse-live" => "--event",
                "-xc" when Command.StartsWith("developer wda ") => "--xctrunner",
                "-s" when Command == "developer dvt signal" => "--signal-name",
                "-s" when Command.StartsWith("developer wda ") => "--session-id",
                "-u" when Command == "developer wda tap" => "--using",
                "-f" when Command == "developer dvt sysmon system" => "--fields",
                "-f" when Command == "developer arbitration check-in" => "--force",
                "-f" when Command == "crash clear" => "--flush",
                "-f" => "--filter",
                "-u" when Command == "usbmux list" => "--usb",
                "-n" when Command == "usbmux list" => "--network",
                "-p" when Command is "crash parse" or "crash parse-latest" => "--process",
                "-r" when Command is "crash parse" or "crash parse-latest" => "--running",
                "-a" when Command is "crash parse" or "crash parse-latest" => "--all",
                "-r" when Command == "diagnostics restart" => "--reconnect",
                "-r" when Command is "afc ls" or "developer dvt ls" => "--recursive",
                "-r" when Command == "crash watch" => "--raw",
                "-e" when Command == "crash sysdiagnose" => "--erase",
                "-t" when Command is "crash sysdiagnose" or "webinspector opened-tabs" or "webinspector launch" or "webinspector shell" or "webinspector js-shell" => "--timeout",
                "-k" or "--keys" => "--key",
                "-d" => Command is "usbmux forward" or "remote tunneld" ? "--daemonize" : "--duration",
                "-i" when Command == "developer dvt network-statistics" => "--interval",
                "-o" => "--output",
                "--serial" => "--udid",
                _ => pair[0],
            };
            if (!allowed.TryGetValue(key, out var form)) throw new ArgumentException($"Unknown option {key} for {Command}.");
            if (!options.TryGetValue(key, out var list)) options[key] = list = [];
            if (Command == "remote tunneld" && key == "--usbmux" && pair.Length == 1 &&
                (i + 1 == args.Length || args[i + 1].StartsWith('-')))
            {
                flags.Add(key);
                continue;
            }
            if (!form.Contains('=')) { if (pair.Length > 1) throw new ArgumentException($"{key} takes no value."); flags.Add(key); continue; }
            string v = pair.Length == 2 ? pair[1] : ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {key}.");
            if (key == "--rsd" && !v.Contains(',')) v += "," + (++i < args.Length ? args[i] : throw new ArgumentException("Expected --rsd HOST PORT."));
            list.Add(v);
        }
        if (Values("--udid").Length > 1)
            throw new ArgumentException("Specify at most one --udid.");
        if (CommonTransport && Transports.Any(Has) &&
            (Transports.Count(Has) > 1 || Transports.Any(k => Values(k).Length > 1) ||
            Has("--rsd") || Has("--tunnel") || Has("--offline") || Has("--connection-type")))
            throw new ArgumentException("Select one device transport and at most one --udid.");
        if (Has("--backup-directory") && (Values("--backup-directory").Length != 1 || string.IsNullOrWhiteSpace(Value("--backup-directory"))))
            throw new ArgumentException("Expected a single --backup-directory.");
        if (Has("--max-idle-timeout") && (Has("--native") || !string.Equals(Value("--protocol"), "quic", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("--max-idle-timeout requires --protocol quic.");
        if (Has("--tunnel") && (Has("--rsd") || Has("--native") || Has("--connection-type") ||
            Values("--tunnel").Length != 1))
            throw new ArgumentException("Specify a single --tunnel without --native, --rsd or --connection-type.");
        if ((Has("--rsd") || Has("--tunnel")) && (Has("--offline") || Values("--rsd").Length > 1))
            throw new ArgumentException("Choose a single online device and transport.");
        var parameters = spec.Where(s => !s.StartsWith("--")).ToArray();
        if (positional.Count < parameters.Count(p => !p.StartsWith('[')) || (positional.Count > parameters.Length && parameters.LastOrDefault()?.TrimEnd(']').EndsWith("...", StringComparison.Ordinal) != true))
            throw new ArgumentException($"Usage: {Command} {Commands[Command]}");
    }
}
