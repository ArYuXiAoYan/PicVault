# PicVault · 本地图片库

一个 Windows 桌面端本地图片 / 视频库管理器：多文件夹图源、瀑布流浏览、目录树、收藏分组、批量导出，
支持 20 万张以上的图库，并可直接浏览和播放本地视频（含内嵌软字幕）。

界面用 WebView2 承载，**文件系统、缩略图、持久化、视频播放全部由 C# 宿主完成**——
不走浏览器的 File System Access API，所以没有权限弹窗，启动即恢复到上次的状态。

> 更新日志：[各版本更新说明 RELEASE_NOTES.md](RELEASE_NOTES.md)（每版独立文件在 [docs/release-notes/](docs/release-notes/)，含归档约定与各版本安装包的大小、字节数、SHA-256） · [CHANGELOG.md](CHANGELOG.md)

![主界面](screenshots/01-main.png)

## 特性

| 能力 | 说明 |
|---|---|
| 多图源 | 反复添加多个文件夹，统一索引；按源筛选、重扫、移除 |
| 索引记忆 | 扫描结果落盘，下次启动直接读索引，不再枚举目录（12 万张约 1 秒出图） |
| 增量更新 | NTFS USN 日志判定「盘上没动过」直接跳过；有变动时只重扫变化的目录 |
| 多选批量 | 悬停复选框 / Ctrl 点击 / 拖拽框选（加选），底部工具栏批量复制、收藏、删除（进回收站） |
| 右键菜单 | 图片、文件夹、收藏分组各有专属菜单，「收藏到」二级菜单、删除二次确认 |
| 收藏分组 | 多组收藏夹，A→B 添加/移动、整组导出到本地，新建带 ✓ 确认按钮 |
| 瀑布流 | 自绘 masonry（CSS Grid + span），列数 1–8 可调；卡片缩略图就绪后才入列，不预占位 |
| 目录树 | 侧栏「按文件夹」为真实层级树：默认折叠、点箭头展开/收起、点名称筛选（含子目录）；展开高度固定 8 个条目，超出滚动 |
| 大图 | 渐进加载（先出缩略图，原图到货再替换）、滚轮缩放、拖拽平移、← → 翻页 |
| 超大图 | >60MB 或 >1 亿像素：WIC 按尺寸解码生成缩略图与 2048px 优化预览；灯箱「查看原图」按视口懒加载高清块（主图缓存 + 预热，区域请求毫秒级） |
| 拖出文件 | 图墙卡片可直接拖到资源管理器或聊天软件，得到真实图片文件（宿主原生 OLE 拖拽，多选整组拖出） |
| 图源抽屉 | 侧栏「图源」列表可折叠展开，展开高度正好 4 个图源条目，超出滚动 |
| 界面主题 | 侧栏 UI 模块：背景图（更换/移除/透明度/亮度/模糊类型：高斯·径向·移轴·场景·镜头）、侧栏不透明度、液态玻璃菜单及强度、深色模式，全部持久化 |
| 单实例 | 再次启动会激活已有窗口并退出；WebView2 初始化失败时清理残留进程并重试 |
| 缩略图 | 宿主用 GDI+ 降采样到 560px JPEG，落盘缓存；**按需生成**（当前屏 + 前方约 20 张） |
| 缩略图清理 | 删除照片时自动删掉它的缩略图缓存（直接删除不进回收站）；启动扫描发现图片被删或已被替换时也会清掉旧缩略图；侧栏「清理缩略图缓存」一键清空照片与视频缩略图 |
| 分辨率 | 卡片与灯箱显示原图真实尺寸（读 PNG IHDR / JPEG SOF 文件头，不解码像素） |
| 顶住大库 | 扫描期间不重建列表；瀑布流重算一次读取批量写入；21.7 万张实测无卡顿 |
| 显示内容 | 排序下方「显示内容」：图片 / 视频 两个开关（至少保留一个），可只看图片、只看视频或混合显示 |
| 分类统计 | 侧栏分别显示图片数量与占用空间、视频数量与占用空间，以及图源数量 |

### 视频（1.3.0 新增）

