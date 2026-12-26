# iMobileDevice.NET 下载与使用

从 [GitHub Releases](https://github.com/xutongqing/imobiledevice-net/releases) 选择对应系统的 ZIP。解压整个目录，保留子目录与运行库。两个 .NET 工具都自带运行时，无需另装 .NET SDK。Beta 版用于测试，重要数据请保留独立副本。

| 系统 | 下载 | 在解压目录中检查 |
| --- | --- | --- |
| Windows x64 | `win-x64.zip` | `.\imobiledevice\imobiledevice.exe --help`、`.\imobile-collect\imobile-collect.exe --help` |
| Linux x64 | `linux-x64.zip` | `./imobiledevice/imobiledevice --help`、`./imobile-collect/imobile-collect --help` |
| macOS 15 及以上，Apple Silicon | `osx-arm64.zip` | `./imobiledevice/imobiledevice --help`、`./imobile-collect/imobile-collect --help` |

可用 PowerShell 的 `Get-FileHash .\win-x64.zip -Algorithm SHA256`、Linux 的 `sha256sum linux-x64.zip` 或 macOS 的 `shasum -a 256 osx-arm64.zip` 与同版 `SHA256SUMS.txt` 比对。Linux、macOS 建议用 `unzip` 保留执行权限。macOS 发行包未做 Apple 公证，系统可能要求确认来源。

`bin/` 下另有上游设备工具。Windows 通过 Apple Mobile Device Service 连接手机，Linux 需要 usbmuxd 以及系统的 OpenSSL、libusb、libxml2、curl 等运行库，macOS 使用系统设备服务。首次连接需要解锁并信任电脑。录像和格式转换等功能可能还需 FFmpeg。详情见[项目说明](https://github.com/xutongqing/imobiledevice-net#readme)。

## .NET 开发者

从同一版本下载所需的 `.nupkg` 放入本地包源目录，例如 `./feed`。在 .NET 8 项目中运行 `dotnet add package iMobileDevice.Managed --version 1.0.0-beta.1 --source ./feed`，其他版本请替换版本号。可选的 RemotePairing 包依赖同版本 Managed 和 BouncyCastle，请同时配置相应依赖源。也可使用已获授权的 GitHub Packages 包源 `https://nuget.pkg.github.com/xutongqing/index.json`。

项目许可证见 `LICENSE.txt`，第三方说明见 `licenses/`，本次构建所用上游代码版本见 `SOURCES.txt`。
