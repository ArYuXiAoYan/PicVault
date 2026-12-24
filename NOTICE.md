# PicVault 第三方组件与许可声明 / Third-Party Notices

PicVault 以 **GNU General Public License v3.0 或更高版本（GPL-3.0-or-later）** 发布；
完整的 GPLv3 条款见同目录的 [LICENSE](LICENSE) 文件。

PicVault 源代码：<https://github.com/ArYuXiAoYan/PicVault>
版权所有 © 2026 AsirSkir（<https://github.com/ArYuXiAoYan>）

---

## 1. MPC-BE —— 随包附带的 DirectShow 滤镜

发布包内 `mpcbe-filters\` 目录下的 18 个 `.ax` 滤镜二进制文件来自 **MPC-BE** 项目：

| 项目 | 信息 |
|---|---|
| 名称 | Media Player Classic - Black Edition（MPC-BE） |
| 上游仓库 | <https://github.com/Aleksoid1978/MPC-BE> |
| 获取源码 | <https://github.com/Aleksoid1978/MPC-BE.git> |
| 项目主页 | <https://mpc-be.org/> · <https://sourceforge.net/projects/mpcbe/> |
| 授权协议 | GNU General Public License v3.0（GPLv3，与随包的 LICENSE 同文） |
| 版权归属 | MPC-BE 项目及其贡献者（MPC-BE Team / Authors） |

MPC-BE 由 Gabest 的 Media Player Classic（© 2002–2006）与 Casimir666 的
Media Player Classic Home Cinema 发展而来；完整作者名单见上游仓库 `docs/Authors.txt`。
上游仓库 `docs/README.md` 写明：*“MPC-BE's code is licensed under GPL v3 (see LICENSE).”*

**本软件对 MPC-BE 文件的处理**：原样随包附带，未修改任何 MPC-BE 源码或二进制；
仅在运行时通过 DirectShow 接口从 `mpcbe-filters\` 目录动态加载（不注册系统滤镜、不写注册表）。
本发布包中的 `.ax` 由 MPC-BE 上游源码的本地构建快照（commit `610f1da8bd1f59ce83e50e57f8f850441fc80013`，2026-12-23，以 MPC-BE 自带构建脚本编译）得到。

### 随附的 18 个 MPC-BE 滤镜

| 文件 | 用途（文件描述） |
|---|---|
| `MPCVideoDec.ax` | MPC Video Decoder —— 视频解码器（DirectShow） |
| `MpaDecFilter.ax` | MPC Audio Decoder —— 音频解码器（DirectShow） |
| `MpcVideoRenderer64.ax` | MPC Video Renderer —— 视频渲染器（EVR 兼容渲染器） |
| `MpcAudioRenderer.ax` | MPC WASAPI Audio Renderer —— 音频渲染器 |
| `MatroskaSplitter.ax` | Matroska / WebM 分离器 |
| `MP4Splitter.ax` | MP4 / MOV 分离器 |
| `MpegSplitter.ax` | MPEG-PS / MPEG-TS 分离器 |
| `MpaSplitter.ax` | MPEG Audio 分离器 |
| `AudioSplitter.ax` | 通用音频分离器（MP3、AAC、AC3 等） |
| `AviSplitter.ax` | AVI 分离器 |
| `FLVSplitter.ax` | FLV 分离器 |
| `DVRSplitter.ax` | DVR-MS 分离器 |
| `DSMSplitter.ax` | DSM 分离器 |
| `OggSplitter.ax` | Ogg 分离器 |
| `BinkSplitter.ax` | Bink 分离器 |
| `RawVideoSplitter.ax` | RAW Video 分离器 |
| `RealMediaSplitter.ax` | RealMedia 分离器 |
| `RoQSplitter.ax` | RoQ 分离器 |

MPC-BE 本身还使用了多个第三方开源组件（例如 FFmpeg、dav1d、uavs3d、VVdeC、MediaInfo 等，
部分静态链接在上述滤镜中）。它们的完整清单与各自许可，见上游仓库 `docs/README.md` 中的
“MPC-BE makes use of the following 3rd party code” 表格。

### 对应源码 / Corresponding Source

MPC-BE 是自由软件。依据 GPLv3 第 6 条，任何人都可以从上述上游仓库获取 MPC-BE 的完整对应源码
（包含构建脚本与所使用的第三方组件来源说明）。PicVault 自身分发时随包提供的 `.ax` 即为该源码编译而成；
如需与本发布包完全对应的源码，请取上游仓库中与上列快照日期对应的 `master` 提交，或通过上游仓库 Releases 页面获取同版本源码。

PicVault 自身的完整源码同样公开在 <https://github.com/ArYuXiAoYan/PicVault>，
任何人可依据 GPLv3 使用、研究、修改与再分发。

---

## 2. DirectShowLib

| 项目 | 信息 |
|---|---|
| 文件 | `DirectShowLib.dll`（程序集版本 2.1.0.0） |
| 名称 | DirectShowLib —— DirectShow 的 .NET 互操作库（DirectShowLib for .NET 4.5 / .NET Standard 2.0 的 port/fork） |
| 版权 | Copyright © DirectShowLib |
| 授权协议 | GNU Lesser General Public License v2.1（LGPL-2.1） |
| 上游 | <http://directshownet.sourceforge.net> |

以未经修改的独立动态链接库（DLL）形式随包分发；其许可为 LGPL-2.1。

---

## 3. Microsoft Edge WebView2

| 文件 | 来源 |
|---|---|
| `Microsoft.Web.WebView2.Core.dll` | Microsoft.Web.WebView2 SDK 1.0.2903.40（NuGet，`lib\net462`） |
| `Microsoft.Web.WebView2.WinForms.dll` | Microsoft.Web.WebView2 SDK 1.0.2903.40（NuGet，`lib\net462`） |
| `WebView2Loader.dll` | Microsoft.Web.WebView2 SDK 1.0.2903.40（NuGet，`runtimes\win-x64\native`） |

版权所有 © Microsoft Corporation。按 NuGet 包内 `LICENSE.txt` 所列的 Microsoft 软件许可条款使用与再分发。
包页面：<https://www.nuget.org/packages/Microsoft.Web.WebView2>

Microsoft Edge WebView2 Runtime 不随本软件分发，由用户系统上已安装的浏览器运行时提供。

---

## 4. .NET Framework 与其它

- PicVault 以 .NET Framework 4.8（Windows 系统组件）运行，未随包分发其文件。
## 5. glfx.js

界面（`web/index.html`，编译时内嵌进 `PicVault.exe`）内联了 **glfx.js** 的部分代码，用于实时图像滤镜（背景模糊等）。

| 项目 | 信息 |
|---|---|
| 名称 | glfx.js |
| 版权 | Copyright © 2011 Evan Wallace |
| 授权协议 | MIT License |
| 上游 | <https://github.com/evanw/glfx.js> · <http://evanw.github.com/glfx.js/> |

原始许可与版权注释保留在 `web/index.html` 内联脚本的开头。

---

## 面向再分发者的 GPLv3 提示

- 本发布包含有受 GPLv3 约束的 MPC-BE 滤镜二进制文件，因此整个分发包作为一个整体依 **GPLv3** 分发。
- 再次分发时请保留本 `NOTICE.md`、`LICENSE` 以及 `mpcbe-filters\` 内未经修改的 MPC-BE 二进制文件，并保持/提供对应源码的获取途径（GPLv3 §4–§6）。
- PicVault 自身代码自 1.3.0 起以 GPLv3 授权；在 1.3.0 之前以 MIT 发布的版本仍按其当时附带的 MIT 许可。
- 本程序不提供任何担保（NO WARRANTY），详见 `LICENSE`。