| 能力 | 说明 |
|---|---|
| 视频进图库 | mp4 / mkv / mov / avi / flv / mpg / m2ts / wmv 等随文件夹一起索引，和图片混排在同一瀑布流 |
| 视频卡片 | 胶片边框 + 时长角标；先探测时长与宽高比生成同比例占位卡，缩略图就绪后替换 |
| 视频缩略图 | 宿主进程内 DirectShow 抓帧（EVR 渲染 + 硬件解码，取时长 5% 处一帧），单 worker 串行；结果缓存到磁盘（`cache\vthumbs`） |
| 内置播放器 | 点击视频卡片直接在窗口内播放（DirectShow + EVR + 硬件解码），不调用外部播放器 |
| 播放控制栏 | 底部黑色渐变浮层 + 贴满整宽的细进度条（悬停/拖动时变粗并出现圆点，拖动实时显示目标时间、松手才跳转，点击任意位置直接跳转）；上一个 / 下一个视频 · 播放暂停 · 当前时间 / 总时长 · 字幕轨名 · 音量 · 全屏；不抢焦点，鼠标移开自动隐藏 |
| 切换视频 | 播放栏的「上一个 / 下一个」按当前列表顺序在视频之间切换，自动跳过图片 |
| 音量 | 点喇叭弹出音量滑杆面板，0–100% 可调，0% 时显示静音图标；音量值记住并在下次播放沿用（首次默认 100%） |
| 退出播放 | 窗口右上角「退出播放」悬浮按钮，任何时候都能一键结束播放回到图库（全屏时同样可用） |
| 内嵌软字幕 | 解码并叠加显示视频文件内嵌的文本字幕（SRT / ASS 等）；播放栏显示当前字幕轨名（无字幕时显示「无字幕」），点击弹出菜单可关闭字幕或切换其它字幕轨 |

## 截图

| 收藏分组 | 扫描进度 |
|---|---|
| ![](screenshots/02-favorites.png) | ![](screenshots/03-scan.png) |

| 大图 | 缩略图按需加载 |
|---|---|
| ![](screenshots/04-lightbox.png) | ![](screenshots/05-thumbnails.png) |

## 直接使用

下载 `release/PicVault-1.3.2-win64.zip`，解压后双击 `PicVault.exe`。

```
PicVault.exe
DirectShowLib.dll
Microsoft.Web.WebView2.Core.dll
Microsoft.Web.WebView2.WinForms.dll
WebView2Loader.dll
mpcbe-filters\            （18 个 MPC-BE 滤镜 .ax，视频解码 / 渲染 / 分离开关用）
README.md
LICENSE                   （GNU General Public License v3.0 全文）
NOTICE.md                 （第三方组件与许可声明：MPC-BE 等）
```

运行要求：Windows 10/11 x64 · .NET Framework 4.8（系统自带）· Microsoft Edge WebView2 Runtime
（Win11 自带；Win10 多数随 Edge 安装，缺失时从 <https://go.microsoft.com/fwlink/p/?LinkId=2124703> 安装）。

## 数据与缓存

```
%APPDATA%\PicVault\state.json          图源列表（文件夹路径）
%APPDATA%\PicVault\index\s_*.idx       扫描索引（文件清单 + 目录时间 + USN 位置）
%APPDATA%\PicVault\webview\            界面状态（视图/筛选/排序/收藏分组/侧栏宽度）
%LOCALAPPDATA%\PicVault\cache\thumbs\  缩略图缓存（560px JPEG）
%LOCALAPPDATA%\PicVault\cache\vthumbs\ 视频缩略图缓存（抓帧 JPEG + 时长/尺寸 meta）
```

侧栏点「缩略图缓存」那一行会显示缓存目录的实际路径；「清理缩略图缓存」会同时清掉照片缩略图与视频缩略图（不影响图源、收藏与索引）。

删除照片时，它的缩略图缓存会被直接删除（不进回收站）；启动扫描发现图片已被删除、或已被替换（大小 / 修改时间变了）时，对应的旧缩略图也会自动清掉。

## 目录结构

```
src/PicVaultNative.cs   宿主主源码（C#：窗口、扫描、缩略图、持久化、WebMessage、视频栏）
src/MpcPlayer.cs        视频播放与抓帧：DirectShow 建图、MPC 滤镜加载、EVR 渲染、缩略图抓帧
src/SubtitleSupport.cs  内嵌文本字幕的解析与叠加渲染（DirectShow 字幕接收 + 透明覆盖层）
src/VideoBar.cs         视频播放控制栏（不抢焦点的分层浮窗、进度条 / 音量面板 / 字幕菜单等）
src/app.ico             图标
web/index.html          界面（编译时以 index.html 资源嵌入 exe）
lib/DirectShowLib.dll   DirectShow 互操作库
build/build.ps1         一键构建脚本
screenshots/            截图
release/                预编译发布包
docs/release-notes/     各版本更新日志（每个版本一个 Markdown 文件；README.md 为索引、归档约定与安装包校验值）
CHANGELOG.md            更新记录（原始）
RELEASE_NOTES.md        各版本更新日志汇总
LICENSE / NOTICE.md     许可与第三方声明
```

