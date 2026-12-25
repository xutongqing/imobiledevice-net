# 37 个命令的补充实现与验收

2026-12-12 按[逐项对照表](managed-parity.md)复核。37 个命令均有功能改动，其中 33 个补齐了原表列出的操作，4 个仍有范围限制。每一行的状态指代码覆盖程度。测试环境和未验证条件单列在后面。

## 开发者服务和自动化

以下示例假设已经安装 `imobiledevice`，使用已配对设备。开发者服务需要相应的开发者模式和开发者镜像。`RUNNER_BUNDLE` 和 `APP_BUNDLE` 分别替换为已签名安装的测试 Runner 和目标应用的 Bundle ID。

```sh
imobiledevice developer dvt xcuitest RUNNER_BUNDLE --runner managed --target-bundle-id APP_BUNDLE
imobiledevice developer wda status --xctrunner RUNNER_BUNDLE --runner managed
imobiledevice developer dvt core-profile-session live --count 10
imobiledevice developer dvt core-profile-session parse-live --syscall read --max-lag 3 --json --count 10
imobiledevice developer dvt core-profile-session stackshot --process SpringBoard --symbols ./Symbols --json
imobiledevice developer fetch-symbols download ./Symbols --cache-only
```

- `--runner managed` 通过 DTX 启动 Runner。macOS 使用普通 USB 连接时默认选择 Xcode，其他平台或显式 RSD 使用托管路径。WDA 仍需要 usbmux 访问该设备。已有运行中的 WDA 时可省略 `--xctrunner`。
- `developer shell SERVICE` 可选具体 DTX 服务。`amfi enable-developer-mode` 会请求重启，只有显式指定 `--enable-post-restart` 才等待同一设备重新出现。请按设备提示解锁和确认。
- `live` 优先使用 v3 记录提供的时间。缺少设备时钟的独立 RSD 会话按宿主机时间估算。`parse-live` 可指定 `--event`、`--color`，设置 `--max-lag` 后可另加 `--no-skip-behind` 在滞后时终止。
- `parse-live` 的[字段表](../iMobileDevice.Tools/Data/KdebugFields.tsv)参考 [XNU 系统调用声明](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/kern/syscalls.master)和 [pykdebugparser 1.10.0](https://pypi.org/project/pykdebugparser/1.10.0/)，列出 463 个 BSD 调用的布局。文件路径来自同线程的 VFS 记录，磁盘完成事件用缓冲区标识关联发起线程。字段是设备记录的数值，指针不会被解引用。缺少布局的事件保留原始参数。
- 下载到自定义目录默认保存原始共享缓存。在 macOS 上用 `--extract` 调用[系统提取器](https://github.com/apple-oss-distributions/dyld/blob/main/other-tools/dsc_extractor.cpp)，需要 Xcode Command Line Tools。未指定目录时 macOS 默认提取至 DeviceSupport。`--symbols` 读取已提取的薄 Mach-O 64 位文件，`--cache-slide` 接受十六进制共享缓存偏移。无法匹配时保留原始地址。
- `webinspector js-shell --page APP:ID` 附着可检查页面。多个页面匹配时命令会提示可选标识。`--automation` 新建自动化窗口。`webinspector cdp` 的 `/json/list` 提供页面 WebSocket，浏览器 WebSocket 支持手动附着、释放和 `Target.setAutoAttach`（`flatten=true`，可按目标类型过滤）。默认附着时页面继续运行，`waitForDebuggerOnStart` 会请求设备暂停，实际结果以设备回报为准。需要设备开启 Web Inspector。

在 `webinspector shell` 的 C# 会话内可以直接使用元素。以下命令只读取页面标题和第一个链接的文字。

```csharp
await Service.TitleAsync()
var link = await Service.FindElementAsync("a", SafariLocator.Css, Token);
if (link != null) Console.WriteLine(await link.TextAsync(Token));
```

`FindElementAsync` 和 `FindElementsAsync` 支持 CSS、XPath、ID、名称、标签、类和链接文字。可以通过元素执行 `ClickAsync`、`TouchAsync` 或 `SendKeysAsync`。`PerformActionsAsync` 接受 [WebKit Automation](https://github.com/WebKit/WebKit/blob/main/Source/WebKit/UIProcess/Automation/Automation.json) 的输入源与步骤。跨窗口、框架或会话使用元素会报错。

## 配对、隧道和媒体

- macOS 的 `bonjour rsd --native` 优先匹配同一 USB 接口上由 `remoted` 建立的 RSD 连接，要求接口、IPv6 作用域及服务端口一致。未找到活动连接时再查询邻居表。发现结果不代表可以同时打开第二条系统连接。`remote browse --native` 和 `remote auxiliary-metadata --native` 通过 Apple 配对服务取数。`remote start-tunnel --native` 持有系统隧道，核对 RSD 的设备标识后才输出地址，退出时释放。原生配对接口使用系统框架和 Xcode Command Line Tools。
- `lockdown remotepairing --pair` 需要已信任的 USB 连接，可能写入新配对记录。`remote pair` 使用设备显示的 PIN。只有显式指定 `--remote-unlock` 才会额外请求密钥并将其保存在配对记录中。
- 旧版 USB RSD 可使用 `remote start-tunnel --connection-type usb --protocol quic`，也可以用 `--rsd HOST PORT` 明确指定已发现的 RSD 服务。需要设备提供 RemotePairing 的 XPC 隧道服务且本机保存该设备的配对密钥。此命令不会自动配对。普通 USB 默认走 Lockdown 的 TCP 代理。
- Wi-Fi 默认使用 TCP。已配对且支持 [RemotePairing QUIC](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/remote/tunnel_service.py) 的设备可指定 `--connection-type wifi --protocol quic`，需要可加载的 [libquiche](https://github.com/cloudflare/quiche) C 接口。本地验证使用 0.30.1。QUIC 控制通道验证已配对的设备，数据通道使用自签名证书。`--quic-peer-sha256` 可指定预先核实的 64 位十六进制证书摘要，省略时只提示摘要。请在可信网络上使用。
- `remote tunneld --websocket` 仅限本机。`/connect?udid=DEVICE_ID` 使用已发布的 RSD 端口，可用 `port` 指定该设备的服务端口。Unix 上 `--daemonize` 在成功绑定后输出子进程号。常驻 Wi-Fi 模式还需 `--udid`。
- macOS 连接低于 iOS 27 的 USB 手机时，`serve-web` 可以[本机静音查看屏幕](managed-cli.md)。CoreDevice 视频模式的 `serve-web` 和 `serve-vnc` 需要兼容设备和 FFmpeg，支持 `--low-latency`。macOS 浏览器可点按启用声音，`--no-audio` 关闭此入口。VNC 的 `--audio` 依赖 ffplay，在主机播放。`--control --share-clipboard` 仅允许本机连接，双向同步文字，支持 [RFB Extended Clipboard](https://github.com/rfbproto/rfbproto/blob/master/rfbproto.rst) 的客户端可传输中文。默认不传剪贴板。

## 恢复与签名

`restore tss` 支持选择 ECID，读取 Recovery 的 AP 和 SEP Nonce。正常模式下设备提供相应预检信息时，加入基带和 eUICC 签名参数。`restore shell --iboot` 直接发送命令，部分命令可改变设备状态。macOS 的 `enter-dfu` 可从 I/O Registry 识别 KIS。使用 `--vdm` 时要求提供 ECID 和安装 macvdmtool。

`restore ramdisk` 与 `restore update` 会改变设备状态，依赖宿主 [idevicerestore](https://github.com/libimobiledevice/idevicerestore/blob/master/src/idevicerestore.c)。macOS 可选择唯一的 Recovery 设备，其他平台恢复模式下需指定 ECID。`--variant` 需匹配设备和操作，只有 `restore update --erase` 可选择抹除构建。实际更新前请备份数据。

## 尚未对齐的 4 项

| 命令 | 缺口 |
| --- | --- |
| `restore restart` | macvdmtool 限于可验证 ECID 的 RID 0 端口 |
| `restore ramdisk` | 传输与引导仍由宿主工具执行 |
| `restore update` | SDK 支持已有数据通道上的构建身份回复和 ASR 文件系统传输。完整引导、恢复编排和外设票据批处理待补 |
| `webinspector cdp` | 已覆盖控制台、截图、属性、断点、暂停堆栈和缓存开关。支持主世界启动脚本和恢复已暂停的目标，隔离上下文和部分调试域仍未对齐 |

## 验证范围

- 本地用 .NET 8 Release 运行解决方案、生成器与 Managed 测试。可选的 QUIC 回环用例需要将 libquiche 加入原生库搜索路径并设置 `IMOBILEDEVICE_TEST_QUIC=1`。它在本机进行握手，交换 CDTunnel 参数和 1420 字节 IPv6 报文。音频用例在 macOS 上解码 440 Hz 的 AAC-ELD 样本并检查帧长和振幅。
- 一台已配对 iOS 18.7.12 设备通过 macOS USB 原生枚举、配对服务发现和附加元数据读取。还验证了 DVT 进程采样和取消、断线、RSD 截屏，以及 `oslog`、`live`、`parse-live`（含 `--event MACH_SCHED`）、`callstacks-live` 和按进程筛选的 `stackshot`。未将设备标识、日志内容或截屏写入仓库。
- XCTest 和 Web Inspector 使用模拟协议对端。CDP 测试在本机 WebSocket 上验证按类型过滤、自动附着、转发和释放。未在真机上启动签名 Runner、建立新配对、切换开发者模式或写入剪贴板。未验证 iOS 27+ 实时投屏、旧版设备 QUIC、实际共享缓存提取、Apple 签发票据和固件恢复。没有执行设备重启、刷机、抹除或恢复。
