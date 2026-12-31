# 第三方组件

流光本身以 [GPL-3.0](LICENSE) 发布。安装包里还包含下面这些组件，各自适用自己的许可，许可原文在 `licenses` 文件夹里。

| 组件 | 用途 | 许可 | 来源 |
|---|---|---|---|
| FFmpeg `n8.1.4-18-g22b33bc196`，BtbN 2026-12-12 `win64-gpl-shared` 构建（含 x264、x265 等） | 视频编码和解码 | GPL-3.0-or-later | 源码 [提交 22b33bc196](https://github.com/FFmpeg/FFmpeg/commit/22b33bc196)，构建脚本 [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) |
| .NET 8 运行时 | Windows 运行环境 | MIT | [dotnet/runtime](https://github.com/dotnet/runtime) |
| Windows App SDK 1.6（WinUI 3） | Windows 界面 | Microsoft 软件许可条款 | [microsoft/WindowsAppSDK](https://github.com/microsoft/WindowsAppSDK) |
| FFmpeg.AutoGen 8.1 | 调用 FFmpeg | MIT | [Ruslan-B/FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) |
| Vortice.Windows 3.8 | Direct3D 和 DXGI | MIT | [amerkoleci/Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) |
| Concentus 2.2 | Opus 声音编码 | BSD-3-Clause | [lostromb/concentus](https://github.com/lostromb/concentus) |
| Nefarius.ViGEm.Client 1.21 | 虚拟手柄 | MIT | [nefarius/ViGEm.NET](https://github.com/nefarius/ViGEm.NET) |
| SDL 3.4.22（1.3.0 起） | 读取电脑上接的手柄 | zlib，文本在 `sdl/LICENSE.txt` | [libsdl-org/SDL](https://github.com/libsdl-org/SDL) |
| Virtual Display Driver（MttVDD） | 扩展屏 | MIT，文本在 `vdd/LICENSE.txt` | [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) |
| nefcon | 安装驱动 | MIT，文本在 `vdd/LICENSE-nefcon.txt` | [nefarius/nefcon](https://github.com/nefarius/nefcon) |
| adb（1.1.0 起） | 开启手机的完整控制 | Apache-2.0，文本在 `adb/NOTICE.txt` | [Android platform-tools](https://developer.android.com/tools/releases/platform-tools) |
| AndroidX、Jetpack Compose、Kotlin | 安卓版 | Apache-2.0 | [androidx](https://github.com/androidx/androidx)、[JetBrains/kotlin](https://github.com/JetBrains/kotlin) |

流光调用未经修改的 FFmpeg 动态库。需要对应源码而上面的链接失效时，请在本仓库提 issue。
