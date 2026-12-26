# 设备连接、诊断和投屏

下文的 `UDID` 来自 `imobiledevice usbmux list --usb`。重启后等待设备时，工具按原来的连接类型与设备标识核对身份。

### 选机及异常处理

- 写操作、可写 WebDAV 和交互式服务要求目标唯一。重复指定 `--udid` 会被拒绝。同一物理设备有多条连接时优先使用 USB。多台设备并存时请显式选机。
- `usbmux forward` 在监听前固定物理 UDID。原机离线时新连接失败，原机换 DeviceId 重连后可继续使用同一主机端口。
- 首条 RSD 路由握手中断时尝试该设备的其他路径。无线记录标识与 UDID 不同的情况下，需要本机配对记录的 `peer_udid` 与 RSD 握手结果一致。远程目录中的设备信息不能替代本机记录。
- 内部连接超时允许只读订阅重试。手动取消会停止订阅，日志文件打开或写入失败也会停止。

## 1. 日志和重连

```sh
imobiledevice --reconnect syslog live --tunnel UDID --subsystem 'com.apple.*' --category 'network?'
imobiledevice syslog live --activities --label --start-after SpringBoard --format json --udid UDID
imobiledevice diagnostics ioregistry --plane IOService --ioclass IOPMPowerSource --udid UDID
```

`syslog live` 默认订阅普通消息。`--activities` 加入活动创建、用户操作和切换记录。`--out FILE` 与位置参数写文件等效。SDK 的 `OsTraceLogEntry.RecordType` 区分不同记录，普通消息使用 32 位长度，未知记录类型保留基础信息。IORegistry 的 `--name` 和 `--ioclass` 对应 `--entry-name` 和 `--entry-class`。

`--subsystem` 和 `--category` 支持忽略大小写的 `*`、`?` 和字符集合。同一参数可以重复，匹配其中之一即可。指定两类参数时，记录必须同时满足两类条件，缺少所需标签的记录会被排除。

把 `--reconnect` 放在命令前，工具会在断线后按原 UDID 恢复只读订阅，重试间隔从 1 秒递增至 15 秒。支持实时日志、崩溃监视、电池监视、通知和 CoreDevice 状态监视。日志重连后追加写入输出文件，断线期间的记录可能丢失。Ctrl+C 结束等待。该选项不会重放改密、安装、恢复等操作。

`imobiledevice diagnostics restart --udid UDID --reconnect --timeout 180` **会重启手机**。工具只发送一次请求，关闭请求连接后等待原设备消失或连接编号改变，并检查 Lockdown 服务。超时按秒计，默认 180。重启后手机可能需要用户解锁才能再次建立配对会话。SDK 可调用 `UsbmuxdClient.WaitForReconnectAsync`。

## 2. 隧道选机和汇总

在三个终端依次运行以下命令，即可在本机复现两级转发。第一条命令创建用户态 USB 隧道，第二个服务汇总第一个服务列出的设备，第三条通过汇总端查询系统版本。

```sh
imobiledevice remote tunneld --userspace --usbmux --no-usb --no-wifi --no-mobdev2 --port 49151 --udid UDID
imobiledevice remote tunneld --no-usb --upstream 127.0.0.1:49151 --port 49152
imobiledevice lockdown get --key ProductVersion --tunnel UDID@127.0.0.1:49152
```

- 支持 `--rsd` 的命令也接受 `--tunnel UDID`、`UDID:PORT` 或 `UDID@HOST:PORT`。本机端口默认 49151。带 @ 时强制通过 WebSocket 转发，包括 SSH 本地端口转发。两种参数互斥。SDK 提供 `TunnelDaemonClient.FromSelector` 和 `GetDeviceAsync`。
- `--usb` 发现 USB 网络接口上的 RSD，macOS 可借助系统 remoted。`--usbmux` 使用 usbmuxd 列出的 USB 和网络设备。`--wifi` 使用已配对的 RemotePairing，`--mobdev2` 发现已配对的无线同步设备。四种来源默认开启，均有 `--no-` 反向开关。指定 `--upstream` 后默认仅汇总上游，可显式开启本地来源。保留 `--usbmux-address ENDPOINT` 和 `--usbmux ENDPOINT` 两种写法。
- 不提供 `--udid` 时，守护进程为发现的设备独立维护会话。普通命令遇到多个匹配设备需要指定目标。AFC、应用、日志、备份、配置描述文件等命令使用远端公布的服务。服务缺失或身份不符时会报错。远端不会自动获得本机配对文件或托管凭据。需要这些凭据的设备操作请使用原有的直接配对连接。
- `--upstream` 可重复。以设备标识、地址、RSD 端口和接口区分路由。优先本地，最多经过四级上游。多级桥接使用 WebSocket，仅在回环地址开放。跨主机可使用已授权的 SSH 端口转发，避免向公网暴露设备服务。
- 使用 QUIC 时，`remote start-tunnel` 和 `remote tunneld` 支持 `--protocol quic --max-idle-timeout 30`，单位为秒。允许 0.1 到 86400，保活间隔为其三分之一。需要 libquiche。

### 按命令选择连接

```sh
imobiledevice afc ls / --userspace --udid UDID
imobiledevice developer dvt ls / --native --udid UDID
imobiledevice lockdown get --key ProductVersion --mobdev2-host HOST --udid UDID
imobiledevice apps list --remotepairing-host HOST:PORT --udid UDID
```