## 从源码构建

需要 .NET Framework 4.x 的 `csc.exe`（Windows 自带，位于
`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`），以及
`dist\mpcbe-filters\` 下的 18 个 MPC-BE 滤镜 `.ax`（可直接从 release 的 zip 解压得到）。

```powershell
powershell -ExecutionPolicy Bypass -File build\build.ps1
```

脚本会自动：

1. 首次运行时从 NuGet 下载 `Microsoft.Web.WebView2`，解出 `net462` 托管 DLL 与 `win-x64` 原生加载器到 `build/vendor/`
2. 用 `csc` 编译 `dist/PicVault.exe`（内嵌 `web/index.html` 与图标，x64）
3. 把依赖 DLL（含 `DirectShowLib.dll`）复制到 `dist/`
4. 打包 `release/PicVault-<版本>-win64.zip`（exe、DLL、`mpcbe-filters/`、README、LICENSE、NOTICE.md）

## 实现要点

- **扫描**：C# `Directory.EnumerateFiles` 递归，每 400 条一批通过 `PostWebMessageAsJson` 推给界面；
  扫描期间界面只累积数据不重建列表，避免大库卡死。
- **图片显示**：`CoreWebView2.SetVirtualHostNameToFolderMapping` 把每个图源映射为 `https://src<id>.pv/`，
  `<img>` 直接读磁盘，零内存拷贝。
- **缩略图**：前端渲染窗口（当前屏 + 700px 缓冲）内的卡片才请求，宿主最多 4 个在途，
  生成后回 ack；缓存在磁盘，命中时只读文件头取尺寸。
- **瀑布流**：卡片宽度由「容器宽 ÷ 列数 − 间距」算出，一次读取、批量写入，避免布局抖动。
- **视频播放 / 抓帧**：不注册任何系统滤镜、不写注册表、不启动外部程序；通过 `DllGetClassObject`
  直接从 `mpcbe-filters\*.ax` 加载 MPC-BE 滤镜（MPCVideoDec / MpaDecFilter / MpcVideoRenderer64 /
  MpcAudioRenderer + 14 个 splitter）搭建 DirectShow 图；视频帧由 EVR 以硬件解码渲染到宿主窗口。
- **软字幕**：splitter 输出的字幕样本由宿主自带的字幕接收器（CBaseSubtitlePin 兼容的 DirectShow
  输入 pin）接收、解析（SRT / ASS 等文本字幕）并转换为带时间轴的条目，播放时按当前时间叠加绘制在
  视频画面底部的透明覆盖层上，支持关闭和多轨道切换。

## 许可

PicVault 是自由软件：你可以依据 **GNU General Public License v3.0 或更高版本（GPL-3.0-or-later）**
重新分发和/或修改本程序。完整条款见 [LICENSE](LICENSE)（GPLv3 全文）。

本程序不提供任何担保（NO WARRANTY），详见 LICENSE。

### 第三方组件与 MPC-BE 归属

- 随包附带的 `mpcbe-filters\*.ax`（18 个滤镜）来自 **MPC-BE**（Media Player Classic - Black Edition）项目
  <https://github.com/Aleksoid1978/MPC-BE> · <https://mpc-be.org/>，版权所有 © MPC-BE 项目及其贡献者
  （作者名单见上游仓库 `docs/Authors.txt`），以 **GPLv3** 授权。
  PicVault 仅将这些滤镜原样随包附带、在运行时动态加载，未修改其源码；完整对应源码可从上述上游仓库获取。
- 由于分发包内含 GPLv3 的 MPC-BE 二进制，PicVault 整体以 **GPLv3** 分发（1.3.0 起；此前以 MIT 发布的版本仍按 MIT）。
- 其它随包组件：`DirectShowLib.dll`（LGPL-2.1）、Microsoft Edge WebView2 SDK（Microsoft 许可）、内联的 glfx.js（MIT）。

完整的第三方声明、各组件许可与源码获取方式见 [NOTICE.md](NOTICE.md)。
