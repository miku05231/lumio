# 流光 Lumio

局域网投屏、副屏和远程控制，Windows 与 Android 互通。画面不经过云端，不需要账号。

## 安装

| 文件 | 用途 |
|---|---|
| `Lumio-1.0.0-win-x64-setup.exe` | Windows 安装版，不需要管理员权限，可选安装位置 |
| `Lumio-1.0.0-win-x64.zip` | Windows 免安装版，解压后运行 `Lumio.exe` |
| `Lumio-1.0.0-android.apk` | 安卓 10 及以上，目前是调试签名 |

安装包没有代码签名，Windows 第一次运行会提示“未知发布者”。

## 使用

1. 两台设备连同一个网络，都打开流光，对方会自己出现在“设备”页。也可以直接输入 IP 地址。
2. 点对方的屏幕。第一次连接时，两边显示同样的六位数字，对方点“允许”。以后直接连接。
3. 连接后，指针移到画面顶部中间，会滑出工具条：显示器、画质、键鼠模式、声音、快捷键、文件、隐私屏、全屏、断开。
4. 把电脑当副屏：指向设备，点“扩展屏”。被扩展的电脑需要虚拟显示驱动，可以在设置里安装。
5. 手机投到电脑：手机上打开“投屏”，点“开始投屏”，再从电脑上连接手机。要从电脑操作手机，需在同一页另外开启。

指针被锁在画面里时，按 `Ctrl+Alt+Shift+Q` 释放。被控的电脑上按 `Ctrl+Alt+P` 可以关闭隐私屏。
端口：UDP 47830、TCP 47831、UDP 47832。

## 从源码构建

需要 .NET 8 SDK、JDK 21、Android SDK 35 和 NSIS 3。FFmpeg（BtbN `win64-gpl-shared` 8.1）的 DLL 放在 `runtime/ffmpeg`。

```powershell
pwsh tools/publish-windows.ps1
pwsh tools/build-installer.ps1
cmd /c tools\gradle.cmd :app:assembleRelease
```

测试：`cmd /c tools\build.cmd Lumio.Tests net` 后运行生成的程序；`Lumio.exe --demo --test palette,flow`；
`tools/gradle.cmd :core:test :interop:test :app:testDebugUnitTest`；两端互通用 `tools/interop.ps1`。

## 结构

```
windows/Lumio.Core      协议、配对、加密传输、纠错、文件、剪贴板
windows/Lumio.Media     采集、编码、解码、声音、输入、虚拟显示器
windows/Lumio.App       界面
windows/Lumio.Link      没有界面的联调工具
windows/Lumio.Bench     性能与画质测量
android/                core 协议，app 界面与媒体，interop 联调工具
docs/                   协议、设计
```

## 已知限制

- 安卓版还没有在真机上运行过，只做过自动测试和协议互通测试。
- 真实创建虚拟显示器、隐私屏、驱动安装、防火墙开启时的连接，还没有实测。
- 不支持 HDR、4:4:4 和麦克风直通。

## 许可

[GPL-3.0](LICENSE)。第三方组件见 [THIRD-PARTY.md](THIRD-PARTY.md)。功能上参考过 Sunshine 和 Moonlight 的思路，没有使用它们的代码。
