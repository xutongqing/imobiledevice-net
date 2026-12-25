# Managed 命令行

[重启重连、隧道选机、日志、崩溃分析和多平台镜像用法](managed-device-reliability.md)

在仓库根目录执行 `dotnet run --project iMobileDevice.Tools -- --help` 查看命令、位置参数和选项。下文用 `imobiledevice` 代指安装后的命令。全局选项 `--udid UDID` 放在命令后。跨平台测试逐行检查[上游基线](managed-parity.md)的命令路径和参数解析。选项、输出格式和平台依赖可能与 Python 工具不同。

录屏、触控、运动状态、实时日志和签名请求的新增参数见[分阶段功能与剩余差距](managed-service-gaps.md)。

## 设备和文件

部分设备会返回 `MobileGestaltDeprecated`。`diagnostics mg` 遇到此状态会返回失败，SDK 的 `DiagnosticsException.Status` 会保留原始状态。读取机型和系统版本可用 `lockdown get --key ProductType` 和 `lockdown get --key ProductVersion`。

```sh
imobiledevice version
imobiledevice usbmux list --usb
imobiledevice lockdown get --key ProductVersion --udid UDID
imobiledevice diagnostics mg ProductType ProductVersion
imobiledevice afc ls /DCIM --depth 2
imobiledevice apps list --type User --calculate-sizes
imobiledevice apps pull com.example.demo report.txt ./report.txt --documents
imobiledevice backup2 info ./backups
imobiledevice backup2 extract HomeDomain Library/Preferences/example.plist ./backups --output ./example.plist
imobiledevice crash parse-latest --match Demo --count 2
imobiledevice syslog live --process-name Demo --no-debug --format json
imobiledevice processes pgrep Demo
imobiledevice developer dvt proclist --rsd HOST PORT
imobiledevice notification observe com.apple.mobile.application_installed
imobiledevice springboard state get
imobiledevice provision list
imobiledevice profile list
```

- `apps install PACKAGE --streaming` 使用设备的 StreamingZipConduit 服务，可传入 .ipa 或 .app，支持应用内部的相对链接，拒绝绝对路径和父目录跳转。通知命令可以用 `--remotexpc` 或 `--rsd HOST PORT` 选择远程通道。
- `afc rm` 和 `apps rm` 递归删除目标。`--documents` 将相对路径限定到应用的 Documents。`crash pull OUT [REMOTE] --erase` 仅在整批下载成功后删除已下载文件。`crash clear` 不带过滤条件时清理全部报告。
- 在线 `backup2` 在有多台设备时要求 `--udid`。`info`、`list`、`extract`、`unback` 可以加 `--offline` 读取本机备份。[备份选机和离线用法](managed-backup.md)
- `backup2 encryption` 不带参数只读状态。修改加密及更改密码时注意命令行历史和进程参数的可见性。`backup2 extract` 拒绝覆盖现有输出。
- `profile erase-device` 和 `backup2 erase-device` 都会抹除设备，必须同时提供 `--udid UDID` 和 `--confirm-erase`。配置管理中的受监督操作要求 `--keybag PEM`，设备会验证监管身份。妥善保管监管凭据与授权令牌。
- `notification observe-all` 订阅 SDK 的已知通知名。可用 `--names FILE` 追加固件相关的通知列表，每行一个。`syslog live` 支持文本和逐行 JSON，按 Ctrl+C 停止。
- 连接设备的操作可能弹出配对请求。设备控制、安装、修改配置和删除数据的命令请仅用于已授权的目标。自动化回归使用本地模拟数据。

## 无线发现、开发者镜像和投屏

Windows USB、跨平台 SDK、截图录像和无线连接的使用方法见[投屏指南](managed-mirroring.md)。

```sh
imobiledevice bonjour mobdev2 --udid UDID --timeout 4
imobiledevice mounter list --udid UDID
imobiledevice developer core-device display serve-web --http-port 8080 --no-audio --udid UDID
```

