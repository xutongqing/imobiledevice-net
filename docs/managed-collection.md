# 已配对 iOS 设备的逻辑采集与离线复核

用 .NET 8 从指定 USB 设备采集资料。每次运行生成一个独立目录，其中包含请求范围、主机 UTC 起止时间、设备报告的文件属性、来源、文件字节数、SHA-256 及逐项错误。只运行设备信息采集时只需传 UDID 和输出目录。目录须为空或尚未创建。

```bash
dotnet run -c Release --project iMobileDevice.Collect -- collect "$UDID" ./case-001 --afc /Downloads
dotnet run -c Release --project iMobileDevice.Collect -- verify ./case-001
dotnet run -c Release --project iMobileDevice.Collect -- timeline ./case-001 > ./case-001-timeline.jsonl
```

也可以将 `iMobileDevice.Collect` 打成 .NET 工具包，安装后使用 `imobile-collect` 执行相同的三个子命令。CLI 的 SQLite 和照片解析依赖随工具打包。应用仍可单独引用纯托管库，调用 `DeviceCollection.CollectAsync` 和 `CollectionBundle.VerifyAsync`。

## 采集选项

| 选项 | 采集内容和运行条件 |
| --- | --- |
| `--afc /路径` | 普通 AFC 的文件或目录，可重复。递归读取，以 1 MiB 为单位边写边计算哈希。保留符号链接属性，另登记解析后的目标路径及内容。 |
| `--apps`、`--documents BUNDLE` | Installation Proxy 返回的原始应用属性保存为 plist。指定文档时默认查询相应 Bundle ID；加 `--apps` 查询全部。使用 House Arrest 的 `VendDocuments`。空目录有目录记录，访问拒绝有带 Bundle ID 的失败记录。 |
| `--crashes` | 递归复制设备上已就绪的崩溃报告，设备保留原件。 |
| `--backup`、`--incremental-from PREVIOUS` | 创建 MobileBackup2 全量快照，或从同设备上一份完整且通过校验的采集包创建增量快照。输出使用新目录，保留原有备份布局及加密状态。增量基线记录上一份索引的 SHA-256。设备可能要求输入锁屏密码。建议将输出放在仅授权人员可读的磁盘。 |
| `--observe 秒数`、`--app BUNDLE` | 在同一时间窗口并行记录系统统一日志和 DVT 进程数据。默认采集各进程的 CPU 和物理内存，可用 `--app` 跟踪单个应用。DVT 需要兼容系统、开发者模式及镜像。系统日志通过独立连接读取。 |

`files/` 内的文件名由工具分配。按 `entries.jsonl` 的 `source`、`service`、`bundleId`、`file` 查找原件。Lockdown 和 Installation Proxy 文件为设备返回值重新编码的 plist。备份保持 `backup/<UDID>/` 下的快照结构。清单的备份覆盖范围为设备交付的本地逻辑备份，记录的哈希对应实际落盘字节，加密文件对应密文。

## 结果与退出码

| 退出码 | 含义 |
| --- | --- |
| 0 | 请求的采集完成、清单内的文件全部校验通过，或离线报告生成成功。 |
| 1 | 参数或清单无效、文件丢失、长度或哈希不符，或命令执行失败。 |
| 2 | 采集或分析部分完成。已完成文件可以逐项复核，失败来源及原因写入索引或标准错误。 |

`verify` 完全离线，读取 `manifest.json` 中的索引摘要，再按索引核对每个文件。正常结束写入 `complete` 或 `partial`。进程被强制终止时可看到 `collecting` 和已写入的逐项记录。采集包中的摘要可用于发现内容变化；需要独立证明来源时应另行保存受信任的清单副本。

`timeline` 先校验输入，再向标准输出写入按 UTC 排序的 JSONL。每条记录含解析器版本、来源哈希、原始时间字段和定位信息。支持照片 EXIF 拍摄时间、IPS 和传统崩溃报告、备份文件索引，以及动态记录中的行号和时间。无时区的 EXIF 时间保留原值，UTC 为 null。日志同时保留主机接收时间和设备事件时间。采样记录含主机观察时间、本地队列丢弃消息数、观察结束或断连原因；设备端未上报的数据量未知。

现代 `Manifest.db` 及已采集的 WAL、SHM 和回滚日志在私有临时副本中处理，结束后清理。已加密的现代清单可用 `timeline CASE --password-env BACKUP_PASSWORD`，从命名环境变量读取已知备份密码。遇到缺少密码、无法解密或加密数据库的伴随日志，解析器给出原因并继续其他来源。格式为 MBDB 5.0 的旧索引按记录偏移定位。[旧索引布局](https://code.google.com/archive/p/iphonebackupbrowser/wikis/MbdbMbdxFormat.wiki)

## 五个阶段的验收安排

| 阶段 | 已有验收 | 下一项真机验收 |
| --- | --- | --- |
| P0 采集与校验 | 模拟设备采集多块文件、空文件、空目录和链接。断连或取消后校验已完成文件，修改和删除均定位到源路径。 | 在已配对 USB 设备上运行 `CollectionDeviceTests`，再实际拔线核对部分清单。 |
| P1 逻辑备份 | 复用 MobileBackup2，登记快照文件、加密状态及增量基线。已覆盖已知密码、错误密码和种子快照校验。 | 从本工具取得全量和增量快照，与同机 Python 和 idevicebackup2 输出按域、相对路径及已知内容哈希核对。已有 Windows 备份结果见[备份验收](managed-backup.md)。 |
| P2 定向采集 | 应用查询、共享文档、崩溃原件使用对应的现有协议客户端。目录和来源错误分别写入索引。 | 选择一个允许共享和一个拒绝共享的 App，比较版本、文件和错误，再检查崩溃原件仍在。 |
| P3 离线时间线 | 对照已知照片和崩溃时间，验证带 WAL 的 SQLite 索引、旧索引字段、库内文件哈希和原始记录定位。 | 用同一手机拍摄已知时间的照片，核对时区；用已知密码的真机备份复核索引。 |
| P4 动态记录 | 校验统一日志长度帧、上游 iOS 27 记录和 64 位字段，模拟断连保留收到的批次及丢弃计数。 | 在观察窗口内启动、退出、重启测试 App，核对 PID、指标和日志时间，再拔线确认缺口。 |

2026-12-02 在 macOS 上，C# 的 `collect` 与 Python 的 `AfcService.pull` 分别从同一模拟 AFC 端点导出了空文件、多块文件、JPEG 和 IPS，共 5,243,927 字节。四个文件逐字节与 SHA-256 均相同。分别对照仓库基线和当日上游提交。同一模拟服务的定向采集还验证了应用版本、共享文档与崩溃文件，14 个产物全部通过离线校验。本次未连接 USB 真机。[固定基线](https://github.com/doronz88/pymobiledevice3/tree/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2) · [本次核对的上游](https://github.com/doronz88/pymobiledevice3/tree/df71a315473f695d8367df8ef0284b84ca8619c5)
