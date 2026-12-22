# PicVault · 本地图片库

一个 Windows 桌面端本地图片库管理器：多文件夹图源、瀑布流浏览、目录树、收藏分组、批量导出，
支持 20 万张以上的图库。

界面用 WebView2 承载，**文件系统、缩略图、持久化全部由 C# 宿主完成**——
不走浏览器的 File System Access API，所以没有权限弹窗，启动即恢复到上次的状态。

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
| 收藏分组 | 多个收藏夹组，可重命名/删除；每组可一键批量导出到本地文件夹 |
| 大图 | 渐进加载（先出缩略图，原图到货再替换）、滚轮缩放、拖拽平移、← → 翻页 |
| 超大图 | >60MB 或 >1 亿像素：WIC 按尺寸解码生成缩略图与 2048px 优化预览；灯箱「查看原图」按视口懒加载高清块（主图缓存 + 预热，区域请求毫秒级） |
| 拖出文件 | 图墙卡片/灯箱大图可直接拖到资源管理器或聊天软件，得到真实图片文件（宿主原生 OLE 拖拽，多选整组拖出） |
| 图源抽屉 | 侧栏「图源」列表可折叠展开，展开高度正好 4 个图源条目，超出滚动；「按文件夹」目录树默认折叠、固定 8 个条目高 |
| 界面主题 | 侧栏 UI 模块：背景图（更换/移除/透明度/亮度/模糊类型：高斯·径向·移轴·场景·镜头）、侧栏不透明度、液态玻璃菜单及强度、深色模式，全部持久化 |
| 拖拽体验 | 图墙修复：按文件夹视图缩略图偶发卡住（看门狗重试）、查看大图不再变成缩略图（稳定图源主机名 + 原图独立加载） |
| 单实例 | 再次启动会激活已有窗口并退出；WebView2 初始化失败时清理残留进程并重试 |
| 缩略图 | 宿主用 GDI+ 降采样到 560px JPEG，落盘缓存；**按需生成**（当前屏 + 前方约 20 张） |
| 分辨率 | 卡片与灯箱显示原图真实尺寸（读 PNG IHDR / JPEG SOF 文件头，不解码像素） |
| 顶住大库 | 扫描期间不重建列表；瀑布流重算一次读取批量写入；21.7 万张实测无卡顿 |
| 右键 | 图源 → 在资源管理器中打开；图片 → 定位文件（`explorer /select`） |
| 菜单 | 左上角短按开合；长按/右键/侧栏图钉切换「常驻 / 自动隐藏」 |

## 截图

| 收藏分组 | 扫描进度 |
|---|---|
| ![](screenshots/02-favorites.png) | ![](screenshots/03-scan.png) |

| 大图 | 缩略图按需加载 |
|---|---|
| ![](screenshots/04-lightbox.png) | ![](screenshots/05-thumbnails.png) |

## 直接使用

下载 `release/PicVault-1.2.2-win64.zip`，解压后双击 `PicVault.exe`。

```
PicVault.exe
Microsoft.Web.WebView2.Core.dll
Microsoft.Web.WebView2.WinForms.dll
WebView2Loader.dll
```

运行要求：Windows 10/11 · .NET Framework 4.8（系统自带）· Microsoft Edge WebView2 Runtime
（Win11 自带；Win10 多数随 Edge 安装，缺失时从 <https://go.microsoft.com/fwlink/p/?LinkId=2124703> 安装）。

## 数据与缓存

```
%APPDATA%\PicVault\state.json          图源列表（文件夹路径）
%APPDATA%\PicVault\index\s_*.idx       扫描索引（文件清单 + 目录时间 + USN 位置）
%APPDATA%\PicVault\webview\            界面状态（视图/筛选/排序/收藏分组/侧栏宽度）
%LOCALAPPDATA%\PicVault\cache\thumbs\  缩略图缓存（560px JPEG）
```

侧栏点「缩略图缓存」那一行会显示上面两个目录的实际路径；缓存可一键清理（不影响收藏与图源）。

## 目录结构

```
src/PicVaultNative.cs   宿主源码（C#：窗口、扫描、缩略图、持久化、WebMessage）
src/app.ico             图标
web/index.html          界面（编译时以 index.html 资源嵌入 exe）
build/build.ps1         一键构建脚本
screenshots/            截图
release/                预编译发布包
```

## 从源码构建

需要 .NET Framework 4.x 的 `csc.exe`（Windows 自带，位于
`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`）。

```powershell
powershell -ExecutionPolicy Bypass -File build\build.ps1
```

脚本会自动：

1. 首次运行时从 NuGet 下载 `Microsoft.Web.WebView2`，解出 `net462` 托管 DLL 与 `win-x64` 原生加载器到 `build/vendor/`
2. 用 `csc` 编译 `dist/PicVault.exe`（内嵌 `web/index.html` 与图标）
3. 把依赖 DLL 复制到 `dist/`
4. 打包 `release/PicVault-<版本>-win64.zip`

手动编译等价命令：

```bat
csc /target:winexe /out:dist\PicVault.exe
    /resource:web\index.html,index.html
    /resource:src\app.ico,app.ico
    /win32icon:src\app.ico /optimize+
    /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll
    /r:System.Drawing.dll /r:System.Web.Extensions.dll
    /r:build\vendor\Microsoft.Web.WebView2.Core.dll
    /r:build\vendor\Microsoft.Web.WebView2.WinForms.dll
    src\PicVaultNative.cs
```

## 实现要点

- **扫描**：C# `Directory.EnumerateFiles` 递归，每 400 条一批通过 `PostWebMessageAsJson` 推给界面；
  扫描期间界面只累积数据不重建列表，避免大库卡死。
- **图片显示**：`CoreWebView2.SetVirtualHostNameToFolderMapping` 把每个图源映射为 `https://src<id>.pv/`，
  `<img>` 直接读磁盘，零内存拷贝。
- **缩略图**：前端渲染窗口（当前屏 + 700px 缓冲）内的卡片才请求，宿主最多 4 个在途，
  生成后回 ack；缓存在磁盘，命中时只读文件头取尺寸。
- **瀑布流**：卡片宽度由「容器宽 ÷ 列数 − 间距」算出，一次读取、批量写入，避免布局抖动。

## 许可

MIT，见 [LICENSE](LICENSE)。
