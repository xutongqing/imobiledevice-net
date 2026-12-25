# pymobiledevice3 与 iMobileDevice.Managed 逐项对照

以上游 pymobiledevice3 `9d54c30` 的 303 个命令为固定基线，另收录 [`9a42d13`](https://github.com/doronz88/pymobiledevice3/tree/9a42d13e82e82fae267158fd643db0c4d490fc38) 新增的 10 个命令。本页按实际命令路径列出 **30 个顶层分组、313 个末级操作**，每个命令链接到固定提交的实现。单命令分组按实际调用方式记为 `pcap`、`btlogger` 等。公开 SDK 服务另见 [API 与协议对照表](managed-api-parity.md)，实施顺序见[路线图](managed-roadmap.md)。

| 已有 C# 对应操作 | 部分覆盖 | 待实现 | 合计 |
| ---: | ---: | ---: | ---: |
| 308 | 5 | 0 | 313 |

**已有**表示公开 C# API 可以完成该操作，返回结构、字节或流均可。**部分**列出可复用入口和缺少的语义或版本路径。**待实现**表示尚缺该服务或工作流。状态按源码核对；真机验证独立记录。原生绑定、原生工具、只打开通用服务流均不自动计入业务功能覆盖。

**2026-12-25 补充**　[第 19～40 项和上游增量](managed-service-gaps.md)记录当前 SDK 和命令的可用范围。

**2026-12-19 补充**　303 个命令均有[命令行入口](managed-cli.md)，其中 4 项保留版本或后端限制。命令注册由离线测试逐行核对。

**2026-12-12 补充**　原有的 37 个部分覆盖命令均有改动。33 个补齐了表中列出的功能，另有 4 个保留明确的适用范围。参见[新增用法、验证结果与剩余缺口](managed-command-validation.md)。

**2026-12-12 实现进度**　补齐 8 个 Universal HID 命令。已配对设备可使用 Wi-Fi TCP 隧道，本机浏览器和 VNC 可显式开启控制。详见[使用方法和真机验收范围](managed-input-validation.md)。

**2026-12-03 实现进度**　以 `3df52cf` 的 80 项待实现命令为起点，本轮为 32 项补齐了对应操作，37 项实现了部分功能，11 项仍待实现。逐行状态按固定 Python 版本和 C# 源码核对。本轮只做了 Release 编译，自动化测试和真机验证均未执行。

WDA 可连接已运行的 Runner，也可通过托管 DTX 或 macOS Xcode 启动已安装的 Runner。实时画面转码需要 FFmpeg。恢复模式使用宿主的 libirecovery，官方固件更新和启动恢复 RAM disk 使用 idevicerestore。设备发起 PIN 配对时，主机使用内置 DNS-SD 广播。

**验证与条件**　USB 项目使用平台设备服务，配对时需信任。网络发现、开发者隧道、DDI 和恢复模式的宿主条件见[平台矩阵](managed-roadmap.md)。设备监督、WDA Runner 和开发签名应用等要求见各操作的上游链接。[Windows 真机验收记录](managed-windows-validation.md)列出了 CI 制品在 iOS 15.1 和 27.3 上实测的枚举、配对、AFC 与截屏结果，并注明旧系统截屏的限制。其他平台与版本的覆盖需分别验证。

**WebDAV 验证**　macOS 通过 USB 连接 iOS 18.7.12，以只读方式访问媒体目录、支持文件共享的应用 Documents 目录和崩溃报告目录，三个命令均通过 OPTIONS 和目录属性查询。经 RSD 连接对应的三个服务，也都成功查询了目录属性。macOS 系统挂载后读取、写入、重命名、删除和卸载使用模拟 AFC 设备验证。Windows 和 Linux 的自动挂载仍待实测。[WebDAV 回归测试](../iMobileDevice.Managed.Tests/WebDavTests.cs)

**基线复核**　从 [`CLI_GROUPS`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/__main__.py) 进入各模块，沿 `add_typer` 递归取已注册叶子，并按 Typer 的单命令折叠规则还原命令路径。升级时用完整路径比较增删和改名，逐行复核参数、产物和阶段。表中阶段是补齐或回归该操作的目标。

**2026-12-02 验证**　macOS USB 实测通过设备日期、语言和 Wi-Fi 状态读取，AFC 与崩溃报告 Shell，SpringBoard 方向查询，电池监测，RSD 服务发现，DVT 截图、进程快照和定时监测。后台端口转发通过真实 Lockdown 应答验证。恢复、解除配对、监督与安装描述文件的验证使用模拟协议和本地夹具。系统级外部隧道、旧版 iOS DVT 和多平台无线发现仍需对应环境。[命令工具](../iMobileDevice.Tools/Program.cs) · [回归测试](../iMobileDevice.Managed.Tests/ParityCommandTests.cs)

**此前的服务验收**　macOS 通过 USB 连接 iOS 18.7.12，实测了激活状态、恢复预检、镜像与 Cryptex 查询、安装记录、IDAM 配置、伴随设备列表及 DVT 的进程、应用、用户组与 trace code 查询。该设备未挂载 DDI，RSD 未通告 CoreDevice 文件、应用或显示服务；CoreDevice 使用本地双通道协议夹具验证。iOS 27.2+ 的通知状态、真实镜像变更与设备抹除仍待对应环境验收。[协议回归](../iMobileDevice.Managed.Tests/CoreDeviceCommandTests.cs)

**Instruments 与输入服务验证**　同一台 iPhone 实测通过环境配置列表、设备信息与目录列表、系统快照、CPU 阈值监控、GPU 和帧率、进程能耗及网络采样。GPX 文件解析、剪贴板读写、硬件按键和 HID 报告使用本地样本与模拟服务验证。[采样与路线测试](../iMobileDevice.Managed.Tests/DvtProcessSampleTests.cs) · [输入服务测试](../iMobileDevice.Managed.Tests/CoreDeviceCommandTests.cs)

**同步与应用启动验证**　MobileSync 的多批次读取、修改及删除、ID 重映射和取消流程使用合成记录验证。CoreDevice 应用启动请求、诊断归档文件名与长度使用模拟服务验证，完整归档下载待挂载 DDI 的设备验收。[MobileSync 测试](../iMobileDevice.Managed.Tests/P2ServicesTests.cs) · [CoreDevice 测试](../iMobileDevice.Managed.Tests/CoreDeviceCommandTests.cs)

**无障碍审核验证**　iOS 18.7.12 真机返回 45 个检查器能力、7 个审核类型，并成功读取无障碍设置。在独立目录安装打包后的 .NET 工具，复查了同一台设备的检查器能力。新旧审核选择器、无问题与对比度问题回包、焦点 ID 和层级元素使用本地协议样本验证。Lockdown 与无障碍设置命令都支持布尔值、进制整数、字符串、字节和容器。命名 Unicode 转义通过 CLI 内置的 Unicode 17.0 字符名和别名表解析。[审核与输入测试](../iMobileDevice.Managed.Tests/AccessibilityCommandTests.cs)

## activation · 设备激活

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`activation state`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/activation.py#L18) | 读取激活状态 | 已有 | [DeviceActivation](../iMobileDevice.Managed/Lockdown/DeviceActivation.cs) | P6 |
| [`activation activate`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/activation.py#L25) | 激活设备 | 已有 | [DeviceActivation](../iMobileDevice.Managed/Lockdown/DeviceActivation.cs) | P6 |
| [`activation deactivate`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/activation.py#L45) | 取消激活 | 已有 | [DeviceActivation](../iMobileDevice.Managed/Lockdown/DeviceActivation.cs) | P6 |
| [`activation itunes`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/activation.py#L52) | 设置 iTunes 已连接标记（iOS 4 之前） | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P6 |

## afc · 媒体文件

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`afc shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/afc.py#L29) | 交互式文件 Shell | 已有 | [AFC 交互 Shell，支持目录、传输、管道和本地重定向](../iMobileDevice.Tools/AfcShell.cs) | P2 |
| [`afc webdav`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/afc.py#L37) | 通过 WebDAV 挂载媒体目录 | 已有 | [AfcWebDavServer](../iMobileDevice.Managed/Afc/AfcWebDavServer.cs) | P6 |
| [`afc pull`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/afc.py#L55) | 下载文件或目录树 | 已有 | `AfcClient.PullAsync` 支持递归、分块、进度和逐文件容错。[用法与验收](managed-apps-afc.md) | P2 |
| [`afc push`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/afc.py#L75) | 上传文件或目录树 | 已有 | `AfcClient.PushAsync` 上传文件或目录树，支持进度和取消。[用法与验收](managed-apps-afc.md) | P2 |
| [`afc ls`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/afc.py#L92) | 列目录和递归遍历 | 已有 | `EnumerateDirectoryAsync` 支持递归和 IncludeRoot。[用法与验收](managed-apps-afc.md) | P2 |
| [`afc rm`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/afc.py#L108) | 删除文件或目录树 | 已有 | [`RemovePathAsync / RemovePathAndContentsAsync`](../iMobileDevice.Managed/Afc/AfcClient.cs) | P2 |

## amfi · 开发者模式

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`amfi reveal-developer-mode`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/amfi.py#L22) | 显示开发者模式设置 | 已有 | [DeveloperSettings](../iMobileDevice.Managed/Services/DeveloperSettings.cs) | P4 |
| [`amfi enable-developer-mode`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/amfi.py#L32) | 启用开发者模式 | 已有 | [DeveloperSettings](../iMobileDevice.Managed/Services/DeveloperSettings.cs)，支持跳过已启用的设备、发起重启和 `--enable-post-restart` 重新连接同一设备，仍须机主按系统提示确认 | P4 |
| [`amfi developer-mode-status`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/amfi.py#L48) | 查询开发者模式 | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P4 |
| [`amfi trust-app-signer`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/amfi.py#L55) | 信任应用签名者 | 已有 | [DeveloperSettings](../iMobileDevice.Managed/Services/DeveloperSettings.cs) 请求配对设备确认已安装描述文件的签名者 | P4 |

## apps · 应用和文件容器

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`apps list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L41) | 列已安装应用 | 已有 | `InstallationProxyClient.ListAsync` 支持类型、占位应用与大小选项。[用法与验收](managed-apps-afc.md) | P2 |
| [`apps query`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L72) | 按 Bundle ID 查询应用信息 | 已有 | `QueryAsync` 支持按多个 Bundle ID 查询及大小选项。[用法与验收](managed-apps-afc.md) | P2 |
| [`apps uninstall`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L90) | 卸载应用 | 已有 | [`InstallationProxyClient.UninstallAsync`](../iMobileDevice.Managed/Apps/InstallationProxyClient.cs) 支持进度回报与取消 | P2 |
| [`apps install`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L97) | 安装应用 | 已有 | [`InstallationProxyClient.InstallAsync / InstallStagedAsync / UpgradeStagedAsync`](../iMobileDevice.Managed/Apps/InstallationProxyClient.cs) 支持 AFC 暂存安装与升级 | P2 |
| [`apps afc`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L128) | 打开应用文件容器 Shell | 已有 | [同一个 Shell 支持 VendContainer 及 --documents](../iMobileDevice.Tools/AfcShell.cs) | P2 |
| [`apps webdav`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L146) | 通过 WebDAV 挂载应用文件 | 已有 | [AfcWebDavServer](../iMobileDevice.Managed/Afc/AfcWebDavServer.cs) | P6 |
| [`apps pull`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L168) | 下载应用文件 | 已有 | `AppContainer.OpenAsync` 后调用 `PullAsync`。[用法与验收](managed-apps-afc.md) | P2 |
| [`apps push`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L184) | 上传应用文件 | 已有 | `AppContainer.OpenAsync` 后调用 `PushAsync`。[用法与验收](managed-apps-afc.md) | P2 |
| [`apps rm`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L200) | 删除应用文件 | 已有 | `AppContainer.OpenAsync` 后调用 `RemovePathAndContentsAsync`。[用法与验收](managed-apps-afc.md) | P2 |
| [`apps install-record`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/apps.py#L215) | 查询应用安装记录 | 已有 | [RemoteDeviceServices](../iMobileDevice.Managed/RemoteXpc/RemoteDeviceServices.cs) | P2 |

## backup2 · 备份与恢复备份

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`backup2 backup`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L99) | 全量或增量备份及选择规则 | 已有 | [预设及正则筛选、明文与加密 SQLite 清单裁剪、可选本地展开](../iMobileDevice.Tools/BackupCommands.cs) | P3 |
| [`backup2 restore`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L174) | 从本机备份恢复 | 已有 | [Copy 控制设备端复制，UseSourceInPlace 支持直接服务来源目录](../iMobileDevice.Managed/Backup/MobileBackupClient.cs) | P3 |
| [`backup2 info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L233) | 读取备份信息 | 已有 | [GetInfoAsync 或离线 ReadInfo](managed-backup.md) | P3 |
| [`backup2 list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L248) | 列举备份内容 | 已有 | [准备现代 SQLite 或旧版 MBDB/MBDX，验证加密备份密码后请求设备返回 CSV](../iMobileDevice.Managed/Backup/BackupManifest.cs) | P3 |
| [`backup2 unback`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L263) | 展开备份目录树 | 已有 | [UnpackAsync 返回新展开目录](managed-backup.md) | P3 |
| [`backup2 extract`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L278) | 提取备份文件 | 已有 | [ExtractAsync 按域与路径提取，ExtractFileAsync 可离线读取明文备份](managed-backup.md) | P3 |
| [`backup2 encryption`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L306) | 切换备份加密 | 已有 | [GetWillEncryptAsync 与 ChangePasswordAsync](managed-backup.md) | P3 |
| [`backup2 cloud`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L345) | 切换 iCloud 备份 | 已有 | [MobileBackupClient](../iMobileDevice.Managed/Backup/MobileBackupClient.cs) | P3 |
| [`backup2 change-password`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L358) | 更改备份密码 | 已有 | [ChangePasswordAsync](managed-backup.md) | P3 |
| [`backup2 erase-device`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/backup.py#L376) | 通过备份服务抹除设备 | 已有 | [MobileBackupClient](../iMobileDevice.Managed/Backup/MobileBackupClient.cs) | P3 |

## btlogger · 蓝牙日志

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`btlogger`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/btlogger.py#L39) | 采集蓝牙数据包 | 已有 | [DeviceTrafficCapture](../iMobileDevice.Managed/Services/DeviceTrafficCapture.cs) | P6 |

## bonjour · 网络发现

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`bonjour mobdev2`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/bonjour.py#L21) | 发现 Wi-Fi Lockdown 设备 | 已有 | [匹配 MAC 及配对标签，连接可达地址并返回设备摘要](../iMobileDevice.Managed/Bonjour/BonjourDeviceDiscovery.cs) | P1 |
| [`bonjour remotepairing`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/bonjour.py#L45) | 发现远程配对服务 | 已有 | [按网卡作用域及最长匹配前缀选择地址并输出 hostname、port](../iMobileDevice.Managed/Bonjour/BonjourDeviceDiscovery.cs) | P1 |
| [`bonjour remotepairing-manual-pairing`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/bonjour.py#L58) | 发现手工配对广播 | 已有 | [使用同一地址筛选并输出广告中的 name](../iMobileDevice.Managed/Bonjour/BonjourDeviceDiscovery.cs) | P1 |
| [`bonjour rsd`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/bonjour.py#L79) | 发现 RSD 服务 | 已有 | [BonjourDeviceDiscovery](../iMobileDevice.Managed/Bonjour/BonjourDeviceDiscovery.cs)，合并 Bonjour 握手与 [macOS USB 枚举](../iMobileDevice.Tools/NativeDevices.cs)。系统占用连接时可显示 remoted 已确认的设备信息 | P1 |

## companion · 伴随设备

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`companion list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/companion_proxy.py#L21) | 枚举已配对的伴随设备 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P6 |

## crash · 崩溃报告

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`crash clear`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L116) | 清理崩溃报告 | 已有 | [`CrashReportsClient.ClearAsync`](../iMobileDevice.Managed/Services/CrashReportsClient.cs) | P2 |
| [`crash parse`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L145) | 解析指定报告 | 已有 | [`CrashReportsClient.ParseReportAsync`](../iMobileDevice.Managed/Services/CrashReportsClient.cs) 与 [`IpsCrashReport.Parse`](../iMobileDevice.Managed/Services/IpsCrashReport.cs) | P2 |
| [`crash parse-latest`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L175) | 解析最近的报告 | 已有 | [`CrashReportsClient.ParseLatestAsync`](../iMobileDevice.Managed/Services/CrashReportsClient.cs) | P2 |
| [`crash pull`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L225) | 下载报告 | 已有 | [`CrashReportsClient.PullAsync`](../iMobileDevice.Managed/Services/CrashReportsClient.cs) | P2 |
| [`crash shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L254) | 交互浏览报告目录 | 已有 | [在崩溃报告目录交互浏览、解析和清理](../iMobileDevice.Tools/AfcShell.cs) | P2 |
| [`crash webdav`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L262) | 通过 WebDAV 挂载报告 | 已有 | [AfcWebDavServer](../iMobileDevice.Managed/Afc/AfcWebDavServer.cs) | P6 |
| [`crash ls`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L280) | 列出报告 | 已有 | [`CrashReportsClient.ListAsync`](../iMobileDevice.Managed/Services/CrashReportsClient.cs) | P2 |
| [`crash flush`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L298) | 移入待处理报告 | 已有 | [`CrashReportsClient.TriggerCrashReportMoverAsync`](../iMobileDevice.Managed/Services/CrashReportsClient.cs) | P2 |
| [`crash watch`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L306) | 监听新报告 | 已有 | [CrashReportsClient.Watch](../iMobileDevice.Managed/Services/CrashReportsClient.Watch.cs) | P2 |
| [`crash sysdiagnose`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/crash.py#L335) | 等待并下载系统诊断归档 | 已有 | [CrashReportsClient.Watch](../iMobileDevice.Managed/Services/CrashReportsClient.Watch.cs) | P2 |

## cryptex · 开发者 Cryptex

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`cryptex list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/cryptex.py#L40) | 列已安装镜像 | 已有 | [CryptexClient](../iMobileDevice.Managed/RemoteXpc/CryptexClient.cs) | P6 |
| [`cryptex auto-install`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/cryptex.py#L48) | 自动安装开发者 Cryptex | 已有 | [CryptexDeveloperImage](../iMobileDevice.Managed/RemoteXpc/CryptexDeveloperImage.cs)，支持本地或缓存 DDI，按设备 nonce 请求 Apple 票据并上传五个文件，重新列举确认安装 | P6 |
| [`cryptex personalization-identifiers`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/cryptex.py#L91) | 查询个性化标识 | 已有 | [CryptexClient](../iMobileDevice.Managed/RemoteXpc/CryptexClient.cs) | P6 |
| [`cryptex nonce`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/cryptex.py#L99) | 读取 nonce | 已有 | [CryptexClient](../iMobileDevice.Managed/RemoteXpc/CryptexClient.cs) | P6 |
| [`cryptex roll-nonce`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/cryptex.py#L114) | 更新 nonce | 已有 | [CryptexClient](../iMobileDevice.Managed/RemoteXpc/CryptexClient.cs) | P6 |
| [`cryptex uninstall`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/cryptex.py#L130) | 卸载镜像 | 已有 | [CryptexClient](../iMobileDevice.Managed/RemoteXpc/CryptexClient.cs) | P6 |

## developer · 开发者服务

上游基线中，iOS 16+ 的开发者操作需要开发者模式。iOS 17 之前的开发者服务需要 DDI；iOS 17+ 的 DVT 可仅开开发者模式，CoreDevice 需要 DDI。WDA 操作还需设备端已安装 Runner；内存分析需可调试的开发签名应用。下表分别跟踪传统 screenshotr、DVT、CoreDevice 和 WDA 四种截屏路径。[开发者服务版本条件](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/docs/guides/cli-recipes.md)

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`developer shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/__init__.py#L82) | 连接开发者服务 Shell | 已有 | [DvtClient](../iMobileDevice.Managed/Dvt/DvtClient.cs)，通过 Lockdown 或 RSD 连接指定 DTX 服务，在 C# Shell 中使用已打开的客户端 | P4 |
| [`developer screenshot`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/__init__.py#L133) | 通过传统 screenshotr 服务截屏 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P4 |
| [`developer dvt proclist`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L154) | 列运行进程 | 已有 | `ListProcessesAsync` 返回进程字段、PID、Bundle ID 和启动时间。 | P4 |
| [`developer dvt is-running-pid`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L167) | 检查 PID 是否运行 | 已有 | [DvtDeviceInformation](../iMobileDevice.Managed/Dvt/DvtDeviceInformation.cs) | P4 |
| [`developer dvt memlimitoff`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L178) | 调整进程内存限制 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs)，向 Instruments 申请单个进程的 jetsam 配额豁免，设备拒绝时返回错误 | P4 |
| [`developer dvt applist`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L189) | 列已安装应用 | 已有 | [DvtDeviceInformation](../iMobileDevice.Managed/Dvt/DvtDeviceInformation.cs) | P4 |
| [`developer dvt signal`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L234) | 发送进程信号 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs) | P4 |
| [`developer dvt kill`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L271) | 按 PID 终止进程 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs) | P4 |
| [`developer dvt process-id-for-bundle-id`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L282) | 用 Bundle ID 查 PID | 已有 | [DvtApplicationMonitor](../iMobileDevice.Managed/Dvt/DvtApplicationMonitor.cs) | P4 |
| [`developer dvt pkill`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L312) | 按名称匹配并终止进程 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs) | P4 |
| [`developer dvt launch`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L343) | 启动应用 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs) | P4 |
| [`developer dvt shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L387) | DVT 交互会话 | 已有 | [在 C# 会话中按标识打开 Instruments 通道并调用 DTX 方法](../iMobileDevice.Tools/ServiceShell.cs) | P4 |
| [`developer dvt ls`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L422) | 通过 DVT 列目录 | 已有 | [DvtDeviceInformation](../iMobileDevice.Managed/Dvt/DvtDeviceInformation.cs) | P4 |
| [`developer dvt device-information`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L438) | 读取设备和内核信息 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt netstat`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L458) | 监听网络连接 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs) | P4 |
| [`developer dvt screenshot`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L484) | 通过 Instruments 截取主屏 PNG | 已有 | [按系统选择旧版 Instruments、SecureSocketProxy 或 RSD，输出 PNG](../iMobileDevice.Managed/Dvt/DvtClient.cs) | P4 |
| [`developer dvt vm-regions`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L499) | 列可调试应用的虚拟内存区域 | 已有 | [DvtMemoryDiagnostics](../iMobileDevice.Managed/Dvt/DvtMemoryDiagnostics.cs) | P4 |
| [`developer dvt memgraph`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L511) | 导出应用内存图 | 已有 | [DvtMemoryDiagnostics](../iMobileDevice.Managed/Dvt/DvtMemoryDiagnostics.cs) | P4 |
| [`developer dvt dyld-metrics`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L536) | 读取动态加载指标 | 已有 | [DvtProcessDiagnostics](../iMobileDevice.Managed/Dvt/DvtProcessDiagnostics.cs) | P4 |
| [`developer dvt allocations`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L593) | 采集应用内存分配 | 已有 | [DvtAllocations](../iMobileDevice.Managed/Dvt/DvtAllocations.cs)，支持开发签名应用的分配汇总、逐事件回溯、采样时长与类型筛选 | P4 |
| [`developer dvt xcuitest`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L656) | 启动 XCTest Runner | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，支持 [托管 DTX Runner](../iMobileDevice.Managed/Services/ManagedXCTest.cs) 和 macOS Xcode，要求设备已安装签名测试应用 | P5 |
| [`developer dvt trace-codes`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L764) | 列内核跟踪代码 | 已有 | [DvtDeviceInformation](../iMobileDevice.Managed/Dvt/DvtDeviceInformation.cs) | P4 |
| [`developer dvt name-for-uid`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L772) | 通过 UID 查用户 | 已有 | [DvtDeviceInformation](../iMobileDevice.Managed/Dvt/DvtDeviceInformation.cs) | P4 |
| [`developer dvt name-for-gid`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L782) | 通过 GID 查用户组 | 已有 | [DvtDeviceInformation](../iMobileDevice.Managed/Dvt/DvtDeviceInformation.cs) | P4 |
| [`developer dvt oslog`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L792) | 订阅统一日志 | 已有 | [DvtActivityLog](../iMobileDevice.Managed/Dvt/DvtActivityLog.cs)，支持实时日志和 JSON，按转换符、整数宽度、精度、隐私占位、网络和 UUID 类型格式化。未识别的枚举保留原值 | P4 |
| [`developer dvt energy`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L858) | 采集进程能耗 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt network-statistics`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L880) | 采集进程网络流量 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt notifications`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L899) | 订阅内存和应用状态 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt graphics`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L908) | 采集 GPU 指标 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt fps`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L917) | 采集显示帧率 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt har`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L926) | 启用 HTTP 归档日志 | 已有 | [DvtActivityLog](../iMobileDevice.Managed/Dvt/DvtActivityLog.cs)，按 Instruments 会话的生命周期启用设备端 HTTP 归档 | P4 |
| [`developer dvt sysmon system`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/sysmon/__init__.py#L26) | 采集系统指标快照 | 已有 | [DvtProcessMonitor](../iMobileDevice.Managed/Dvt/DvtProcessMonitor.cs) | P4 |
| [`developer dvt sysmon process single`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/sysmon/process.py#L416) | 采集进程指标快照 | 已有 | [动态指标、key=value 筛选、execName、派生 CPU、列选择及 JSON 文件](../iMobileDevice.Tools/Sysmon.cs) | P4 |
| [`developer dvt sysmon process monitor threshold`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/sysmon/process.py#L468) | 按 CPU 阈值监控 | 已有 | [DvtProcessMonitor](../iMobileDevice.Managed/Dvt/DvtProcessMonitor.cs) | P4 |
| [`developer dvt sysmon process monitor process`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/sysmon/process.py#L485) | 按筛选条件跟踪单个进程 | 已有 | [交互选择、first/last、进程身份跟踪、重新选择与定时采样](../iMobileDevice.Tools/Sysmon.cs) | P4 |
| [`developer dvt core-profile-session live`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/core_profile_session.py#L295) | 接收内核跟踪事件 | 已有 | [DvtKernelEvents](../iMobileDevice.Managed/Dvt/DvtKernelEvents.cs)，解码 kdebug v2、v3 事件，按类和线程筛选。优先使用记录内时钟，单独 RSD 使用主机时间估算 | P4 |
| [`developer dvt core-profile-session save`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/core_profile_session.py#L367) | 保存原始跟踪 | 已有 | [DvtTraceRecording](../iMobileDevice.Managed/Dvt/DvtTraceRecording.cs) | P4 |
| [`developer dvt core-profile-session stackshot`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/core_profile_session.py#L556) | 读取线程调用栈快照 | 已有 | [DvtStackshot](../iMobileDevice.Managed/Dvt/DvtStackshot.cs)，解析 KCDATA 任务、线程、镜像、32/64 位栈帧，进程筛选同时作用于 JSON 和文件。可按 Mach-O UUID 解析符号 | P4 |
| [`developer dvt core-profile-session parse-live`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/core_profile_session.py#L713) | 解析实时跟踪 | 已有 | [TraceProfileCommands](../iMobileDevice.Tools/TraceProfileCommands.cs) 和 [TraceEventDecoder](../iMobileDevice.Tools/TraceEventDecoder.cs)，提供系统调用、调度、文件路径和磁盘完成事件的字段解码、线程关联、延迟控制、着色与 JSON。未知布局保留原始参数 | P4 |
| [`developer dvt core-profile-session events`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/core_profile_session.py#L941) | 列出可解析的跟踪事件 | 已有 | [KdebugEvents](../iMobileDevice.Tools/KdebugEvents.cs) | P4 |
| [`developer dvt core-profile-session callstacks-live`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/core_profile_session.py#L1024) | 接收采样调用栈 | 已有 | [DvtCallStacks](../iMobileDevice.Managed/Dvt/DvtCallStacks.cs)，重组 v2、v3 用户栈。`--symbols` 匹配镜像 UUID，`--cache-slide` 配合提取的共享库定位路径和符号 | P4 |
| [`developer dvt simulate-location clear`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/simulate_location.py#L20) | 清除模拟位置 | 已有 | [LocationSimulation](../iMobileDevice.Managed/Dvt/LocationSimulation.cs) | P4 |
| [`developer dvt simulate-location set`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/simulate_location.py#L28) | 设定模拟位置 | 已有 | [LocationSimulation](../iMobileDevice.Managed/Dvt/LocationSimulation.cs) | P4 |
| [`developer dvt simulate-location play`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/simulate_location.py#L47) | 回放 GPX 路线 | 已有 | [LocationSimulation](../iMobileDevice.Managed/Dvt/LocationSimulation.cs) | P4 |
| [`developer dvt condition list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L120) | 列环境模拟配置 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt condition clear`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L128) | 清除模拟条件 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer dvt condition set`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/dvt/__init__.py#L136) | 应用模拟条件 | 已有 | [DvtTelemetry](../iMobileDevice.Managed/Dvt/DvtTelemetry.cs) | P4 |
| [`developer fetch-symbols list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/fetch_symbols.py#L32) | 列可下载的符号 | 已有 | [DeviceSymbolFiles](../iMobileDevice.Managed/Services/DeviceSymbolFiles.cs) | P4 |
| [`developer fetch-symbols download`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/fetch_symbols.py#L123) | 下载设备符号 | 已有 | [DeviceSymbolFiles](../iMobileDevice.Managed/Services/DeviceSymbolFiles.cs)，下载共享缓存。macOS 使用[系统提取器](../iMobileDevice.Tools/DeviceSupport.cs)生成 DeviceSupport 布局，提取成功后才写完成标记 | P4 |
| [`developer simulate-location clear`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/simulate_location.py#L23) | 清除旧版位置模拟 | 已有 | [LocationSimulation](../iMobileDevice.Managed/Dvt/LocationSimulation.cs) | P4 |
| [`developer simulate-location set`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/simulate_location.py#L30) | 设置旧版模拟位置 | 已有 | [LocationSimulation](../iMobileDevice.Managed/Dvt/LocationSimulation.cs) | P4 |
| [`developer simulate-location play`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/simulate_location.py#L45) | 回放旧版 GPX 路线 | 已有 | [LocationSimulation](../iMobileDevice.Managed/Dvt/LocationSimulation.cs) | P4 |
| [`developer accessibility run-audit`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L90) | 运行无障碍审核 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility supported-audit-types`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L103) | 查询支持的审核类型 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility capabilities`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L110) | 查询服务能力 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L116) | 打开无障碍服务会话 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility notifications`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L123) | 订阅无障碍事件 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility list-items`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L142) | 枚举界面元素 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility element-attributes`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/__init__.py#L158) | 读取元素属性 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility settings show`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/settings.py#L23) | 查看辅助功能设置 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility settings set`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/settings.py#L31) | 写入辅助功能设置 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer accessibility settings reset`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/accessibility/settings.py#L48) | 重置辅助功能设置 | 已有 | [AccessibilityAuditClient](../iMobileDevice.Managed/Dvt/AccessibilityAuditClient.cs) | P5 |
| [`developer debugserver applist`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/debugserver.py#L56) | 列出可调试应用 | 已有 | [DeveloperAppList](../iMobileDevice.Managed/Services/DeveloperAppList.cs) | P4 |
| [`developer debugserver start-server`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/debugserver.py#L63) | 启动调试服务 | 已有 | [DebugCommands](../iMobileDevice.Tools/DebugCommands.cs) 本机转发或 RSD 直连 | P4 |
| [`developer debugserver lldb`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/debugserver.py#L113) | 接入 LLDB | 已有 | [DebugCommands](../iMobileDevice.Tools/DebugCommands.cs) 通过 PID 附着应用，支持 IPA、应用包和 Xcode 项目 | P4 |
| [`developer arbitration version`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/arbitration.py#L23) | 查询仲裁协议版本 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P4 |
| [`developer arbitration check-in`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/arbitration.py#L31) | 申请设备占用 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P4 |
| [`developer arbitration check-out`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/arbitration.py#L55) | 释放设备占用 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P4 |
| [`developer core-device list-directory`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L100) | 列文件域目录 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device read-file`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L128) | 从文件域读取文件 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device propose-empty-file`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L146) | 以指定属性创建空文件 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device create-directory`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L177) | 创建目录 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device remove-directory`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L190) | 移除空目录 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device remove-file`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L203) | 删除文件或链接 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device rename`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L216) | 移动或改名 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device create-symlink`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L230) | 创建符号链接 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device stat`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L259) | 读取文件属性 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device write-file`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L273) | 写入文件 | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device watch`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L287) | 监听文件变化（iOS 27+） | 已有 | [CoreDeviceFiles](../iMobileDevice.Managed/RemoteXpc/CoreDeviceFiles.cs) | P4 |
| [`developer core-device launch-application`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L303) | 启动应用 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device list-processes`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L348) | 列进程 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device uninstall`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L356) | 卸载应用 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device send-signal-to-process`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L367) | 发送进程信号 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device get-device-info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L379) | 查询设备信息 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device monitor-standby-state`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 监测待机状态 | 已有 | [CoreDeviceConfiguration](../iMobileDevice.Managed/RemoteXpc/CoreDeviceConfiguration.cs) | P5 |
| [`developer core-device get-auth-listing-identifiers`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 读取授权列表标识 | 已有 | [CoreDeviceConfiguration](../iMobileDevice.Managed/RemoteXpc/CoreDeviceConfiguration.cs) | P5 |
| [`developer core-device get-motion-capabilities`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 读取设备运动能力 | 已有 | [CoreDeviceConfiguration](../iMobileDevice.Managed/RemoteXpc/CoreDeviceConfiguration.cs) | P5 |
| [`developer core-device monitor-motion-state`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 订阅设备运动状态 | 已有 | [CoreDeviceConfiguration](../iMobileDevice.Managed/RemoteXpc/CoreDeviceConfiguration.cs) | P5 |
| [`developer core-device monitor-hinge-angle`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 订阅铰链角度 | 已有 | [CoreDeviceConfiguration](../iMobileDevice.Managed/RemoteXpc/CoreDeviceConfiguration.cs) | P5 |
| [`developer core-device monitor-spatial-orientation`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 订阅空间方向 | 已有 | [CoreDeviceConfiguration](../iMobileDevice.Managed/RemoteXpc/CoreDeviceConfiguration.cs) | P5 |
| [`developer core-device screen-capture record`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | 设备端 MP4 录屏 | 已有 | [CoreDeviceRecording](../iMobileDevice.Managed/RemoteXpc/CoreDeviceRecording.cs) | P5 |
| [`developer core-device hid tap`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | Indigo 点按 | 已有 | [IndigoDigitizer](../iMobileDevice.Managed/RemoteXpc/IndigoDigitizer.cs) | P5 |
| [`developer core-device hid drag`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/developer/core_device.py) | Indigo 单指或双指拖动 | 已有 | [IndigoDigitizer](../iMobileDevice.Managed/RemoteXpc/IndigoDigitizer.cs) | P5 |
| [`developer core-device get-display-info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L387) | 查询显示信息 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device monitor-display-info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L395) | 订阅显示变化 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device query-mobilegestalt`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L404) | 查询 MobileGestalt 属性 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device get-lockstate`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L415) | 读取锁定状态 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device paste`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L423) | 读剪贴板 | 已有 | [CoreDevicePasteboard](../iMobileDevice.Managed/RemoteXpc/CoreDevicePasteboard.cs) | P5 |
| [`developer core-device copy`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L442) | 写剪贴板 | 已有 | [CoreDevicePasteboard](../iMobileDevice.Managed/RemoteXpc/CoreDevicePasteboard.cs) | P5 |
| [`developer core-device rotate`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L467) | 旋转设备 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device user-interface-style`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L481) | 读取或设置界面风格 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device list-apps`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L497) | 枚举应用 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device fetch-app-icon`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L505) | 下载应用图标 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device stream-processes`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L534) | 流式读取进程列表 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device sysdiagnose`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L542) | 生成并下载诊断归档 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer core-device screen-capture screenshot`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L597) | 通过 CoreDevice 截屏 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P5 |
| [`developer core-device hid button`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L714) | 触发具名硬件按键 | 已有 | [CoreDeviceHid](../iMobileDevice.Managed/RemoteXpc/CoreDeviceHid.cs) | P5 |
| [`developer core-device hid raw-button`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L733) | 发送原始按键事件 | 已有 | [CoreDeviceHid](../iMobileDevice.Managed/RemoteXpc/CoreDeviceHid.cs) | P5 |
| [`developer core-device universal-hid-service list-connected`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L760) | 列虚拟 HID 服务 | 已有 | [CoreDeviceHid](../iMobileDevice.Managed/RemoteXpc/CoreDeviceHid.cs) | P5 |
| [`developer core-device universal-hid-service send-report`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L768) | 发送 HID 报告 | 已有 | [CoreDeviceHid](../iMobileDevice.Managed/RemoteXpc/CoreDeviceHid.cs) | P5 |
| [`developer core-device universal-hid-service tap`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L866) | 单点触摸 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service drag`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L888) | 单指拖动 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service multi-tap`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L924) | 多点触摸 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service multi-drag`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L941) | 多指拖动 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service swipe`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L968) | 移动指针 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service session`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L988) | 执行连续手势 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service type`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1057) | 输入文本 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device universal-hid-service key`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1127) | 发送键盘按键 | 已有 | [HidCommands](../iMobileDevice.Tools/HidCommands.cs) 与 [UniversalHidSession](../iMobileDevice.Managed/RemoteXpc/UniversalHidSession.cs) | P5 |
| [`developer core-device display get-media-support-info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1168) | 查询媒体能力 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P5 |
| [`developer core-device display get-media-stream-server-status`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1176) | 查询流媒体服务状态 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P5 |
| [`developer core-device display start-video-stream`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1184) | 采集视频流 | 已有 | [CoreDeviceMedia](../iMobileDevice.Managed/RemoteXpc/CoreDeviceMedia.cs)，保存带长度前缀的 RTP 数据，视频需要 iOS 27+ | P5 |
| [`developer core-device display start-audio-stream`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1209) | 采集音频流 | 已有 | [CoreDeviceMedia](../iMobileDevice.Managed/RemoteXpc/CoreDeviceMedia.cs)，保存带长度前缀的 RTP 数据，视频需要 iOS 27+ | P5 |
| [`developer core-device display serve-web`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1234) | 提供浏览器投屏与控制（iOS 27+） | 已有 | [DisplayVideo](../iMobileDevice.Managed/RemoteXpc/DisplayVideo.cs)，单观看者 HEVC 转 MJPEG，本机可选控制、低延迟模式，macOS 使用 AudioToolbox 解码 AAC-ELD 并按需传给浏览器 | P5 |
| [`developer core-device display serve-vnc`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1383) | 提供 VNC 投屏（iOS 27+、macOS 宿主） | 已有 | [VncDisplay](../iMobileDevice.Managed/RemoteXpc/VncDisplay.cs)，RFB 3.8，支持 Raw、Hextile、尺寸变化、本机控制、可选双向文本剪贴板及 macOS 本地音频 | P5 |
| [`developer core-device location available-scenarios`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/core_device.py#L1488) | 列内置的位置模拟场景 | 已有 | [CoreDeviceClient](../iMobileDevice.Managed/RemoteXpc/CoreDeviceClient.cs) | P4 |
| [`developer wda launch`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L139) | 启动应用会话 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda tap`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L152) | 点击元素 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda press`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L192) | 触发设备按键 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda unlock`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L222) | 调用 WDA 解锁操作 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda list-items`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L241) | 列可点击元素 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda screenshot`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L360) | 通过 WDA 截屏 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda status`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L381) | 查询 Runner 状态 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda type`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L392) | 输入文本 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda swipe`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L423) | 滑动 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |
| [`developer wda window-size`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/developer/wda.py#L465) | 读取窗口尺寸 | 已有 | [WdaCommands](../iMobileDevice.Tools/WdaCommands.cs)，连接已有 WDA，或用 `--xctrunner` 通过托管 DTX 或 macOS Xcode 启动已安装的 Runner | P5 |

## diagnostics · 设备诊断

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`diagnostics restart`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/__init__.py#L44) | 重新启动 | 已有 | [`DiagnosticsRelayClient.RestartAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics shutdown`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/__init__.py#L66) | 关机 | 已有 | [`DiagnosticsRelayClient.ShutdownAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics sleep`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/__init__.py#L73) | 休眠 | 已有 | [`DiagnosticsRelayClient.SleepAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/__init__.py#L80) | 读诊断信息 | 已有 | [`DiagnosticsRelayClient.QueryDiagnosticsAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics ioregistry`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/__init__.py#L87) | 查 IORegistry | 已有 | [`DiagnosticsRelayClient.QueryIoRegistryAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics mg`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/__init__.py#L101) | 查 MobileGestalt | 已有 | [`DiagnosticsRelayClient.QueryMobileGestaltAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics battery single`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/battery.py#L21) | 电池数据快照 | 已有 | [`DiagnosticsRelayClient.GetBatteryInfoAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics battery monitor`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/battery.py#L29) | 持续采集电池数据 | 已有 | [MonitorBatteryAsync 每秒采样五个原始单位字段，支持取消](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |
| [`diagnostics battery wifi`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/diagnostics/battery.py#L53) | 读取 Wi-Fi 接口的 IORegistry 数据 | 已有 | [`DiagnosticsRelayClient.QueryIoRegistryAsync`](../iMobileDevice.Managed/Services/DiagnosticsRelayClient.cs) | P2 |

## doctor · 宿主诊断

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`doctor`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/doctor.py#L19) | 诊断主机传输能力 | 已有 | [检查主机环境、USB、配对、Bonjour、开发者模式、镜像和 RSD，支持 JSON 和退出码](../iMobileDevice.Tools/Doctor.cs) | P1 |

## lockdown · 设备属性与配对

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`lockdown recovery`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L42) | 进入恢复模式 | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P6 |
| [`lockdown service`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L52) | 连接普通服务并打开交互会话 | 已有 | [对指定 Lockdown 服务流运行 C# REPL](../iMobileDevice.Tools/ServiceShell.cs) | P1 |
| [`lockdown developer-service`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L67) | 连接开发者服务并打开交互会话 | 已有 | [使用已挂载的开发者镜像打开开发者服务流并进入 REPL](../iMobileDevice.Tools/ServiceShell.cs) | P1 |
| [`lockdown info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L82) | 读取全部设备属性 | 已有 | [`GetAllValuesAsync`](../iMobileDevice.Managed/Lockdown/LockdownClient.cs) | P1 |
| [`lockdown get`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L89) | 按域或键读取属性 | 已有 | [`GetValueAsync`](../iMobileDevice.Managed/Lockdown/LockdownClient.cs) | P1 |
| [`lockdown set`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L102) | 写属性 | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown remove`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L118) | 删除属性 | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown unpair`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L129) | 解除主机配对 | 已有 | [UnpairAsync 先请求设备移除指定 HostID，成功后清理匹配的本机记录](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown pair`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L144) | 配对并记录设备信任 | 已有 | [`PairAsync`](../iMobileDevice.Managed/Lockdown/LockdownClient.cs) 可等待设备信任并保存记录 | P1 |
| [`lockdown pair-wireless`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L213) | 无线配对 | 已有 | [WirelessPairing](../iMobileDevice.Managed/Lockdown/WirelessPairing.cs)，可指定主机或从 Bonjour 选择 Apple TV，输入设备 PIN 后完成双向 SRP 证明并保存配对凭据 | P1 |
| [`lockdown pair-supervised`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L233) | 通过监督身份配对 | 已有 | [LockdownClient](../iMobileDevice.Managed/Lockdown/LockdownClient.cs)，通过已配置的监督身份证书签署设备挑战并保存配对记录 | P1 |
| [`lockdown save-pair-record`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L250) | 导出配对记录 | 已有 | [保留原始 plist 字节及扩展字段，写入本机指定文件](../iMobileDevice.Tools/Program.cs) | P1 |
| [`lockdown date`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L263) | 读取设备时间 | 已有 | [GetDateAsync 从设备 Unix 时间戳构造本地时间](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown heartbeat`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L271) | 保持心跳 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P1 |
| [`lockdown language`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L278) | 读写语言 | 已有 | [GetLanguageAsync 与 SetLanguageAsync](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown locale`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L292) | 读写区域 | 已有 | [GetLocaleAsync 与 SetLocaleAsync](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown device-name`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L304) | 读写设备名 | 已有 | [GetDeviceNameAsync 与 SetDeviceNameAsync](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown wifi-connections`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L317) | 读写 Wi-Fi 连接开关 | 已有 | [GetWifiConnectionsAsync 与 SetWifiConnectionsAsync](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown start-tunnel`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L344) | 启动 Lockdown 隧道 | 已有 | [将 CoreDeviceProxy 的 IPv6 数据包接入系统隧道，供其他进程连接 RSD 和各服务端口](../iMobileDevice.Tools/ExternalTunnel.cs) | P1 |
| [`lockdown remotepairing`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L373) | 读取 RemotePairing 握手信息，可选择配对 | 已有 | [RemotePairingHandshake](../iMobileDevice.Managed/RemoteXpc/RemotePairingHandshake.cs)，读取原始或解码握手。`--pair` 在可信 USB 上执行配对或验证已有身份，复用[配对会话](../iMobileDevice.Managed.RemotePairing/RemotePinSession.cs) | P1 |
| [`lockdown assistive-touch`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L418) | 读写辅助触控设置 | 已有 | [GetAssistiveTouchAsync 与 SetAssistiveTouchAsync](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |
| [`lockdown auto-answer`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/lockdown.py#L434) | 设置来电自动接听 | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P1 |

## mobilesync · 同步记录

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`mobilesync dump`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mobilesync.py#L36) | 导出同步数据 | 已有 | [MobileSyncClient](../iMobileDevice.Managed/Services/MobileSyncClient.cs) | P6 |
| [`mobilesync push`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mobilesync.py#L47) | 写入同步数据 | 已有 | [MobileSyncClient](../iMobileDevice.Managed/Services/MobileSyncClient.cs) | P6 |
| [`mobilesync delete`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mobilesync.py#L70) | 删除同步数据 | 已有 | [MobileSyncClient](../iMobileDevice.Managed/Services/MobileSyncClient.cs) | P6 |

## mounter · 镜像挂载

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`mounter list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L56) | 列已挂载的镜像 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter lookup`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L73) | 查镜像状态 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter umount-developer`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L91) | 卸载传统开发者镜像 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter umount-personalized`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L104) | 卸载个性化镜像 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter mount-developer`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L121) | 挂载传统镜像 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter mount-personalized`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L154) | 挂载个性化镜像 | 已有 | [PersonalizedDeveloperImage](../iMobileDevice.Managed/Services/PersonalizedDeveloperImage.cs) | P4 |
| [`mounter auto-mount`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L197) | 自动选择并挂载镜像 | 已有 | [PersonalizedDeveloperImage](../iMobileDevice.Managed/Services/PersonalizedDeveloperImage.cs)，按系统与设备能力选择传统、个性化 DMG 或 Cryptex，支持按需下载、替换和自动建 USB 隧道 | P4 |
| [`mounter query-developer-mode-status`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L284) | 读取开发者模式状态 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter query-nonce`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L292) | 查询 nonce | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter query-personalization-identifiers`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L309) | 查询个性化标识 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter query-personalization-manifest`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L317) | 查询个性化清单 | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter roll-personalization-nonce`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L330) | 更新个性化 nonce | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |
| [`mounter roll-cryptex-nonce`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/mounter.py#L338) | 更新 Cryptex nonce | 已有 | [MobileImageMounterClient](../iMobileDevice.Managed/Services/MobileImageMounterClient.cs) | P4 |

## notification · 系统通知

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`notification post`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/notification.py#L60) | 发布通知 | 已有 | [`NotificationProxyClient.PostAsync`](../iMobileDevice.Managed/Services/NotificationProxyClient.cs) | P2 |
| [`notification observe`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/notification.py#L75) | 订阅指定通知 | 已有 | [`NotificationProxyClient.ObserveAsync / WatchAsync`](../iMobileDevice.Managed/Services/NotificationProxyClient.cs) | P2 |
| [`notification observe-all`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/notification.py#L93) | 订阅全部支持的通知 | 已有 | [`NotificationProxyClient.ObserveAsync`](../iMobileDevice.Managed/Services/NotificationProxyClient.cs) 配合 [`NotificationProxyNames`](../iMobileDevice.Managed/Services/NotificationProxyClient.cs) | P2 |
| [`notification get-state`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/notification.py#L110) | 读取 Darwin 通知状态（iOS 27.2+） | 已有 | [RemoteDeviceServices](../iMobileDevice.Managed/RemoteXpc/RemoteDeviceServices.cs) | P2 |
| [`notification set-state`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/notification.py#L121) | 写入并保持 Darwin 通知状态（iOS 27.2+） | 已有 | [RemoteDeviceServices](../iMobileDevice.Managed/RemoteXpc/RemoteDeviceServices.cs) | P2 |

## pcap · 网络抓包

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`pcap`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/pcap.py#L47) | 采集设备网络包，可保存为 pcapng | 已有 | [DeviceTrafficCapture](../iMobileDevice.Managed/Services/DeviceTrafficCapture.cs) | P5 |

## power-assertion · 电源管理

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`power-assertion`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/power_assertion.py#L18) | 持有设备电源断言 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P6 |

## processes · 进程

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`processes ps`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/processes.py#L18) | 列出进程 | 已有 | [`OsTraceClient.GetPidListAsync`](../iMobileDevice.Managed/Services/OsTraceClient.cs) | P2 |
| [`processes pgrep`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/processes.py#L25) | 按名称检索进程 | 已有 | [`OsTraceClient.FindProcessesAsync`](../iMobileDevice.Managed/Services/OsTraceClient.cs) | P2 |

## profile · 配置与监督

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`profile list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L27) | 列配置描述文件 | 已有 | [`MobileConfigClient.GetProfileListAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile install`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L34) | 安装描述文件 | 已有 | [`MobileConfigClient.InstallProfileAsync / InstallProfileFileAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile cloud-configuration`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L64) | 查询或写入云监督配置 | 已有 | [`MobileConfigClient.GetCloudConfigurationAsync / SetCloudConfigurationAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile download-cloud-configuration`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L83) | 让设备下载并应用 DEP 配置 | 已有 | [`MobileConfigClient.DownloadAndApplyCloudConfigurationAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile store`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L103) | 存储描述文件 | 已有 | [`MobileConfigClient.StoreProfileAsync / GetStoredProfileAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile remove`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L116) | 移除描述文件 | 已有 | [`MobileConfigClient.RemoveProfileAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile set-wifi-power`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L126) | 切换 Wi-Fi 电源 | 已有 | [`MobileConfigClient.SetWiFiPowerStateAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile erase-device`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L136) | 通过配置服务抹除设备 | 已有 | [`MobileConfigClient.EraseDeviceAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile create-keybag`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L161) | 创建监督密钥材料 | 已有 | [ManagedProfiles](../iMobileDevice.Managed/Services/ManagedProfiles.cs) | P2 |
| [`profile supervise`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L182) | 应用监督配置 | 已有 | [检查激活状态，注册监督证书并写入组织及设置助理配置](../iMobileDevice.Managed/Lockdown/DeviceActivation.cs) | P2 |
| [`profile install-wifi-profile`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L219) | 安装 Wi-Fi 配置 | 已有 | [InstallWifiProfileAsync](../iMobileDevice.Managed/Services/ManagedProfiles.cs) | P2 |
| [`profile install-http-proxy`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L245) | 安装 HTTP 代理配置 | 已有 | [InstallHttpProxyAsync](../iMobileDevice.Managed/Services/ManagedProfiles.cs) | P2 |
| [`profile remove-http-proxy`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L271) | 移除代理配置 | 已有 | [RemoveHttpProxyAsync](../iMobileDevice.Managed/Services/ManagedProfiles.cs) | P2 |
| [`profile install-restrictions-profile`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L278) | 安装限制描述文件 | 已有 | [InstallRestrictionsProfileAsync](../iMobileDevice.Managed/Services/ManagedProfiles.cs) | P2 |
| [`profile request-unlock-token`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L316) | 请求解锁令牌 | 已有 | [`MobileConfigClient.RequestUnlockTokenAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile clear-passcode`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L337) | 执行管理端清除口令操作 | 已有 | [`MobileConfigClient.ClearPasscodeAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile clear-restrictions-password`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L361) | 清除限制口令 | 已有 | [`MobileConfigClient.ClearRestrictionsPasswordAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile security-info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L375) | 读取安全信息 | 已有 | [`MobileConfigClient.GetSecurityInfoAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |
| [`profile set-wallpaper`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/profile.py#L389) | 设置墙纸 | 已有 | [`MobileConfigClient.SetWallpaperAsync`](../iMobileDevice.Managed/Services/MobileConfigClient.cs) | P2 |

## provision · 签名描述文件

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`provision install`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/provision.py#L24) | 安装签名描述文件 | 已有 | [`MisagentClient.InstallAsync / InstallFileAsync`](../iMobileDevice.Managed/Services/MisagentClient.cs) | P2 |
| [`provision remove`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/provision.py#L35) | 移除指定文件 | 已有 | [`MisagentClient.RemoveAsync`](../iMobileDevice.Managed/Services/MisagentClient.cs) | P2 |
| [`provision clear`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/provision.py#L45) | 清理全部文件 | 已有 | [`MisagentClient.ClearAsync`](../iMobileDevice.Managed/Services/MisagentClient.cs) | P2 |
| [`provision list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/provision.py#L53) | 列签名描述文件 | 已有 | [`MisagentClient.ListAsync`](../iMobileDevice.Managed/Services/MisagentClient.cs) | P2 |
| [`provision dump`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/provision.py#L60) | 导出签名描述文件 | 已有 | [`MisagentClient.DumpAsync`](../iMobileDevice.Managed/Services/MisagentClient.cs) | P2 |

## remote · 远程服务与隧道

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`remote tunneld`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L102) | 运行共享隧道服务 | 已有 | [TunnelDaemon](../iMobileDevice.Tools/TunnelDaemon.cs)，维护 TCP 或 Wi-Fi QUIC 隧道，提供 HTTP 列表和显式开启的本机 `/connect` WebSocket 中继，Unix 支持后台模式 | P1 |
| [`remote browse`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L179) | 发现远程设备 | 已有 | [PairedRemoteDiscovery](../iMobileDevice.Managed/Bonjour/PairedRemoteDiscovery.cs)，合并 Bonjour 与配对记录，macOS 可选 [remotepairingd](../iMobileDevice.Tools/NativeDevices.cs) 直接列出设备 | P1 |
| [`remote rsd-info`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L208) | 读取 RSD 属性和服务表 | 已有 | [可从指定 HOST、PORT 或用户态隧道取得完整握手字典](../iMobileDevice.Managed/RemoteXpc/RemoteServiceDiscoveryClient.cs) | P1 |
| [`remote auxiliary-metadata`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L214) | 读取附加元数据 | 已有 | [RemoteServiceDiscoveryClient](../iMobileDevice.Managed/RemoteXpc/RemoteServiceDiscoveryClient.cs)，解码 RSD 握手数据，macOS 可通过 `--native` 读取配对服务中的 deviceKVSData | P1 |
| [`remote start-tunnel`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L349) | 建立远程隧道 | 已有 | [ExternalTunnel](../iMobileDevice.Tools/ExternalTunnel.cs) 和 [PairingChannel](../iMobileDevice.Managed.RemotePairing/PairingChannel.cs)，支持 USB 和 usbmux 网络 TCP、配对后的 Wi-Fi 或 USB RSD TCP/QUIC 及 macOS 原生隧道 | P1 |
| [`remote pair`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L508) | 远程配对 | 已有 | [RemotePinSession](../iMobileDevice.Managed.RemotePairing/RemotePinSession.cs)，通过 PIN 双向验证、保存身份并检查已配对设备，可显式请求远程解锁密钥并写入配对记录 | P1 |
| [`remote pair-host`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L564) | 广播本机并接受设备发起的配对（iOS 27+） | 已有 | [RemotePinCommands](../iMobileDevice.Tools/RemotePinCommands.cs) 通过[内置 DNS-SD](../iMobileDevice.Managed/Bonjour/PairableHostAdvertisement.cs) 广播。用户在设备上输入主机 PIN 后验证双方身份并保存记录，支持超时和取消 | P1 |
| [`remote delete-pair`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L639) | 清理远程配对记录 | 已有 | [RemotePairingRecords](../iMobileDevice.Managed/RemoteXpc/RemotePairingRecords.cs) | P1 |
| [`remote service`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/remote.py#L651) | 连接 RemoteXPC 服务并打开会话 | 已有 | [连接所选 RSD 服务，在 C# 会话中收发 RemoteXPC 消息](../iMobileDevice.Tools/ServiceShell.cs) | P1 |

## restore · 固件更新与恢复

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`restore enter-dfu`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L548) | 引导进入 DFU | 已有 | [DfuGuide](../iMobileDevice.Tools/DfuGuide.cs)，按机型引导按键，用 libirecovery 或 macOS I/O Registry 识别 DFU 和 KIS，按 ECID 核对设备 | P6 |
| [`restore shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L554) | 打开 Recovery/DFU 的 iBoot 会话 | 已有 | [RecoveryCommands](../iMobileDevice.Tools/RecoveryCommands.cs)，C# 交互会话提供机型、ECID、Nonce 与 USB 模式，`--iboot` 可向 Recovery 控制台逐行发送命令并读取响应 | P6 |
| [`restore enter`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L568) | 进入恢复模式 | 已有 | [RecoveryCommands](../iMobileDevice.Tools/RecoveryCommands.cs) | P6 |
| [`restore exit`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L576) | 退出恢复模式 | 已有 | [RecoveryCommands](../iMobileDevice.Tools/RecoveryCommands.cs) | P6 |
| [`restore restart`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L630) | 重启设备 | 部分 | [RecoveryCommands](../iMobileDevice.Tools/RecoveryCommands.cs)，支持正常、RSD 与 Recovery 重启。macOS `--vdm` 可调用 macvdmtool，仅处理能核对 ECID 的 RID 0 端口，其他端口待补 | P6 |
| [`restore tss`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L678) | 请求固件签名票据 | 已有 | [FirmwareSource](../iMobileDevice.Tools/FirmwareSource.cs)，选择和校验固件，用 [FirmwareSigning](../iMobileDevice.Managed/Recovery/FirmwareSigning.cs) 请求正常或 Recovery 设备的 AP IMG4 票据，正常模式有预检信息时附加基带和 eUICC 参数 | P6 |
| [`restore preflight`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L694) | 读取恢复预检信息 | 已有 | [LockdownSettings](../iMobileDevice.Managed/Lockdown/LockdownSettings.cs) | P6 |
| [`restore preflight-requests`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L714) | 取得预检请求 | 已有 | [FirmwareSource](../iMobileDevice.Tools/FirmwareSource.cs)，支持 USB/RSD、IPSW 选择与下载，以设备端预检服务汇总各 updater 的请求、标签和失败记录 | P6 |
| [`restore ramdisk`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L739) | 启动恢复 RAM disk | 部分 | [RecoveryCommands](../iMobileDevice.Tools/RecoveryCommands.cs)，支持 `--dry-run` 预检构建与 RAM disk，macOS 可自动选中唯一的 Recovery 设备，按 ECID 和 Update 变体调用 idevicerestore 启动官方 RAM disk。尚缺独立的托管启动流程 | P6 |
| [`restore update`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/restore.py#L747) | 更新固件或抹除恢复 | 部分 | [RecoveryCommands](../iMobileDevice.Tools/RecoveryCommands.cs)，支持 `--dry-run`，验证硬件型号、ECID、变体、OS 镜像和 Update/Erase 行为，由 idevicerestore 执行更新或显式抹除。尚缺全自动外设 TSS 和完整托管恢复编排 | P6 |

## springboard · 主屏

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`springboard shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L41) | SpringBoard 交互会话 | 已有 | [在同一交互会话中调用 SpringBoardServicesClient](../iMobileDevice.Tools/ServiceShell.cs) | P2 |
| [`springboard icon`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L54) | 导出应用图标 | 已有 | [`SpringBoardServicesClient.GetIconPngDataAsync`](../iMobileDevice.Managed/Services/SpringBoardServicesClient.cs) | P2 |
| [`springboard orientation`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L65) | 读取界面方向 | 已有 | [`SpringBoardServicesClient.GetInterfaceOrientationAsync`](../iMobileDevice.Managed/Services/SpringBoardServicesClient.cs) | P2 |
| [`springboard wallpaper-home-screen`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L72) | 读取主屏墙纸 | 已有 | [`SpringBoardServicesClient.GetHomeScreenWallpaperPngDataAsync`](../iMobileDevice.Managed/Services/SpringBoardServicesClient.cs) | P2 |
| [`springboard wallpaper-preview-image`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L88) | 读取墙纸预览 | 已有 | [`SpringBoardServicesClient.GetWallpaperPreviewImageAsync`](../iMobileDevice.Managed/Services/SpringBoardServicesClient.cs) | P2 |
| [`springboard homescreen-icon-metrics`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L110) | 读取主屏图标布局指标 | 已有 | [`SpringBoardServicesClient.GetHomeScreenIconMetricsAsync`](../iMobileDevice.Managed/Services/SpringBoardServicesClient.cs) | P2 |
| [`springboard state get`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/springboard.py#L35) | 读取当前图标布局 | 已有 | [`SpringBoardServicesClient.GetIconStateAsync / SetIconStateAsync`](../iMobileDevice.Managed/Services/SpringBoardServicesClient.cs) | P2 |

## syslog · 日志

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`syslog sandbox`](https://github.com/doronz88/pymobiledevice3/blob/9a42d13e82e82fae267158fd643db0c4d490fc38/pymobiledevice3/cli/syslog.py) | 订阅沙盒拒绝记录 | 部分 | [SandboxViolation](../iMobileDevice.Managed/Services/SandboxViolation.cs) 支持按目标 PID 和进程名过滤。通过内置 Kdebug 表给常见 syscall 附加名称，尚缺各内核版本的完整参数表 | P5 |
| [`syslog live-old`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/syslog.py#L72) | 接收传统 syslog | 已有 | [`SyslogRelayClient.WatchLinesAsync`](../iMobileDevice.Managed/Services/SyslogRelayClient.cs) | P2 |
| [`syslog live`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/syslog.py#L309) | 接收统一日志 | 已有 | [`OsTraceClient.WatchSyslogAsync`](../iMobileDevice.Managed/Services/OsTraceClient.cs) | P2 |
| [`syslog collect`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/syslog.py#L475) | 导出日志归档 | 已有 | [`OsTraceClient.CreateArchiveAsync / CreateArchiveToFileAsync`](../iMobileDevice.Managed/Services/OsTraceClient.cs) | P2 |

## usbmux · USB 连接

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`usbmux forward`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/usbmux.py#L26) | 本地端口监听及双向转发 | 已有 | [双向 TCP 转发、多客户端、断线清理、半关闭及 Unix 后台模式](../iMobileDevice.Tools/ForwardCommand.cs) | P1 |
| [`usbmux list`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/usbmux.py#L80) | 枚举 USB 和网络设备 | 已有 | [`ListDevicesAsync / ListDevicesByConnectionTypeAsync`](../iMobileDevice.Managed/Usbmuxd/UsbmuxdClient.cs) 列出 daemon 已发现的连接；[`InspectAsync`](../iMobileDevice.Managed/Diagnostics/DeviceConnectionDiagnostics.cs) 提供每条连接的设备摘要和独立诊断结果 | P1 |

## webinspector · 浏览器和 WebView

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`webinspector opened-tabs`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/webinspector.py#L220) | 列 Safari/WebView 页面 | 已有 | [WebInspectorPages](../iMobileDevice.Managed/Services/WebInspectorPages.cs) | P5 |
| [`webinspector launch`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/webinspector.py#L245) | 通过自动化会话在 Safari 打开 URL | 已有 | [SafariNavigation](../iMobileDevice.Managed/Services/SafariNavigation.cs)，在 Safari 远程自动化窗口打开给定 URL，支持设置超时，退出命令时关闭窗口 | P5 |
| [`webinspector shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/webinspector.py#L305) | 打开可驱动 Safari 的交互式会话 | 已有 | [SafariBrowser](../iMobileDevice.Managed/Services/SafariNavigation.cs) 和 [SafariElement](../iMobileDevice.Managed/Services/SafariElements.cs)，在交互会话中操作窗口、框架、元素、Cookie、对话框、脚本和组合输入 | P5 |
| [`webinspector js-shell`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/webinspector.py#L351) | 执行页面 JavaScript | 已有 | [SafariNavigation](../iMobileDevice.Managed/Services/SafariNavigation.cs)，可按应用和页面附着[检查会话](../iMobileDevice.Managed/Services/WebInspectorSession.cs)，执行 JavaScript、显示控制台事件，另支持新建自动化窗口 | P5 |
| [`webinspector cdp`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/webinspector.py#L424) | 提供 CDP 桥接 | 部分 | [SafariCdpDiscovery](../iMobileDevice.Managed/Services/SafariCdpDiscovery.cs)，支持页面和浏览器 WebSocket、手动和自动附着、会话路由、控制台、PNG 截图、布局、属性、条件断点、暂停堆栈、主世界预加载脚本、Promise、目标恢复、CPU 采样、堆快照和事件时间线。隔离世界仍不支持，部分调试域仍按 WebKit 原生格式转发 | P5 |

## idam · 设备音频与 MIDI

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`idam configuration-inquiry`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/idam.py#L26) | 查询设备音频/MIDI 配置 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P6 |
| [`idam enable`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/idam.py#L34) | 启用连接 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P6 |
| [`idam disable`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/idam.py#L42) | 禁用连接 | 已有 | [DeviceServiceOperations](../iMobileDevice.Managed/Services/DeviceServiceOperations.cs) | P6 |

## version · 工具版本

| 上游操作及源码 | 用户操作 | Managed | C# 入口或已知边界 | 阶段 |
| --- | --- | --- | --- | --- |
| [`version`](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/cli/version.py#L7) | 查询已安装的工具版本 | 已有 | 读取包版本或程序集的 `AssemblyInformationalVersionAttribute` | P0 |