- 无线验证需要已配对、启用 Wi-Fi 同步且可以互访的设备。发现命令不会修改同步设置。系统已识别 Bonjour 地址时，工具优先通过匹配的 usbmuxd Network 连接建立 TLS 并复核设备标识。可拔掉 USB 再检查是否仍能发现指定设备。
- 在 macOS 上直连低于 iOS 27 的手机时，网页投屏使用 AVFoundation。仅连接目标手机，保持解锁，打开 http://127.0.0.1:8080/ 查看，按 Ctrl+C 停止。此模式只显示内置屏幕，限本机单个观看者，无声音和控制功能，可用 `--password` 启用 HTTP Basic 认证。参数可能出现在命令行历史中。需要 Xcode Command Line Tools 编译临时采集程序，无需开发者镜像或 FFmpeg。在 iOS 18 上完成真机验证。停止后若立刻重启，macOS 重新识别屏幕可能需要约 20 秒。建议保留服务，直接在浏览器中重新连接。
- 需要个性化开发者镜像的服务可在开启开发者模式后运行 `mounter auto-mount --image personalized-dmg --udid UDID`。会按需下载镜像，可能向 Apple 提交设备 ECID 等参数申请签名。先检查挂载列表，测试后仅对本次新增的挂载执行 `mounter umount-personalized --udid UDID`。
- 在 iOS 18 上使用 CoreDevice 截取默认屏幕时，如果同一 RSD 连接公布 Instruments 服务，工具会通过该服务截图。显式指定显示器时仍使用 CoreDevice。
- 安装与升级需要手机认可的签名和描述文件。普通与流式安装都会在传输前检查本地 IPA 中可识别的未签名 64 位主程序。这项检查不能保证证书、描述文件和签名有效，最终由设备验证。

## 调试、Safari 和恢复

- `developer screenshot FILE` 优先使用 screenshotr。直连时只有设备明确返回 `InvalidService` 才回退到同一设备的 Instruments 截图。指定 `--rsd HOST PORT` 时按该连接公布的服务选择，取消、拒绝访问和损坏的回复均不会触发重试。
- `developer dvt netstat --format json` 输出新连接。需要流量变化时调用 SDK 的 `WatchNetworkEventsAsync`，按 `SerialNumber` 关联连接。新版 `NetworkConnectionUpdated` 的重复接收、乱序接收和重传计数为 `long?`，最小和平均 RTT 为 `double?`。空值表示没有该指标。升级 SDK 时请重新编译并检查空值。部分设备不提供 `systemInformation`，可用 `developer dvt device-information` 查询可用信息。
- `webinspector opened-tabs` 等命令收到设备的 `com.apple.webinspectord.disabled` 通知且连接失败时，会提示检查 Safari 高级设置中的网页检查器。普通断连保留原始错误。
- `amfi trust-app-signer PROFILE_UUID` 由设备 AMFI 验证已安装描述文件。用 `provision list` 核对 UUID，设备拒绝时会报错。
- `developer debugserver start-server --local-port 0` 为 LLDB 分配本机端口。传入 `--rsd HOST PORT` 且不指定本地端口时显示设备地址，要求外部隧道可路由。`developer debugserver lldb com.example.demo -b main --launch` 使用 iOS 17+ 开发者服务和本机 LLDB。省略 `--launch` 时只附着已经运行的进程。也可以传入受信任的本地 .app、.ipa 或 .xcodeproj，后者会调用 xcodebuild。自动安装需要同一 UDID 的配对连接。
- `webinspector cdp` 支持主世界启动脚本的增删，使用 [WebKit Page.setBootstrapScript](https://github.com/WebKit/WebKit/blob/main/Source/JavaScriptCore/inspector/protocol/Page.json)。自动附着时会转交暂停请求，按设备返回的暂停状态报告 `waitingForDebugger`。不支持隔离世界和立即注入。
- `restore restart --rsd HOST PORT --udid UDID` 通过匹配设备的 restoreserviced 请求重启。`--vdm` 仍限于能核对 ECID 的 macvdmtool 端口。
- `restore ramdisk` 和 `restore update` 的 `--dry-run` 默认连接设备并读取或下载 IPSW，检查型号、恢复行为和映像目录，不启动固件后端。使用 `--dry-run --hardware-model MODEL --ecid ID --ipsw LOCAL_FILE` 可完全离线检查本地 IPSW，此时设备身份由调用者提供，无法确认实际设备。实际更新由 [idevicerestore](https://github.com/libimobiledevice/idevicerestore/blob/master/src/idevicerestore.c) 执行。使用 `--erase` 会清空数据，执行前必须以 `--ecid` 或 `--udid` 选定目标，且应先备份。
