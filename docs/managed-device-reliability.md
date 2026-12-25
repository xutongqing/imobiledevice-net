# 设备连接、诊断和投屏

下文的 `UDID` 来自 `imobiledevice usbmux list --usb`。对 USB 和 Wi-Fi 同时在线的手机，重连等待只认可原来的传输方式。

## 1. 日志和重连

```sh
imobiledevice syslog live --activities --label --start-after SpringBoard --format json --udid UDID
imobiledevice diagnostics ioregistry --plane IOService --ioclass IOPMPowerSource --udid UDID
```

`syslog live` 默认订阅普通消息。`--activities` 加入活动创建、用户操作和切换记录。`--out FILE` 与位置参数写文件等效。SDK 的 `OsTraceLogEntry.RecordType` 区分不同记录，普通消息使用 32 位长度，未知记录类型保留基础信息。IORegistry 的 `--name` 和 `--ioclass` 对应 `--entry-name` 和 `--entry-class`。

`imobiledevice diagnostics restart --udid UDID --reconnect --timeout 180` **会重启手机**。工具只发送一次请求，关闭请求连接后等待原设备消失或连接编号改变，并检查 Lockdown 服务。超时按秒计，默认 180。重启后手机可能需要用户解锁才能再次建立配对会话。SDK 可调用 `UsbmuxdClient.WaitForReconnectAsync`。

## 2. 隧道选机和汇总

在三个终端依次运行以下命令，即可在本机复现两级转发。第一条命令创建用户态 USB 隧道，第二个服务汇总第一个服务列出的设备，第三条通过汇总端查询系统版本。

```sh
imobiledevice remote tunneld --userspace --usb --port 49151 --udid UDID
imobiledevice remote tunneld --no-usb --upstream 127.0.0.1:49151 --port 49152
imobiledevice lockdown get --key ProductVersion --tunnel UDID@127.0.0.1:49152
```

- 支持 `--rsd` 的命令也接受 `--tunnel UDID`、`UDID:PORT` 或 `UDID@HOST:PORT`。本机端口默认 49151。带 @ 时强制通过 WebSocket 转发，包括 SSH 本地端口转发。两种参数互斥。SDK 提供 `TunnelDaemonClient.FromSelector` 和 `GetDeviceAsync`。
- `--upstream` 可重复。汇总端仅转发上游实际列出的目标，优先本地路由。为避免循环，不再次发布别的汇总端转发来的记录。上游需要支持 WebSocket。桥接监听仅限回环地址，跨主机可使用已授权的 SSH 端口转发。不要向公网暴露设备服务。
- `--usb`、`--wifi`、`--usbmux`、`--mobdev2` 及对应的否定开关选择来源。本项目用 usbmuxd 提供 USB 设备和已注册的网络路由，`--usbmux-address` 指定端点。旧的 `--usbmux ENDPOINT` 写法仍可用。Wi-Fi RemotePairing 和 mobdev2 监视需指定设备。用户态模式适用于 Lockdown 代理，RemotePairing 仍使用系统网络接口。
- 使用 QUIC 时，`remote start-tunnel` 和 `remote tunneld` 支持 `--protocol quic --max-idle-timeout 30`，单位为秒。允许 0.1 到 86400，保活间隔为其三分之一。需要 libquiche。

## 3. 文件遍历和崩溃分析

AFC 遍历默认保留无法读取属性的名称，`StatError` 给出错误码。子目录不可读时继续遍历，根目录、连接中断和协议异常仍会报错。可设置 `AfcListOptions.OnEntryError` 收集原因，或设置 `ContinueOnEntryError = false` 使用严格模式。

```sh
imobiledevice crash pull ./reports --match '^Example.*\.ips$' --udid UDID
imobiledevice crash parse-latest --match '^Example.*\.ips$' --all --udid UDID
imobiledevice crash parse /stacks.ips --process SpringBoard --running --udid UDID
```

- 下载筛选匹配文件名，递归进入子目录。只有显式使用 `--erase` 并且没有传输失败时才删除成功下载的文件。
- `crash parse` 和 `parse-latest` 默认保留原返回格式。指定分析选项后返回筛选后的进程、线程和栈，不含原始报告。可重复 `--process NAME_OR_PID`，用 `--running` 筛选运行线程，用 `--all` 输出所有线程。不同类型的报告提供的字段不同，例如内存压力报告可能只有进程清单。
- `--symbols DIR` 读取本地 Mach-O 符号，`--kernelcache FILE` 支持内核及其 fileset。压缩镜像和可选的 `--kernel-signatures DIR` 需要安装 ipsw。只有显式指定 `--symbol-server URL` 才向该服务的 `/functions` 接口提交机型、系统构建、镜像 UUID 和未解析的偏移或内核地址。SDK 入口为 `CrashAnalysis.Parse` 和 `SymbolicateAsync`。

## 4. 开发者镜像

`mounter auto-mount` 按产品型号选择个性化镜像，Cryptex 按设备的产品类别选包，安装前核对类别。自动下载使用 [DeveloperDiskImage ddi-27C47.1](https://github.com/doronz88/DeveloperDiskImage/tree/ddi-27C47.1) 并按平台与构建隔离缓存。支持 iOS、watchOS、tvOS、xrOS。服务可用性、配对、开发者模式和签名条件仍取决于设备。挂载可能需要向 Apple 请求设备签名。

## 5. 验证范围

在 macOS 和 iOS 18.7.12 上验证过实时日志、重启重连、两级用户态隧道、AFC 文件往返、IORegistry、筛选下载与解析、HTTPS 连续画面及 iOS 个性化镜像挂载和卸载。多主机流程用两个本机服务测试。日志长消息、异常文件、QUIC、视频反馈和符号服务器使用离线样本或回环服务。其他平台镜像核对了清单，尚未实机安装。高级视频模式的硬件限制见[投屏说明](managed-mirroring.md)。
