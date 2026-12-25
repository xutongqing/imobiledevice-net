# iMobileDevice.Managed 与 pymobiledevice3 的差距

2026-12-25 核对了项目固定版本 [9d54c30](https://github.com/doronz88/pymobiledevice3/tree/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2) 与上游 [9a42d13](https://github.com/doronz88/pymobiledevice3/tree/9a42d13e82e82fae267158fd643db0c4d490fc38)。以原表的代表性操作为准。方法签名、输出格式、可选参数和真机适配需要单独核对。

| 范围 | 已提供 | 部分覆盖 | 合计 |
| --- | ---: | ---: | ---: |
| [SDK 与协议](managed-api-parity.md) | 110 | 4 | 114 |
| [固定基线命令](managed-parity.md) | 299 | 4 | 303 |
| 本轮发现的上游新增命令 | 9 | 1 | 10 |

SDK 和 CLI 共用实现，两张表的缺口有重叠。原 SDK 清单中，第 1～18 项已在前一批处理。这次复核剩余 22 项，18 项达到原表所列的代表性能力，4 项仍有差距。部分旧系统传输、设备查询和内存限制接口此前就已存在，本次修正了其记录。

## 七个阶段

| 优先级 | 可以使用的能力和本轮变化 | 验收条件 |
| --- | --- | --- |
| 1～5 识别和连接 | USB、Wi-Fi、配对、连接选择和诊断沿用上一批。按 UDID 选择，避免多机时操作错误的设备 | 不同系统及有线、无线切换需实机复测 |
| 6～8 文件和备份 | 增量传输期间保留工作副本里的旧 Info.plist，成功后更新备份日期。列目录时复用枚举返回的属性，过滤其他设备目录，拒绝符号链接 | 仍需足够磁盘空间。恢复验收需要独立测试设备和有效备份 |
| 9～14 新系统通信 | RemoteXPC 正确区分文件传输起始帧与内容，支持起始帧先到或后到。分片回复在缓冲区内解析 | 通过模拟 RSD 和真实回环套接字验证，仍需多版本设备联验 |
| 15～18 文件、应用与诊断 | 延续已有 AFC、应用和诊断能力。新增沙盒拒绝日志、按进程过滤、实时日志本地符号解析 | 符号文件 UUID 必须匹配。数字参数保留原始值 |
| 19～30 开发与自动化 | DTX 通道与声明式代理、无障碍按压、进程控制与事件、网络计数器、硬件与性能数据库、SDK 符号解析、Safari 性能分析、屏幕录制、单指和双指触控 | 服务受开发者模式、已挂载镜像、应用权限和机型限制 |
| 31～36 媒体与其他服务 | SDK 提供浏览器和 VNC 服务、流参数协商、按标识停止、辅助显示配置。增加伴随设备监听、属性读取和转发，开发者镜像分步上传与挂载、签名 Cryptex 安装和标准激活会话 | [USB、无线投屏与录像](managed-mirroring.md)支持本机单人观看，无声音或控制。Windows 驱动仍需对应主机实测。CoreDevice 视频模式按 iOS 27+ 处理，单观看者，控制只允许回环地址。音频依赖 macOS，VNC 视频依赖 FFmpeg。伴随服务需配套设备 |
| 37～40 固件与恢复 | libirecovery 按 ECID 传输文件、重连、读取返回码。按选定的构建身份提供组件和票据响应，支持清单规则和合并外设签名请求 | 完整刷机依赖 idevicerestore 和 Apple 授权。仅离线验证，未对手机执行固件操作 |

## 新增入口

以下命令假定已安装工具并选择了目标设备。多台设备时追加 `--udid UDID`，已知远程服务地址时可在 CoreDevice 命令后追加 `--rsd HOST,PORT`。持续订阅使用 Ctrl+C 结束。铰链角度和空间方向需设备声明对应能力。

```sh
imobiledevice developer core-device get-auth-listing-identifiers
imobiledevice developer core-device monitor-standby-state
imobiledevice developer core-device get-motion-capabilities
imobiledevice developer core-device monitor-motion-state
imobiledevice developer core-device monitor-hinge-angle --threshold 1 --interval 0.1
imobiledevice developer core-device monitor-spatial-orientation --threshold 1 --interval 0.1
imobiledevice syslog sandbox --process-name Demo --format json
imobiledevice syslog live --symbols ./Symbols --image-offset --format json
```

录屏会在设备端启动编码器，结束后传回文件，传输成功才替换目标文件。省略时长时用 Ctrl+C 停止并保存。触控命令会实际操作屏幕，坐标范围为 0～1。第二组坐标依次是第二个触点的起点和终点。

```sh
imobiledevice developer core-device screen-capture record ./demo.mp4 --duration 10 --codec hevc
imobiledevice developer core-device hid tap 0.5 0.5
imobiledevice developer core-device hid drag 0.25 0.5 0.1 0.5 --second 0.75,0.5,0.9,0.5 --duration 0.4
```

`restore tss` 新增可重复的 `--peripheral-request FILE.plist`。仅传入与当前目标和构建匹配的外设参数。请求会发送至 Apple，包含设备相关标识和参数。若携带的 ApECID 不匹配会拒绝，合并时保留主处理器请求字段。只有收到签名服务明确拒绝才回退为单独请求 AP 票据，网络故障或用户取消不会触发回退。成功取得 AP 票据不保证所有外设票据都已返回。此入口不执行更新或抹除。

## 剩余范围

| 涉及条目 | 尚缺能力 |
| --- | --- |
| browser_debugger / webinspector cdp | Safari 本机调试桥可用，支持 CPU 样本、堆快照、GC 和事件时间线。仍缺真实隔离世界、自定义采样间隔、完整 Chrome 调试域与部分跟踪模式。不会把隔离脚本静默注入主页面 |
| syslog sandbox | 能解析拒绝事件、重复次数及常见 syscall 名称。内置 Kdebug 表不区分完整的内核版本，未覆盖各版本的全部数字参数。syslog live 目前仅支持本地符号目录 |
| restore restart | USB-C VDM 重启限受支持的 macOS 工具和可核对 ECID 的 RID 0 端口 |
| Restore / restore ramdisk / restore update | 缺少完整托管的恢复状态机和 AEA 工作流。已签名组件和普通文件可由 SDK 处理，完整启动、更新或抹除仍走外部后端 |
| Recovery / TSSRequest | 尚缺所有芯片的外设预检自动组装、请求变化时的票据缓存策略、独立本地策略和 RecoveryOS 签名全流程 |

其他上游选项仍需逐项比对，尤其是多屏运行时切换、音视频丢包恢复、远端符号服务器和多平台设备连接。这里的计数不能当作逐参数或逐机型兼容率。

## 真机复测

在 iOS 18.7.12 的 iPhone XS Max 上，通过 USB 验证了 Lockdown 读取、诊断与日志等两项只读端到端测试，以及命令行的镜像查询、实时日志和备份空间检查。没有配对手表时，手机的 GetDeviceRegistry 会返回 NoPairedWatches。列表查询已按空数组处理，其他命令及权限错误仍会报告失败。该设备启用了开发者模式，但未挂载开发者镜像。

空间检查时，测试目录所在卷可用约 82.8 GiB，手机数据区已用约 164.3 GiB。后者不等同于备份大小。此前全量备份收到了设备返回的 105 空间不足错误，本轮没有发起新的全量、增量或恢复操作。

## 验证方法

使用 .NET 8 SDK 构建解决方案，再运行 `dotnet test iMobileDevice.Managed.Tests -c Release`。测试覆盖命令与对照表一致性、回环协议、文件传输顺序、手势取消、日志、性能分析、备份元数据、伴随服务和模拟固件包。iOS 18 真机已验证 Wi-Fi 连接、个性化开发者镜像挂载和卸载、[USB 和无线投屏、截图与录像](managed-mirroring.md)、共享文档读写及未签名 IPA 拒绝。有效签名应用的安装、升级与卸载，设备端录制编码、真实伴随设备、激活、恢复和刷机仍待验证。