`--native` 使用 macOS 原生服务。`--userspace` 无需创建系统虚拟网卡。`--mobdev2` 和 `--remotepairing` 自动发现已配对设备，也可用对应的 `-host` 选项直接给出地址。IPv6 地址带端口时需要方括号。默认端口分别为 62078、49152。无线同步与连接 Wi-Fi 是两个不同条件。

自动建立 RSD 时，优先使用用户态代理，iOS 17.0～17.3 跳过不适用的 CoreDeviceProxy。可设置 `IMOBILEDEVICE_DEFAULT_FALLBACK` 为 `userspace`、`native` 或 `tunneld`，也兼容 `PYMOBILEDEVICE3_DEFAULT_FALLBACK`。只有建立连接阶段会尝试其他可用路径，业务请求不会自动重发。

### 查看状态和管理上游

打开 http://127.0.0.1:49151/status 查看路由并复制选机参数。普通列表只读缓存。点击“检查设备”或请求 `/?refresh=true` 才会触发后台探测。探测可能打断同设备上的独占 RSD 会话。成功结果缓存 60 秒，失败后延长重试间隔并保留路由。`device-info` 包含状态、检查时间、机型、系统、开发者模式及镜像挂载状态。没有读到的可选字段可能为空。

```sh
curl http://127.0.0.1:49152/hello
curl http://127.0.0.1:49152/upstream
curl http://127.0.0.1:49152/upstream/status
curl -X POST -H 'Content-Type: application/json' -d '{"url":"127.0.0.1:49151"}' http://127.0.0.1:49152/upstream
curl -X DELETE -H 'Content-Type: application/json' -d '{"url":"127.0.0.1:49151"}' http://127.0.0.1:49152/upstream
```

## 3. 文件遍历和崩溃分析

AFC 遍历默认保留无法读取属性的名称，`StatError` 给出错误码。子目录不可读时继续遍历，根目录、连接中断和协议异常仍会报错。可设置 `AfcListOptions.OnEntryError` 收集原因，或设置 `ContinueOnEntryError = false` 使用严格模式。

```sh
imobiledevice crash pull ./reports --match '^Example.*\.ips$' --udid UDID
imobiledevice crash parse-latest --match '^Example.*\.ips$' --all --udid UDID
imobiledevice crash parse /stacks.ips --process SpringBoard --running --udid UDID
```

- 下载筛选匹配文件名，递归进入子目录。只有显式使用 `--erase` 并且没有传输失败时才删除成功下载的文件。
- `crash parse`、`crash parse-latest` 和 `crash shell` 中的解析命令默认返回结构化分析，包含进程、线程和栈。`--raw` 可保留旧版带原文的报告。可重复 `--process NAME_OR_PID`，用 `--running` 筛选运行线程，用 `--all` 输出所有线程。不同类型的报告提供的字段不同，例如内存压力报告可能只有进程清单。
- `--symbols DIR` 读取本地 Mach-O 符号，`--kernelcache FILE` 支持内核及其 fileset。压缩镜像和可选的 `--kernel-signatures DIR` 需要安装 ipsw。只有显式指定 `--symbol-server URL` 才向该服务的 `/functions` 接口提交机型、系统构建、镜像 UUID 和未解析的偏移或内核地址。SDK 入口为 `CrashAnalysis.Parse` 和 `SymbolicateAsync`。

AFC 和应用容器上传先写入目标目录的临时文件，核对长度后通过改名发布。设备拒绝替换或空间不足时会报告失败，不会先删除旧文件。连接中断可能留下 `.afc-*.tmp`。下载时同一目录中多个名称映射到同一本地路径会触发错误。即使启用 `--ignore-errors`，出现失败记录也不会执行 `crash pull --erase` 的清理步骤。

## 4. 开发者镜像

`mounter auto-mount` 按产品型号选择个性化镜像，Cryptex 按设备的产品类别选包，安装前核对类别。自动下载使用 [DeveloperDiskImage ddi-27C47.1](https://github.com/doronz88/DeveloperDiskImage/tree/ddi-27C47.1) 并按平台与构建隔离缓存。支持 iOS、watchOS、tvOS、xrOS。服务可用性、配对、开发者模式和签名条件仍取决于设备。挂载可能需要向 Apple 请求设备签名。

## 5. 验证范围

本轮用 iOS 18.7.12 分别验证了 USB 网络接口、usbmuxd 用户态隧道、Mac 原生连接和四级本机转发。停掉并重启本机隧道后，日志订阅能恢复。AFC 锁和按句柄截断通过，硬链接被设备拒绝。本轮未启用无线同步或创建新的无线配对。通过 USB 将手机的 Lockdown 服务转发到本机端口，核对了 `--mobdev2-host` 的身份识别和配对会话。此测试不覆盖无线传输。备份改密和恢复使用模拟设备，未修改手机备份。

在 macOS 和 iOS 18.7.12 上验证过实时日志、重启重连、两级用户态隧道、AFC 文件往返、IORegistry、筛选下载与解析、HTTPS 连续画面及 iOS 个性化镜像挂载和卸载。多主机流程用两个本机服务测试。日志长消息、异常文件、QUIC、视频反馈和符号服务器使用离线样本或回环服务。其他平台镜像核对了清单，尚未实机安装。高级视频模式的硬件限制见[投屏说明](managed-mirroring.md)。
