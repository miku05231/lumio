<p align="center"><img src="design/icon-1024.png" width="112" alt="流光图标"></p>
<h1 align="center">流光 Lumio</h1>
<p align="center">局域网里的投屏、副屏和远程控制，Windows 与 Android 互通。<br>不要账号，不经过云端。</p>
<p align="center">
  <a href="https://github.com/miku05231/lumio/releases/latest"><b>下载最新版</b></a> ·
  <a href="CHANGELOG.md">更新记录</a> ·
  <a href="docs/PROTOCOL.md">协议</a> ·
  <a href="docs/DESIGN.md">设计</a>
</p>

![连接、画质面板、断开和配对的过渡动画](docs/media/transitions.gif)

> **English:** Lumio mirrors, extends and remotely controls screens between Windows PCs and Android devices on the same network. No account, no cloud,
> encrypted end to end. The interface is in Chinese for now. Licensed under GPL-3.0.

## 能做什么

- **电脑看电脑、手机看电脑、电脑看手机**：点一下对方的屏幕就连上，同一网络里的设备会自己出现。
- **低延迟**：显卡直接采集、编码和解码。实测从截取到解码完成约 7 到 16 毫秒（见下表）。
- **远程控制**：键盘、鼠标、触摸、手柄和文字输入。游戏模式会把鼠标锁在画面里。
- **手柄**：看的一方接上 Xbox、PS5、PS4、Switch 等手柄就能用，被控电脑上的游戏把它当作 Xbox 手柄，支持震动。自适应扳机、触摸板和陀螺仪不会传过去。被控电脑要装 [ViGEmBus 驱动](https://github.com/nefarius/ViGEmBus/releases)。
- **控制手机**：手势实时跟手，电脑键盘可以直接打字，右键返回，按下滚轮回到主页。
- **扩展屏**：把另一台设备当作这台电脑的副屏（需要安装随附的虚拟显示驱动）。
- **声音**：对方的声音在你这边播放，也可以只关掉对方的扬声器。
- **文件和剪贴板**：互传文件，文字和图片可以跨设备复制粘贴。
- **多人观看**：一人控制，其他人只看，最多四台设备同时连着。
- **录像**：把正在看的画面和声音存成 MP4，不重新编码，几乎不占性能。
- **画质模式**：清晰、游戏、省流量一键切换，每台设备单独记住；画面卡顿时会说明卡在哪里。
- **更新**：在设置里点“检查更新”，从 GitHub 下载最新版本，核对校验值后安装。流光只在这时访问互联网。
- **其他**：小窗置顶、隐私屏、截图、网络唤醒、断开后锁定、自定义快捷键、深浅两套主题。

![Windows 界面](docs/media/windows.png)

![Android 界面](docs/media/android.png)

## 安装

到 [Releases](https://github.com/miku05231/lumio/releases) 下载：

| 文件 | 适用 |
|---|---|
| `Lumio-<版本>-win-x64-setup.exe` | Windows 10 2004 及以上，64 位。不需要管理员权限 |
| `Lumio-<版本>-win-x64.zip` | Windows 免安装版，解压后运行 `Lumio.exe` |
| `Lumio-<版本>-android.apk` | Android 10 及以上 |

安装包没有代码签名，Windows 会提示“未知发布者”。安卓版使用调试签名。每个版本都附有 `SHA256SUMS.txt`，可以核对下载的文件。

## 使用

1. 两台设备连同一个网络，都打开流光。对方没有出现时，可以直接输入它的 IP 地址。
2. 点对方的屏幕。第一次连接时两边会显示六位数字，**确认一样**后再点“允许”，以后直接连接。
3. 指针移到画面顶部中间，会滑出工具条：画质、声音、快捷键、文件、全屏等都在里面。
4. 手机投到电脑：在手机的“投屏”页点“开始投屏”，再从电脑上连接手机。

| 快捷键（可以修改） | 作用 |
|---|---|
| `Ctrl+Alt+F` | 全屏 |
| `Ctrl+Alt+M` | 静音 |
| `Ctrl+Alt+S` | 小窗 |
| `Ctrl+Alt+E` | 断开连接 |
| `Ctrl+Alt+B` | 隐藏或恢复窗口 |
| `Ctrl+Alt+Shift+Q` | 释放鼠标和键盘 |
| `Ctrl+Alt+P` | 在被控的电脑上关闭隐私屏 |

### 从电脑控制手机

有两种方式，都要先在手机的“投屏”页打开“允许观看者控制这台手机”：

| 方式 | 准备 | 效果 |
|---|---|---|
| 无障碍服务 | 在系统设置里开启流光的“远程控制”服务 | 大多数应用能用，微信、QQ 等会忽略这种点击 |
| **完整控制** | 打开手机的 USB 调试，用数据线连着电脑，在电脑端“更多”里打开“完整控制” | 所有应用都能操作，更跟手。手机重启后要重新连一次数据线 |

完整控制会在手机上启动一个小助手，它只接受流光应用发来的操作，手机重启后就消失。不用时可以关掉 USB 调试。

## 安全

- 每台设备有自己的密钥。配对时两边比对六位数字，中间有人冒充，数字就会不同。
- 控制连接用双向验证的 TLS，画面、声音和操作用 AES-128-GCM 加密。
- 没有服务器，也不收集数据。只在同一网络内工作，请不要把端口映射到公网。
- 使用的端口：UDP 47830（发现）、TCP 47831（控制）、UDP 47832（画面和操作）。

安全问题请通过仓库的 Security 页面私下报告，不要直接公开。

## 实测

| 从哪到哪 | 画面 | 帧率 | 延迟 |
|---|---|---|---|
| RTX 3080 Ti，本机 | HEVC 2560×1440 120 Hz | 120 | 7.6 ms |
| RTX 3080 Ti 到 Radeon 780M 笔记本，Wi-Fi | HEVC 1920×1080 60 Hz | 59.5 | 9.1 ms |
| Radeon 780M 笔记本到 RTX 3080 Ti，Wi-Fi | HEVC 2880×1800 120 Hz | 119.5 | 10.6 ms |

延迟从截取画面算到解码完成，不含显示器本身的延迟。1.0 开发期间在一套家用网络里测得，其他设备会有出入。

## 已知限制

- 虚拟显示驱动、隐私屏和 Windows 防火墙开启时的连接，还没有在真实环境里完整测试。
- 安卓版只在一台 Android 17 手机上实际用过。
- 不支持 HDR、4:4:4 和麦克风直通。
- 界面目前只有中文。

## 从源码构建

需要 Windows、PowerShell 7、.NET 8 SDK；安卓端还需要 JDK 21 和 Android SDK 35；做安装包需要 NSIS 3。

另外准备这些文件（不在仓库里）：

- `runtime/ffmpeg`：[BtbN 的 FFmpeg 构建](https://github.com/BtbN/FFmpeg-Builds) `win64-gpl-shared` 8.1 的全部 DLL
- `runtime/sdl`：[SDL 发行页](https://github.com/libsdl-org/SDL/releases) `SDL3-3.4.22-win32-x64.zip` 里的 `SDL3.dll`，以及 SDL 的 `LICENSE.txt`
- `runtime/adb`：Android platform-tools 里的 `adb.exe`、`AdbWinApi.dll`、`AdbWinUsbApi.dll`、`NOTICE.txt`

```powershell
dotnet build windows/Lumio.App/Lumio.App.csproj -c Release -p:RealCore=true
pwsh tools/publish-windows.ps1     # dist\win-x64 和 zip
pwsh tools/build-installer.ps1     # 安装包
cd android; .\gradlew.bat :app:assembleRelease
```

`-p:RealCore=true` 使用真实的网络和媒体模块，不加时只有演示数据。测试：

```powershell
dotnet run --project windows/Lumio.Tests -c Release
cd android; .\gradlew.bat :core:test :interop:test :app:testDebugUnitTest
```

| 目录 | 内容 |
|---|---|
| `windows/Lumio.Core` | 协议、配对、加密传输、纠错、文件、剪贴板 |
| `windows/Lumio.Media` | 采集、编码、解码、声音、输入、虚拟显示器 |
| `windows/Lumio.App` | WinUI 3 界面 |
| `windows/Lumio.Link`、`Lumio.Bench` | 没有界面的联调和测量工具 |
| `android/core`、`android/app` | Kotlin 协议实现，Compose 界面与媒体 |

## 许可

[GPL-3.0](LICENSE)。用到的第三方组件见 [THIRD-PARTY.md](THIRD-PARTY.md)。功能上参考过 Sunshine 和 Moonlight 的思路，没有使用它们的代码。
