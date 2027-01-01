// PicVault · 本地图片库 —— 宿主主程序（窗口、扫描、缩略图、持久化、视频播放栏）
// Copyright (C) 2026 AsirSkir (https://github.com/ArYuXiAoYan)  SPDX-License-Identifier: GPL-3.0-or-later
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.
//
// 本程序运行时动态加载随包附带的 MPC-BE（GPLv3）滤镜，第三方组件声明见仓库根目录 NOTICE.md。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Media.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PicVault
{
    public class SourceState
    {
        public string id { get; set; }
        public string name { get; set; }
        public string path { get; set; }
    }

    public class AppState
    {
        public List<SourceState> sources { get; set; }
        public Dictionary<string, object> ui { get; set; }
        public AppState()
        {
            sources = new List<SourceState>();
            ui = new Dictionary<string, object>();
        }
    }

    public class FileItem
    {
        public string rel;
        public string name;
        public long size;
        public long mtime;
    }

    /* 限制长度的只读流包装（给 Range 响应使用） */
    public class RangeStream : Stream
    {
        Stream inner; long remain;
        public RangeStream(Stream inner, long len) { this.inner = inner; this.remain = len; }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return remain; } }
        public override long Position { get { return 0; } set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (remain <= 0) return 0;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, remain));
            remain -= n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) { return 0; }
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { try { inner.Dispose(); } catch { } }
            base.Dispose(disposing);
        }
    }

    public class MainForm : Form
    {
        static readonly string[] Exts = { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp", ".svg",
            ".mp4", ".m4v", ".mkv", ".mk3d", ".webm", ".avi", ".mov", ".qt", ".wmv", ".asf", ".flv", ".f4v",
            ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".mpe", ".mpv", ".m2v", ".vob", ".3gp", ".3g2",
            ".ogm", ".ogv", ".rm", ".rmvb", ".divx", ".amv", ".mxf", ".wtv", ".dvr-ms", ".evo", ".dat" };
        static readonly string[] GdiExts = { ".jpg", ".jpeg", ".png", ".gif", ".bmp" };

        WebView2 web;
        CoreWebView2 core;

        string installDir;
        string dataDir;
        string cacheDir;
        string thumbDir;
        string viewDir;
        string bgDir;
        string webRoot;
        string stateFile;
        string indexDir;
        readonly object viewLock = new object();
        BitmapSource viewMaster = null;
        string viewMasterKey = null;

        AppState st = new AppState();
        Dictionary<string, string> hostOf = new Dictionary<string, string>();   // srcId -> virtual host
        Dictionary<string, string> srcPath = new Dictionary<string, string>();  // srcId -> folder
        Dictionary<string, List<FileItem>> fileCache = new Dictionary<string, List<FileItem>>();

        JavaScriptSerializer ser = new JavaScriptSerializer();
        int thumbBusy = 0;
        volatile bool cancelScan = false;
        bool booted = false;

        /* ---------------- 内置视频播放器（DirectShow + MPC-BE 源码编译的 filters） ---------------- */
        Panel vidHost = null;
        VideoControlBar vidBar = null;
        VideoExitButton vidExit = null;   // 非全屏播放时窗口右上角的「退出播放」按钮（与播放栏同步显隐）
        VideoVolumePopup vidVol = null;   // 播放栏音量按钮弹出的软件内音量面板
        int vidVolume = 100;              // 软件内音量 0~100：默认 100%（0 dB 原声），跨视频保持
        ContextMenuStrip vSubMenu = null;
        PicVaultSub.SubtitleOverlay subOverlay = null;
        MpcGraphPlayer vidPlayer = null;
        System.Windows.Forms.Timer vidTimer = null;
        System.Windows.Forms.Timer vidHoverTimer = null;
        bool vPaused = false, vFull = false, vEnded = false, vBarShown = true;
        DateTime vLastMouseMove = DateTime.Now;
        Point vLastCursorPos = new Point(-1, -1);
        FormBorderStyle vPrevBorderStyle;
        FormWindowState vPrevWindowState;
        Rectangle vPrevBounds;
        // 画面上的单击（播放/暂停）/ 双击（全屏）识别
        VidMsgFilter vidMsgFilter = null;
        System.Windows.Forms.Timer vClickTimer = null;
        DateTime vClickAt = DateTime.MinValue;

        public MainForm()
        {
            ser.MaxJsonLength = int.MaxValue;
            Text = "PicVault · 本地图片库";
            Width = 1440;
            Height = 900;
            MinimumSize = new Size(960, 620);
            StartPosition = FormStartPosition.CenterScreen;
            try
            {
                Stream ico = GetType().Assembly.GetManifestResourceStream("app.ico");
                if (ico != null) Icon = new Icon(ico);
            }
            catch { }

            web = new WebView2();
            web.Dock = DockStyle.Fill;
            Controls.Add(web);
            Load += OnLoaded;
            FormClosing += delegate { try { VideoClose(false); } catch { } };
        }

        /* ---------------- 启动 ---------------- */
        void InitPaths()
        {
            installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            MpcGraphPlayer.FiltersDir = Path.Combine(installDir, "mpcbe-filters");
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault");
            cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PicVault", "cache");
            thumbDir = Path.Combine(cacheDir, "thumbs");
            viewDir = Path.Combine(cacheDir, "view");
            bgDir = Path.Combine(dataDir, "bg");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(thumbDir);
            try { Directory.CreateDirectory(bgDir); } catch { }
            try
            {
                Directory.CreateDirectory(viewDir);
                foreach (FileInfo vf in new DirectoryInfo(viewDir).GetFiles("*.jpg")) { try { vf.Delete(); } catch { } }
            }
            catch { }

            // 页面文件放在安装目录下；不可写时退回程序数据目录
            webRoot = Path.Combine(installDir, "web");
            try
            {
                Directory.CreateDirectory(webRoot);
                ExtractPage();
            }
            catch
            {
                webRoot = Path.Combine(dataDir, "web");
                Directory.CreateDirectory(webRoot);
                ExtractPage();
            }
            stateFile = Path.Combine(dataDir, "state.json");
            indexDir = Path.Combine(dataDir, "index");
            try { Directory.CreateDirectory(indexDir); } catch { }
        }

        void ExtractPage()
        {
            string target = Path.Combine(webRoot, "index.html");
            Stream s = GetType().Assembly.GetManifestResourceStream("index.html");
            if (s == null) return;
            long len = s.Length;
            try
            {
                if (File.Exists(target) && new FileInfo(target).Length == len) return;
            }
            catch { }
            try
            {
                using (FileStream f = File.Create(target)) s.CopyTo(f);
            }
            catch { }
        }

        void LoadState()
        {
            try
            {
                if (File.Exists(stateFile))
                {
                    string json = File.ReadAllText(stateFile, Encoding.UTF8);
                    AppState a = ser.Deserialize<AppState>(json);
                    if (a != null) st = a;
                }
            }
            catch { }
            if (st.sources == null) st.sources = new List<SourceState>();
            if (st.ui == null) st.ui = new Dictionary<string, object>();
            st.sources.RemoveAll(delegate (SourceState x)
            {
                return !Directory.Exists(x.path);
            });
        }

        void SaveState()
        {
            try
            {
                st.sources = st.sources.Where(delegate (SourceState x) { return Directory.Exists(x.path); }).ToList();
                File.WriteAllText(stateFile, ser.Serialize(st), new UTF8Encoding(false));
            }
            catch { }
        }

        void RemapSources()
        {
            for (int i = 0; i < st.sources.Count; i++)
            {
                SourceState s = st.sources[i];
                // 用源 id 生成稳定主机名：删除/添加图源后不会因为下标变化让已发出去的图片 URL 失效
                string host = "src" + s.id + ".pv";
                hostOf[s.id] = host;
                srcPath[s.id] = s.path;
                try
                {
                    core.SetVirtualHostNameToFolderMapping(host, s.path, CoreWebView2HostResourceAccessKind.Allow);
                }
                catch { }
            }
        }

        /* 结束占着 PicVault 的 WebView2 用户数据目录的残留 msedgewebview2 进程（异常退出/休眠后） */
        static void KillStaleWebView()
        {
            try
            {
                string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault", "webview");
                System.Diagnostics.Process[] procs = System.Diagnostics.Process.GetProcessesByName("msedgewebview2");
                foreach (System.Diagnostics.Process p in procs)
                {
                    try
                    {
                        string cl = null;
                        using (System.Management.ManagementObject mo = new System.Management.ManagementObject("Win32_Process.Handle='" + p.Id + "'"))
                        {
                            cl = Convert.ToString(mo["CommandLine"]);
                        }
                        if (cl != null && cl.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            try { p.Kill(); } catch { }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        async void OnLoaded(object sender, EventArgs e)
        {
            InitPaths();
            LoadState();
            bool wvOk = false;
            try
            {
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(
                    null, Path.Combine(dataDir, "webview"));
                await web.EnsureCoreWebView2Async(env);
                wvOk = true;
            }
            catch { wvOk = false; }
            if (!wvOk)
            {
                // 0x8007139F（组或资源的状态不正确）：常见于上一个实例异常退出/休眠恢复后
                // WebView2 进程仍占着用户数据目录，或同一目录被另一个实例使用。清理残留进程后重试一次。
                try { KillStaleWebView(); } catch { }
                try { await Task.Delay(1500); } catch { }
                try
                {
                    CoreWebView2Environment env2 = await CoreWebView2Environment.CreateAsync(
                        null, Path.Combine(dataDir, "webview"));
                    await web.EnsureCoreWebView2Async(env2);
                    wvOk = true;
                }
                catch (Exception ex2)
                {
                    MessageBox.Show(this,
                        "WebView2 初始化失败：\n" + ex2.Message +
                        "\n\n请确认系统已安装 Microsoft Edge WebView2 Runtime，\n并且没有其他 PicVault 窗口在运行。",
                        "PicVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Close();
                    return;
                }
            }

            core = web.CoreWebView2;
            try
            {
                core.ProcessFailed += delegate(object s3, CoreWebView2ProcessFailedEventArgs e3)
                {
                    try
                    {
                        string dd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault");
                        Directory.CreateDirectory(dd);
                        File.AppendAllText(Path.Combine(dd, "crash.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " WebView2 ProcessFailed: " + e3.ProcessFailedKind + " exit=" + e3.ExitCode + " desc=" + e3.ProcessDescription + "\r\n");
                    }
                    catch { }
                };
            }
            catch { }
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            try { core.SetVirtualHostNameToFolderMapping("app.pv", webRoot, CoreWebView2HostResourceAccessKind.Allow); }
            catch { }
            try { core.SetVirtualHostNameToFolderMapping("cache.pv", thumbDir, CoreWebView2HostResourceAccessKind.Allow); }
            catch { }
            try { core.SetVirtualHostNameToFolderMapping("view.pv", viewDir, CoreWebView2HostResourceAccessKind.Allow); }
            catch { }
            try { core.SetVirtualHostNameToFolderMapping("bg.pv", bgDir, CoreWebView2HostResourceAccessKind.Allow); }
            catch { }

            RemapSources();
            // 运行时新增图源的 SetVirtualHostNameToFolderMapping 要等下一次导航才生效（WebView2 行为），
            // 所以统一用 WebResourceRequested 按 host 直接把原图从磁盘读给页面，新增图源也能立刻看原图。
            try
            {
                core.AddWebResourceRequestedFilter("https://src*.pv/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnWebResourceRequested;
            }
            catch { }
            core.WebMessageReceived += OnMessage;
            core.Navigate("https://app.pv/index.html");
        }

        /* ---------------- 图源原图：WebResourceRequested 直接读盘 ---------------- */
        string MimeOf(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".png": return "image/png";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".bmp": return "image/bmp";
                case ".svg": return "image/svg+xml";
                case ".avif": return "image/avif";
                case ".ico": return "image/x-icon";
                case ".mp4": case ".m4v": return "video/mp4";
                case ".mkv": case ".mk3d": return "video/x-matroska";
                case ".webm": return "video/webm";
                case ".avi": return "video/x-msvideo";
                case ".mov": case ".qt": return "video/quicktime";
                case ".wmv": case ".asf": return "video/x-ms-wmv";
                case ".flv": case ".f4v": return "video/x-flv";
                case ".ts": case ".m2ts": case ".mts": return "video/mp2t";
                case ".mpg": case ".mpeg": case ".mpe": case ".mpv": case ".m2v": case ".vob": return "video/mpeg";
                case ".3gp": case ".3g2": return "video/3gpp";
                case ".ogv": case ".ogm": return "video/ogg";
                case ".rm": case ".rmvb": return "application/vnd.rn-realmedia";
                case ".mxf": return "application/mxf";
            }
            return "application/octet-stream";
        }

        void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                Uri u = new Uri(e.Request.Uri);
                string host = u.Host;
                if (!host.StartsWith("src", StringComparison.Ordinal) || !host.EndsWith(".pv", StringComparison.Ordinal)) return;
                string srcId = host.Substring(3, host.Length - 6);
                string root;
                if (!srcPath.TryGetValue(srcId, out root)) return;
                string rel = Uri.UnescapeDataString(u.AbsolutePath.TrimStart('/')).Replace('/', '\\');
                if (rel.Length == 0 || rel.Contains(".."))
                {
                    e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
                    return;
                }
                string full = Path.Combine(root, rel);
                if (!File.Exists(full))
                {
                    e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
                    return;
                }
                string range = null;
                try { range = e.Request.Headers.GetHeader("Range"); } catch { }
                FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long total = fs.Length;
                string mime = MimeOf(full);
                if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && total > 0)
                {
                    string spec = range.Substring(6).Trim();
                    int comma = spec.IndexOf(',');
                    if (comma >= 0) spec = spec.Substring(0, comma);
                    long start = 0, end = total - 1;
                    int dash = spec.IndexOf('-');
                    bool ok = dash >= 0;
                    if (ok)
                    {
                        string a = spec.Substring(0, dash).Trim();
                        string b = spec.Substring(dash + 1).Trim();
                        if (a.Length == 0)
                        {
                            long suffix;
                            ok = long.TryParse(b, out suffix) && suffix > 0;
                            if (ok) { start = Math.Max(0, total - suffix); end = total - 1; }
                        }
                        else
                        {
                            ok = long.TryParse(a, out start);
                            if (ok && b.Length > 0) ok = long.TryParse(b, out end);
                            else if (ok) end = total - 1;
                            if (ok) { start = Math.Max(0, Math.Min(start, total - 1)); end = Math.Max(start, Math.Min(end, total - 1)); }
                        }
                    }
                    if (ok && start <= end)
                    {
                        fs.Seek(start, SeekOrigin.Begin);
                        long len = end - start + 1;
                        string h = "Content-Type: " + mime + "\r\nAccept-Ranges: bytes\r\nContent-Range: bytes " + start + "-" + end + "/" + total +
                                   "\r\nContent-Length: " + len + "\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *";
                        e.Response = core.Environment.CreateWebResourceResponse(new RangeStream(fs, len), 206, "Partial Content", h);
                        return;
                    }
                }
                e.Response = core.Environment.CreateWebResourceResponse(fs, 200, "OK",
                    "Content-Type: " + mime + "\r\nAccept-Ranges: bytes\r\nContent-Length: " + total + "\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *");
            }
            catch
            {
                try { e.Response = core.Environment.CreateWebResourceResponse(null, 500, "Error", "Content-Type: text/plain"); } catch { }
            }
        }

        /* ---------------- 消息 ---------------- */
        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string raw = e.WebMessageAsJson;
            Dictionary<string, object> msg;
            try { msg = ser.Deserialize<Dictionary<string, object>>(raw); }
            catch { return; }
            if (msg == null) return;
            string cmd = Convert.ToString(msg.ContainsKey("cmd") ? msg["cmd"] : "");
            string rid = msg.ContainsKey("rid") ? Convert.ToString(msg["rid"]) : null;

            switch (cmd)
            {
                case "boot": SendBoot(rid); break;
                case "pickFolder": PickFolder(rid); break;
                case "scan": Scan(Convert.ToString(Get(msg, "srcId")), msg.ContainsKey("full") && Convert.ToBoolean(msg["full"])); break;
                case "removeSource": RemoveSource(Convert.ToString(Get(msg, "srcId"))); break;
                case "reveal": Reveal(msg); break;
                case "saveUi": SaveUi(msg); break;
                case "cacheInfo": SendCacheInfo(rid); break;
                case "clearCache": ClearCache(rid); break;
                case "thumb": SendSingleThumb(msg); break;
                case "cancelScan": cancelScan = true; break;
                case "copyFiles": Guard(rid, cmd, delegate { CopyFiles(rid, msg); }); break;
                case "dragFiles": Guard(rid, cmd, delegate { DragFiles(rid, msg); }); break;
                case "deleteFiles": Guard(rid, cmd, delegate { DeleteFiles(rid, msg); }); break;
                case "exportFiles": Guard(rid, cmd, delegate { ExportFiles(rid, msg); }); break;
                case "openFolder": Guard(rid, cmd, delegate { OpenFolder(rid, msg); }); break;
                case "viewRegion": Guard(rid, cmd, delegate { ViewRegion(rid, msg); }); break;
                case "viewPrepare": Guard(rid, cmd, delegate { ViewPrepare(rid, msg); }); break;
                case "saveBg": Guard(rid, cmd, delegate { SaveBg(rid, msg); }); break;
                case "getBg": Guard(rid, cmd, delegate { GetBg(rid); }); break;
                case "clearBg": Guard(rid, cmd, delegate { ClearBg(rid); }); break;
                case "vthumbGet": Guard(rid, cmd, delegate { VThumbGet(rid, msg); }); break;
                case "vthumbSave": Guard(rid, cmd, delegate { VThumbSave(rid, msg); }); break;
                case "vthumbGen": Guard(rid, cmd, delegate { VThumbGen(rid, msg); }); break;
                case "vthumbProbe": Guard(rid, cmd, delegate { VThumbProbe(rid, msg); }); break;
                case "videoPlay": Guard(rid, cmd, delegate { VideoPlay(rid, msg); }); break;
                case "videoStop": Guard(rid, cmd, delegate { VideoStop(rid); }); break;
            }
        }

        object Get(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) ? v : null;
        }

        static readonly object diagLock = new object();
        public static void DiagLog(string s)
        {
            try
            {
                string dd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault");
                Directory.CreateDirectory(dd);
                string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n";
                lock (diagLock) File.AppendAllText(Path.Combine(dd, "diag.log"), line);
            }
            catch { }
        }
        public static string MemStat()
        {
            try
            {
                Process p = Process.GetCurrentProcess();
                return "priv=" + (p.PrivateMemorySize64 >> 20) + "MB ws=" + (p.WorkingSet64 >> 20) + "MB managed=" + (GC.GetTotalMemory(false) >> 20) + "MB thr=" + p.Threads.Count;
            }
            catch { return ""; }
        }
        void Send(object payload)
        {
            if (core == null) return;
            try { Dictionary<string, object> dd = payload as Dictionary<string, object>; if (dd != null) { object evv; if (dd.TryGetValue("ev", out evv)) DiagLog("Send ev=" + evv + " " + MemStat()); } } catch { }
            string json = ser.Serialize(payload);
            Action act = delegate
            {
                try { core.PostWebMessageAsJson(json); }
                catch { }
            };
            try
            {
                if (InvokeRequired) BeginInvoke(act);
                else act();
            }
            catch { }
        }

        void SendBoot(string rid)
        {
            List<object> srcs = new List<object>();
            foreach (SourceState s in st.sources)
            {
                srcs.Add(new Dictionary<string, object>
                {
                    { "id", s.id }, { "name", s.name }, { "path", s.path },
                    { "host", hostOf.ContainsKey(s.id) ? hostOf[s.id] : null }
                });
            }
            Send(new Dictionary<string, object>
            {
                { "ev", "boot" }, { "rid", rid }, { "sources", srcs },
                { "ui", st.ui },
                { "dataDir", dataDir }, { "cacheDir", thumbDir }, { "installDir", installDir }
            });
        }

        /* ---------------- 图源 ---------------- */
        void PickFolder(string rid)
        {
            string picked = null;
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择要加入 PicVault 的图片文件夹";
                dlg.ShowNewFolderButton = false;
                if (dlg.ShowDialog(this) == DialogResult.OK) picked = dlg.SelectedPath;
            }
            if (string.IsNullOrEmpty(picked))
            {
                Send(new Dictionary<string, object> { { "ev", "pickCancel" }, { "rid", rid } });
                return;
            }

            // 相同目录 / 已有图源的子目录 / 包含已有图源的父目录 都拦下来，避免重复索引同一批文件
            string pickedNorm = picked.TrimEnd('\\');
            foreach (SourceState x in st.sources)
            {
                string xn = x.path.TrimEnd('\\');
                if (string.Equals(xn, pickedNorm, StringComparison.OrdinalIgnoreCase))
                {
                    Send(new Dictionary<string, object> { { "ev", "toast" }, { "text", "这个早就收好啦～人家记得的哦" }, { "rid", rid } });
                    return;
                }
                if (pickedNorm.StartsWith(xn + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    Send(new Dictionary<string, object> { { "ev", "toast" }, { "text", "「" + new DirectoryInfo(picked).Name + "」已经包含在图源「" + x.name + "」里啦～不用再单独添加哦" }, { "rid", rid } });
                    return;
                }
                if (xn.StartsWith(pickedNorm + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    Send(new Dictionary<string, object> { { "ev", "toast" }, { "text", "这个文件夹里已经有图源「" + x.name + "」啦～会重复的，换一个吧" }, { "rid", rid } });
                    return;
                }
            }

            SourceState src = new SourceState();
            src.id = "s" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string nm = new DirectoryInfo(picked).Name;
            src.name = string.IsNullOrEmpty(nm) ? picked : nm;
            src.path = picked;
            st.sources.Add(src);
            SaveState();

            RemapSources();
            Send(new Dictionary<string, object>
            {
                { "ev", "source" }, { "rid", rid },
                { "id", src.id }, { "name", src.name }, { "path", src.path },
                { "host", hostOf[src.id] }
            });
            // 扫描由前端统一发起（boot / source 之后），这里不再重复扫
        }

        void RemoveSource(string srcId)
        {
            st.sources.RemoveAll(delegate (SourceState x) { return x.id == srcId; });
            SaveState();
            try
            {
                string oldHost;
                if (hostOf.TryGetValue(srcId, out oldHost) && core != null)
                {
                    System.Reflection.MethodInfo mi = core.GetType().GetMethod("ClearVirtualHostNameToFolderMapping");
                    if (mi != null) mi.Invoke(core, new object[] { oldHost });
                }
            }
            catch { }
            hostOf.Remove(srcId);
            srcPath.Remove(srcId);
            fileCache.Remove(srcId);
            try { File.Delete(IndexFile(srcId)); } catch { }
            RemapSources();
        }

        bool IsImage(string path)
        {
            string e = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(Exts, e) >= 0;
        }

        bool IsGdi(string path)
        {
            string e = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(GdiExts, e) >= 0;
        }

        bool IsVideo(string path)
        {
            string e = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(Exts, e) >= 0 && Array.IndexOf(GdiExts, e) < 0 && e != ".webp" && e != ".avif" && e != ".svg";
        }

        void Scan(string srcId, bool full)
        {
            string root;
            if (!srcPath.TryGetValue(srcId, out root) || !Directory.Exists(root))
            {
                foreach (SourceState s in st.sources) if (s.id == srcId) root = s.path;
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    // 目录不可用也要给前端一个收尾信号，否则进度会一直挂着
                    Send(new Dictionary<string, object> { { "ev", "scanBegin" }, { "srcId", srcId } });
                    Send(new Dictionary<string, object>
                    {
                        { "ev", "chunk" }, { "srcId", srcId }, { "items", new List<object>() },
                        { "total", 0 }, { "done", true }, { "cancelled", false }
                    });
                    Send(new Dictionary<string, object> { { "ev", "scanError" }, { "srcId", srcId }, { "message", "目录不存在或无法访问" } });
                    return;
                }
                srcPath[srcId] = root;
            }
            string sip = srcId;
            string sRoot = root;
            bool forceFull = full;

            Task.Run(delegate
            {
                if (forceFull)
                {
                    DoScan(sip, sRoot);
                    return;
                }

                List<FileItem> items;
                Dictionary<string, long> dirs;
                string vol;
                ulong jid;
                long nextUsn, indexedAt;

                if (LoadIndex(sip, out items, out dirs, out vol, out jid, out nextUsn, out indexedAt))
                {
                    // 立即用上次的索引渲染，随后再做增量校验
                    fileCache[sip] = items;
                    SendIndex[sip] = 0;
                    Send(new Dictionary<string, object> { { "ev", "scanBegin" }, { "srcId", sip } });
                    Send(new Dictionary<string, object>
                    {
                        { "ev", "cacheIndex" }, { "srcId", sip }, { "total", items.Count }, { "indexedAt", indexedAt }
                    });
                    Flush(sip, items, true);
                    Verify(sip, sRoot, items, dirs, vol, jid, nextUsn);
                }
                else
                {
                    DoScan(sip, sRoot);
                }
            });
        }

        /* ---------------- 索引：落盘快照 ---------------- */
        string IndexFile(string srcId) { return Path.Combine(indexDir, "s_" + srcId + ".idx"); }

        string VolumeOf(string root)
        {
            try { return Path.GetPathRoot(root).TrimEnd('\\'); }
            catch { return ""; }
        }

        void SaveIndex(string srcId, string root, List<FileItem> items)
        {
            try
            {
                ulong jid = 0; long f = 0, n = 0;
                TryGetUsn(VolumeOf(root), out jid, out f, out n);

                StringBuilder sb = new StringBuilder(1 << 22);
                sb.Append("PV3\n");
                sb.Append(DateTime.UtcNow.Ticks).Append('|').Append(items.Count).Append('|')
                  .Append(VolumeOf(root)).Append('|').Append(jid).Append('|').Append(n).Append('\n');

                // 目录 mtime 快照（含根目录本身）
                try
                {
                    long rootT = Directory.GetLastWriteTimeUtc(root).Ticks;
                    sb.Append("D\t\t").Append(rootT).Append('\n');   // rel 为空 = 根目录
                    foreach (string d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                    {
                        string rel = d.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                        long t = 0;
                        try { t = Directory.GetLastWriteTimeUtc(d).Ticks; } catch { continue; }
                        sb.Append("D\t").Append(rel).Append('\t').Append(t).Append('\n');
                    }
                }
                catch { }

                foreach (FileItem it in items)
                    sb.Append("F\t").Append(it.rel).Append('\t').Append(it.size).Append('\t').Append(it.mtime).Append('\n');

                string path = IndexFile(srcId);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch { }
        }

        bool LoadIndex(string srcId, out List<FileItem> items, out Dictionary<string, long> dirs,
                       out string volume, out ulong jid, out long nextUsn, out long indexedAt)
        {
            items = null; dirs = null; volume = ""; jid = 0; nextUsn = -1; indexedAt = 0;
            string p = IndexFile(srcId);
            if (!File.Exists(p)) return false;
            try
            {
                string[] lines = File.ReadAllLines(p, Encoding.UTF8);
                if (lines.Length < 2 || !lines[0].StartsWith("PV3")) return false;
                string[] head = lines[1].Split('|');
                if (head.Length < 5) return false;
                long.TryParse(head[0], out indexedAt);
                volume = head[2];
                ulong.TryParse(head[3], out jid);
                long.TryParse(head[4], out nextUsn);

                dirs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                items = new List<FileItem>(Math.Max(16, lines.Length));
                for (int i = 2; i < lines.Length; i++)
                {
                    string ln = lines[i];
                    if (ln.Length < 3) continue;
                    string[] parts = ln.Split('\t');
                    if (ln[0] == 'D' && parts.Length >= 3)
                    {
                        long t;
                        if (long.TryParse(parts[2], out t)) dirs[parts[1]] = t;
                    }
                    else if (ln[0] == 'F' && parts.Length >= 4)
                    {
                        FileItem it = new FileItem();
                        it.rel = parts[1];
                        it.name = it.rel.Contains("/") ? it.rel.Substring(it.rel.LastIndexOf('/') + 1) : it.rel;
                        long sz = 0, mt = 0;
                        long.TryParse(parts[2], out sz);
                        long.TryParse(parts[3], out mt);
                        it.size = sz;
                        it.mtime = mt;
                        items.Add(it);
                    }
                }
                return true;
            }
            catch { return false; }
        }

        /* ---------------- NTFS USN 日志（用于"卷上没动过"的快速判定） ---------------- */
        const uint GENERIC_READ = 0x80000000;
        const uint FILE_SHARE_READ = 0x1;
        const uint FILE_SHARE_WRITE = 0x2;
        const uint OPEN_EXISTING = 3;
        const uint FSCTL_QUERY_USN_JOURNAL = 0x000900f4;

        [StructLayout(LayoutKind.Sequential)]
        struct USN_JOURNAL_DATA
        {
            public ulong UsnJournalID;
            public long FirstUsn;
            public long NextUsn;
            public long LowestValidUsn;
            public long MaxUsn;
            public ulong MaximumSize;
            public ulong AllocationDelta;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint ret, IntPtr ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        static bool TryGetUsn(string volume, out ulong journalId, out long firstUsn, out long nextUsn)
        {
            journalId = 0; firstUsn = 0; nextUsn = 0;
            if (string.IsNullOrEmpty(volume)) return false;
            IntPtr h = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                h = CreateFileW(@"\\.\" + volume, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.ToInt64() == -1) return false;

                int size = Marshal.SizeOf(typeof(USN_JOURNAL_DATA));
                buf = Marshal.AllocHGlobal(size);
                uint ret;
                if (!DeviceIoControl(h, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, buf, (uint)size, out ret, IntPtr.Zero))
                    return false;

                USN_JOURNAL_DATA d = (USN_JOURNAL_DATA)Marshal.PtrToStructure(buf, typeof(USN_JOURNAL_DATA));
                journalId = d.UsnJournalID;
                firstUsn = d.FirstUsn;
                nextUsn = d.NextUsn;
                return true;
            }
            catch { return false; }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (h != IntPtr.Zero && h.ToInt64() != -1) CloseHandle(h);
            }
        }

        /* ---------------- 增量校验：目录级比对 + USN 短路 ---------------- */
        void Verify(string srcId, string root, List<FileItem> items, Dictionary<string, long> dirs,
                    string volume, ulong jid, long nextUsn)
        {
            // 1) USN 快速短路：卷上没有任何新变更 → 索引直接有效
            ulong curJid; long curFirst, curNext;
            if (TryGetUsn(volume, out curJid, out curFirst, out curNext) && curJid == jid && nextUsn >= 0)
            {
                if (curNext == nextUsn)
                {
                    fileCache[srcId] = items;
                    Send(new Dictionary<string, object>
                    {
                        { "ev", "verified" }, { "srcId", srcId }, { "patched", 0 },
                        { "total", items.Count }, { "via", "usn" }
                    });
                    return;
                }
                if (curFirst > nextUsn)
                {
                    // 日志被截断/重建，无法确认增量，退化为全量扫描
                    DoScan(srcId, root);
                    return;
                }
            }

            // 2) 目录级比对
            Dictionary<string, List<FileItem>> byDir = new Dictionary<string, List<FileItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (FileItem it in items)
            {
                string d = it.rel.Contains("/") ? it.rel.Substring(0, it.rel.LastIndexOf('/')) : "";
                List<FileItem> lst;
                if (!byDir.TryGetValue(d, out lst)) { lst = new List<FileItem>(); byDir[d] = lst; }
                lst.Add(it);
            }

            List<object> added = new List<object>();
            List<string> removed = new List<string>();
            List<object> changed = new List<object>();

            List<string> curDirs = new List<string>();
            curDirs.Add("");
            try
            {
                foreach (string d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                    curDirs.Add(d.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/'));
            }
            catch { DoScan(srcId, root); return; }

            HashSet<string> curSet = new HashSet<string>(curDirs, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, long> kv in dirs)
            {
                if (curSet.Contains(kv.Key)) continue;
                List<FileItem> lst;
                if (byDir.TryGetValue(kv.Key, out lst)) foreach (FileItem it in lst) removed.Add(it.rel);
            }

            foreach (string d in curDirs)
            {
                long old;
                bool isNew = !dirs.TryGetValue(d, out old);
                string full = d.Length == 0 ? root : Path.Combine(root, d.Replace('/', '\\'));
                long cur;
                try { cur = Directory.GetLastWriteTimeUtc(full).Ticks; } catch { continue; }
                if (!isNew && old == cur) continue;

                List<FileItem> oldList;
                if (!byDir.TryGetValue(d, out oldList)) oldList = new List<FileItem>();
                Dictionary<string, FileItem> oldByRel = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
                foreach (FileItem it in oldList) oldByRel[it.rel] = it;

                HashSet<string> curNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (string fp in Directory.EnumerateFiles(full))
                    {
                        if (!IsImage(fp)) continue;
                        FileInfo fi;
                        try { fi = new FileInfo(fp); } catch { continue; }
                        string rel = d.Length == 0 ? fi.Name : d + "/" + fi.Name;
                        curNames.Add(rel);
                        long mtime = ToUnix(fi.LastWriteTimeUtc);
                        FileItem oldIt;
                        if (oldByRel.TryGetValue(rel, out oldIt))
                        {
                            if (oldIt.size != fi.Length || oldIt.mtime != mtime)
                                changed.Add(new Dictionary<string, object>
                                {
                                    { "rel", rel }, { "name", fi.Name }, { "size", fi.Length }, { "mtime", mtime }
                                });
                        }
                        else
                        {
                            added.Add(new Dictionary<string, object>
                            {
                                { "rel", rel }, { "name", fi.Name }, { "size", fi.Length }, { "mtime", mtime }
                            });
                        }
                    }
                }
                catch { }

                foreach (FileItem it in oldList)
                    if (!curNames.Contains(it.rel)) removed.Add(it.rel);
            }

            if (added.Count == 0 && removed.Count == 0 && changed.Count == 0)
            {
                SaveIndex(srcId, root, items);
                fileCache[srcId] = items;
                Send(new Dictionary<string, object>
                {
                    { "ev", "verified" }, { "srcId", srcId }, { "patched", 0 },
                    { "total", items.Count }, { "via", "tree" }
                });
                return;
            }

            // 3) 应用补丁并回写索引
            HashSet<string> remSet = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
            // 先算出被删 / 被替换的旧缩略图 key（必须在 changed 改写 size/mtime 之前取，否则算出来的是新 key）
            List<string> oldThumbCand = new List<string>();
            if (removed.Count > 0 || changed.Count > 0)
            {
                Dictionary<string, FileItem> oldMap = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
                foreach (FileItem it in items) oldMap[it.rel] = it;
                foreach (string r in removed)
                {
                    FileItem oi;
                    if (oldMap.TryGetValue(r, out oi)) oldThumbCand.Add(ThumbKey(oi));
                }
                foreach (object o in changed)
                {
                    string r = Convert.ToString(((Dictionary<string, object>)o)["rel"]);
                    FileItem oi;
                    if (oldMap.TryGetValue(r, out oi)) oldThumbCand.Add(ThumbKey(oi));
                }
            }
            Dictionary<string, FileItem> nextByRel = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
            List<FileItem> next = new List<FileItem>(items.Count + added.Count);
            foreach (FileItem it in items)
            {
                if (remSet.Contains(it.rel)) continue;
                next.Add(it);
                nextByRel[it.rel] = it;
            }
            foreach (object o in changed)
            {
                Dictionary<string, object> cd = (Dictionary<string, object>)o;
                string rel = Convert.ToString(cd["rel"]);
                FileItem it;
                if (nextByRel.TryGetValue(rel, out it))
                {
                    it.size = Convert.ToInt64(cd["size"]);
                    it.mtime = Convert.ToInt64(cd["mtime"]);
                }
            }
            foreach (object o in added)
            {
                Dictionary<string, object> ad = (Dictionary<string, object>)o;
                FileItem it = new FileItem();
                it.rel = Convert.ToString(ad["rel"]);
                it.name = Convert.ToString(ad["name"]);
                it.size = Convert.ToInt64(ad["size"]);
                it.mtime = Convert.ToInt64(ad["mtime"]);
                next.Add(it);
            }

            // 被删掉 / 已被替换（大小或时间变了）的旧文件：缩略图缓存直接删除（不进回收站）
            try
            {
                if (oldThumbCand.Count > 0)
                {
                    HashSet<string> keep = new HashSet<string>();
                    foreach (FileItem it in next) keep.Add(ThumbKey(it));
                    PurgeThumbKeys(oldThumbCand, keep);
                    DiagLog("Verify thumbs purged cand=" + oldThumbCand.Count + " removed=" + removed.Count + " changed=" + changed.Count);
                }
            }
            catch { }

            fileCache[srcId] = next;
            SaveIndex(srcId, root, next);

            Send(new Dictionary<string, object>
            {
                { "ev", "patch" }, { "srcId", srcId },
                { "added", added }, { "removed", removed }, { "changed", changed },
                { "total", next.Count }, { "via", "tree" }
            });
        }

        void DoScan(string srcId, string root)
        {
            DiagLog("DoScan enter src=" + srcId + " root=" + root + " " + MemStat());
            cancelScan = false;
            SendIndex[srcId] = 0;
            // 通知前端：这次扫描会从头开始，请清空该源已有条目（防止重复累积）
            Send(new Dictionary<string, object> { { "ev", "scanBegin" }, { "srcId", srcId } });

            // 全量扫描前先读一份旧索引，扫完后用来找出「已经不存在的文件」并清掉它们的缩略图
            List<FileItem> oldItems = null;
            try
            {
                List<FileItem> oi;
                Dictionary<string, long> od;
                string ov;
                ulong oj;
                long on, oa;
                if (LoadIndex(srcId, out oi, out od, out ov, out oj, out on, out oa)) oldItems = oi;
            }
            catch { oldItems = null; }

            List<FileItem> all = new List<FileItem>();
            string err = null;
            try
            {
                foreach (string p in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (cancelScan) break;
                    if (!IsImage(p)) continue;
                    FileInfo fi;
                    try { fi = new FileInfo(p); } catch { continue; }
                    FileItem it = new FileItem();
                    it.rel = p.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                    it.name = fi.Name;
                    it.size = fi.Length;
                    it.mtime = ToUnix(fi.LastWriteTimeUtc);
                    all.Add(it);
                    if (all.Count % 400 == 0) { DiagLog("DoScan n=" + all.Count + " " + MemStat()); Flush(srcId, all, false); }
                }
            }
            catch (Exception ex) { err = ex.Message; }

            DiagLog("DoScan enum done n=" + all.Count + " err=" + err + " " + MemStat());
            fileCache[srcId] = all;
            Flush(srcId, all, true);
            DiagLog("DoScan flush done " + MemStat());
            if (err != null) Send(new Dictionary<string, object> { { "ev", "scanError" }, { "srcId", srcId }, { "message", err } });
            // 缩略图改为按需生成（前端请求哪张生成哪张），不再全量预生成
            if (!cancelScan)
            {
                SaveIndex(srcId, root, all);
                // 完整扫描成功：旧索引里有、新列表里已经没有了（或大小/时间变了）的文件，缩略图缓存直接删除（不进回收站）
                if (err == null && oldItems != null && oldItems.Count > 0)
                {
                    try
                    {
                        HashSet<string> keep = new HashSet<string>();
                        foreach (FileItem it in all) keep.Add(ThumbKey(it));
                        List<string> cand = new List<string>();
                        foreach (FileItem oi in oldItems) { string k = ThumbKey(oi); if (!keep.Contains(k)) cand.Add(k); }
                        if (cand.Count > 0)
                        {
                            PurgeThumbKeys(cand, null);
                            DiagLog("DoScan thumbs purged cand=" + cand.Count + " old=" + oldItems.Count + " new=" + all.Count);
                        }
                    }
                    catch { }
                }
            }
            DiagLog("DoScan end n=" + all.Count + " " + MemStat());
        }

        long ToUnix(DateTime utc)
        {
            return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        void Flush(string srcId, List<FileItem> all, bool done)
        {
            // 分批发送，避免一次几 MB 的消息
            int sent = SendIndex.ContainsKey(srcId) ? SendIndex[srcId] : 0;
            DiagLog("Flush enter sent=" + sent + " all=" + all.Count + " done=" + done + " " + MemStat());
            const int CH = 400;
            while (sent < all.Count)
            {
                int take = Math.Min(CH, all.Count - sent);
                List<object> chunk = new List<object>();
                for (int i = sent; i < sent + take; i++)
                {
                    FileItem f = all[i];
                    chunk.Add(new Dictionary<string, object>
                    {
                        { "rel", f.rel }, { "name", f.name }, { "size", f.size }, { "mtime", f.mtime }
                    });
                }
                Send(new Dictionary<string, object>
                {
                    { "ev", "chunk" }, { "srcId", srcId }, { "items", chunk }, { "total", all.Count }, { "done", false }
                });
                sent += take;
            }
            SendIndex[srcId] = sent;
            if (done)
            {
                Send(new Dictionary<string, object>
                {
                    { "ev", "chunk" }, { "srcId", srcId }, { "items", new List<object>() },
                    { "total", all.Count }, { "done", true }, { "cancelled", cancelScan }
                });
                SendIndex[srcId] = 0;
            }
        }

        Dictionary<string, int> SendIndex = new Dictionary<string, int>();

        /* ---------------- 缩略图 ---------------- */
        string ThumbKey(FileItem f)
        {
            // v2: 缩略图开始应用 EXIF Orientation，旧缓存作废
            string s = "v2|" + f.rel + "|" + f.size + "|" + f.mtime;
            using (SHA1 sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 12; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        string ThumbUrl(FileItem f)
        {
            string key = ThumbKey(f);
            string path = Path.Combine(thumbDir, key + ".jpg");
            if (File.Exists(path)) return "https://cache.pv/" + key + ".jpg";
            return null;
        }

        /* 删掉某个文件对应的缩略图缓存（直接删除，不进回收站）；包含超大图的 _big 优化预览 */
        void DeleteThumbByKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            try
            {
                string p = Path.Combine(thumbDir, key + ".jpg");
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
            try
            {
                string b = Path.Combine(thumbDir, key + "_big.jpg");
                if (File.Exists(b)) File.Delete(b);
            }
            catch { }
        }

        /* 给一批旧的缩略图 key 做清理：仅当这些 key 不再被 keep 中任何现存文件引用时才删 */
        void PurgeThumbKeys(List<string> candidates, HashSet<string> keep)
        {
            if (candidates == null || candidates.Count == 0) return;
            foreach (string k in candidates)
            {
                if (keep != null && keep.Contains(k)) continue;
                DeleteThumbByKey(k);
            }
        }

        void BuildThumbs(string srcId, List<FileItem> all)
        {
            DiagLog("BuildThumbs src=" + srcId + " n=" + all.Count + " " + MemStat());
            string root = srcPath.ContainsKey(srcId) ? srcPath[srcId] : null;
            if (root == null) return;
            foreach (FileItem f in all)
            {
                while (thumbBusy > 2) Thread.Sleep(15);
                Interlocked.Increment(ref thumbBusy);
                FileItem item = f;
                string sip = srcId;
                string sroot = root;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { MakeOne(sip, sroot, item); }
                    finally { Interlocked.Decrement(ref thumbBusy); }
                });
            }
        }

        /* 超大图片（>1 亿像素或 >60MB）走 WIC 按目标尺寸解码，避免整张解码把内存吃满 */
        static Bitmap WicScaled(string path, int maxDim, int orientation)
        {
            int ow = 0, oh = 0;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                BitmapDecoder dec = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                BitmapFrame frame = dec.Frames[0];
                ow = frame.PixelWidth;
                oh = frame.PixelHeight;
            }
            double sc = Math.Min(1.0, (double)maxDim / Math.Max(ow, oh));
            Bitmap bmp;
            using (FileStream fs2 = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                BitmapImage bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                if (sc < 1.0)
                {
                    if (ow >= oh) bi.DecodePixelWidth = Math.Max(1, (int)Math.Round(ow * sc));
                    else bi.DecodePixelHeight = Math.Max(1, (int)Math.Round(oh * sc));
                }
                bi.StreamSource = fs2;
                bi.EndInit();
                bi.Freeze();
                using (MemoryStream ms = new MemoryStream())
                {
                    BmpBitmapEncoder enc = new BmpBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bi));
                    enc.Save(ms);
                    ms.Position = 0;
                    using (Bitmap tmp = new Bitmap(ms)) bmp = new Bitmap(tmp);
                }
            }
            if (orientation != 1)
            {
                RotateFlipType rf = ToRotateFlip(orientation);
                if (rf != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(rf);
            }
            return bmp;
        }

        static Bitmap ScaleTo(Bitmap src, int maxDim)
        {
            int sw = src.Width, sh = src.Height;
            double sc = Math.Min(1.0, (double)maxDim / Math.Max(sw, sh));
            int tw = Math.Max(1, (int)Math.Round(sw * sc));
            int th = Math.Max(1, (int)Math.Round(sh * sc));
            Bitmap dst = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.Clear(Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(src, 0, 0, tw, th);
            }
            return dst;
        }

        /* 大图的「优化预览」：长边 2048 的 JPEG，灯箱用它代替原图 */
        void EnsureBig(string full, int orientation, string bigPath)
        {
            try
            {
                using (Bitmap b = WicScaled(full, 2048, orientation)) SaveJpeg(b, bigPath);
            }
            catch { }
        }

        bool BuildThumbGdi(string full, string outPath, out int w, out int h)
        {
            w = 0; h = 0;
            try
            {
                using (Image img = Image.FromFile(full))
                {
                    int ow = img.Width, oh = img.Height;
                    int orientation = TryGetOrientation(full);
                    bool swap = orientation >= 5 && orientation <= 8;
                    int lw = swap ? oh : ow;
                    int lh = swap ? ow : oh;
                    double sc = Math.Min(1.0, 560.0 / Math.Max(lw, lh));
                    int tw = Math.Max(1, (int)Math.Round(lw * sc));
                    int th = Math.Max(1, (int)Math.Round(lh * sc));
                    int pw = swap ? th : tw;
                    int ph = swap ? tw : th;
                    using (Bitmap bmp = new Bitmap(pw, ph, PixelFormat.Format24bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.White);
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                            g.DrawImage(img, 0, 0, pw, ph);
                        }
                        RotateFlipType rf = ToRotateFlip(orientation);
                        if (rf != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(rf);
                        SaveJpeg(bmp, outPath);
                    }
                    w = lw; h = lh;
                    return true;
                }
            }
            catch { return false; }
        }

        static readonly SemaphoreSlim thumbGate = new SemaphoreSlim(2);
        void MakeOne(string srcId, string root, FileItem f)
        {
            // 内存保险：处理前若进程私有内存已超过 900MB，先回收；回收仍不降就跳过这张（占位），避免继续堆积导致进程崩溃
            try
            {
                long p0 = Process.GetCurrentProcess().PrivateMemorySize64 >> 20;
                if (p0 > 900)
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    long p1 = Process.GetCurrentProcess().PrivateMemorySize64 >> 20;
                    if (p1 > 900)
                    {
                        DiagLog("MakeOne SKIP highmem priv=" + p1 + "MB " + f.name);
                        Send(new Dictionary<string, object> { { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel }, { "url", null }, { "w", 0 }, { "h", 0 } });
                        return;
                    }
                }
            }
            catch { }
            thumbGate.Wait();
            try { MakeOneInner(srcId, root, f); }
            finally { thumbGate.Release(); }
        }
        void MakeOneInner(string srcId, string root, FileItem f)
        {
            DiagLog("MakeOne enter " + f.name + " size=" + f.size + " " + MemStat());
            string key = ThumbKey(f);
            string outPath = Path.Combine(thumbDir, key + ".jpg");
            string bigPath = Path.Combine(thumbDir, key + "_big.jpg");
            string full = Path.Combine(root, f.rel.Replace('/', '\\'));
            int w = 0, h = 0;
            if (IsVideo(full))
            {
                // 视频的缩略图/时长由前端用 <video> 截帧得到，宿主不生成
                Send(new Dictionary<string, object> { { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel }, { "url", null }, { "w", 0 }, { "h", 0 }, { "video", true } });
                return;
            }

            int ow0 = 0, oh0 = 0;
            bool hasSize = TryGetImageSize(full, out ow0, out oh0);
            bool huge = (f.size > 8L * 1024 * 1024) || (hasSize && (long)ow0 * (long)oh0 > 24000000L);
            // 缩略图完成后若非托管内存偏高，强制一次 GC 让 GDI+/WIC 的中间对象及时释放
            try { Process cp = Process.GetCurrentProcess(); if ((cp.PrivateMemorySize64 >> 20) > 500) { int before = (int)(cp.PrivateMemorySize64 >> 20); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); cp.Refresh(); DiagLog("MemGuard GC before=" + before + "MB after=" + (cp.PrivateMemorySize64 >> 20) + "MB " + MemStat()); } } catch { }
            int orientation = TryGetOrientation(full);
            bool swap = orientation >= 5 && orientation <= 8;

            if (File.Exists(outPath))
            {
                // 命中缓存：尺寸要取原图的，不能拿缩略图尺寸冒充
                if (!hasSize)
                {
                    try
                    {
                        using (Image t = Image.FromFile(outPath)) { w = t.Width; h = t.Height; }
                    }
                    catch { w = 0; h = 0; }
                }
                else
                {
                    w = swap ? oh0 : ow0;
                    h = swap ? ow0 : oh0;
                }
                if (huge && !File.Exists(bigPath)) EnsureBig(full, orientation, bigPath);
            }
            else if (!IsGdi(full))
            {
                // svg/webp/avif 交给前端直接用原图兜底
                Send(new Dictionary<string, object>
                {
                    { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel }, { "url", null }, { "w", 0 }, { "h", 0 }
                });
                return;
            }
            else if (huge)
            {
                bool ok = false;
                try
                {
                    using (Bitmap b2048 = WicScaled(full, 2048, orientation))
                    {
                        SaveJpeg(b2048, bigPath);
                        using (Bitmap b560 = ScaleTo(b2048, 560)) SaveJpeg(b560, outPath);
                        w = hasSize ? (swap ? oh0 : ow0) : b2048.Width;
                        h = hasSize ? (swap ? ow0 : oh0) : b2048.Height;
                        ok = true;
                    }
                }
                catch { }
                if (!ok && !BuildThumbGdi(full, outPath, out w, out h))
                {
                    Send(new Dictionary<string, object>
                    {
                        { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel }, { "url", null }, { "w", 0 }, { "h", 0 }
                    });
                    return;
                }
            }
            else
            {
                if (!BuildThumbGdi(full, outPath, out w, out h))
                {
                    Send(new Dictionary<string, object>
                    {
                        { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel }, { "url", null }, { "w", 0 }, { "h", 0 }
                    });
                    return;
                }
            }

            string previewUrl = (huge && File.Exists(bigPath)) ? ("https://cache.pv/" + key + "_big.jpg?t=" + f.mtime) : null;
            Send(new Dictionary<string, object>
            {
                { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel },
                { "url", "https://cache.pv/" + key + ".jpg?t=" + f.mtime },
                { "w", w }, { "h", h },
                { "preview", previewUrl },
                { "huge", huge }
            });
        }

        /* ---------------- EXIF Orientation ---------------- */
        static int U16(byte[] b, int o, bool le)
        {
            return le ? (b[o] | (b[o + 1] << 8)) : ((b[o] << 8) | b[o + 1]);
        }
        static int U32(byte[] b, int o, bool le)
        {
            return le ? (b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24))
                      : ((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
        }

        /* 从 JPEG 的 APP1(EXIF) 里读 Orientation(0x0112)，不需要解码像素；读不到返回 1 */
        static int TryGetOrientation(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.ReadByte() != 0xFF || fs.ReadByte() != 0xD8) return 1;
                    while (true)
                    {
                        int b0 = fs.ReadByte();
                        if (b0 < 0) break;
                        if (b0 != 0xFF) continue;
                        int b1 = fs.ReadByte();
                        while (b1 == 0xFF) b1 = fs.ReadByte();
                        if (b1 < 0) break;
                        if (b1 == 0xD9 || b1 == 0xDA) break;
                        if (b1 == 0x01 || (b1 >= 0xD0 && b1 <= 0xD7)) continue;
                        int len = (fs.ReadByte() << 8) | fs.ReadByte();
                        if (len < 2) break;
                        if (b1 == 0xE1)
                        {
                            byte[] seg = new byte[len - 2];
                            int read = 0;
                            while (read < seg.Length)
                            {
                                int r = fs.Read(seg, read, seg.Length - read);
                                if (r <= 0) break;
                                read += r;
                            }
                            if (read >= 14 && seg[0] == 'E' && seg[1] == 'x' && seg[2] == 'i' && seg[3] == 'f' && seg[4] == 0 && seg[5] == 0)
                            {
                                int o = ParseExifOrientation(seg, 6);
                                if (o >= 1 && o <= 8) return o;
                            }
                        }
                        else
                        {
                            long next = fs.Position + (len - 2);
                            if (next <= fs.Length) fs.Position = next;
                            else break;
                        }
                    }
                }
            }
            catch { }
            return 1;
        }

        static int ParseExifOrientation(byte[] seg, int start)
        {
            if (seg.Length < start + 8) return 0;
            bool le = seg[start] == 0x49 && seg[start + 1] == 0x49;
            bool be = seg[start] == 0x4D && seg[start + 1] == 0x4D;
            if (!le && !be) return 0;
            int ifd = start + U32(seg, start + 4, le);
            if (ifd < 0 || ifd + 2 > seg.Length) return 0;
            int cnt = U16(seg, ifd, le);
            for (int i = 0; i < cnt; i++)
            {
                int e = ifd + 2 + i * 12;
                if (e + 12 > seg.Length) break;
                if (U16(seg, e, le) == 0x0112) return U16(seg, e + 8, le);
            }
            return 0;
        }

        static RotateFlipType ToRotateFlip(int o)
        {
            switch (o)
            {
                case 2: return RotateFlipType.RotateNoneFlipX;
                case 3: return RotateFlipType.Rotate180FlipNone;
                case 4: return RotateFlipType.RotateNoneFlipY;
                case 5: return RotateFlipType.Rotate90FlipX;
                case 6: return RotateFlipType.Rotate90FlipNone;
                case 7: return RotateFlipType.Rotate270FlipX;
                case 8: return RotateFlipType.Rotate270FlipNone;
                default: return RotateFlipType.RotateNoneFlipNone;
            }
        }

        /* 只读文件头拿原始分辨率（PNG / JPEG / GIF / BMP），不解码像素，几十微秒级 */
        static bool TryGetImageSize(string path, out int w, out int h)
        {
            w = 0; h = 0;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] buf = new byte[32];
                    int n = fs.Read(buf, 0, 32);
                    if (n >= 24)
                    {
                        if (buf[0] == 0x89 && buf[1] == 0x50 && buf[2] == 0x4E && buf[3] == 0x47)   // PNG
                        {
                            w = (buf[16] << 24) | (buf[17] << 16) | (buf[18] << 8) | buf[19];
                            h = (buf[20] << 24) | (buf[21] << 16) | (buf[22] << 8) | buf[23];
                            return w > 0 && h > 0;
                        }
                        if (buf[0] == 'G' && buf[1] == 'I' && buf[2] == 'F')                          // GIF
                        {
                            w = buf[6] | (buf[7] << 8);
                            h = buf[8] | (buf[9] << 8);
                            return w > 0 && h > 0;
                        }
                        if (buf[0] == 'B' && buf[1] == 'M')                                           // BMP
                        {
                            w = BitConverter.ToInt32(buf, 18);
                            h = Math.Abs(BitConverter.ToInt32(buf, 22));
                            return w > 0 && h > 0;
                        }
                    }
                    if (n >= 4 && buf[0] == 0xFF && buf[1] == 0xD8)                                    // JPEG
                    {
                        fs.Position = 2;
                        for (int guard = 0; guard < 20000; guard++)
                        {
                            int b = fs.ReadByte();
                            if (b < 0) return false;
                            if (b != 0xFF) continue;
                            int marker = fs.ReadByte();
                            while (marker == 0xFF) marker = fs.ReadByte();
                            if (marker < 0) return false;
                            if (marker == 0xD8 || marker == 0xD9 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                            int hi = fs.ReadByte(), lo = fs.ReadByte();
                            if (hi < 0 || lo < 0) return false;
                            int len = (hi << 8) | lo;
                            if (len < 2) return false;
                            bool isSof = (marker >= 0xC0 && marker <= 0xC3) || (marker >= 0xC5 && marker <= 0xC7)
                                      || (marker >= 0xC9 && marker <= 0xCB) || (marker >= 0xCD && marker <= 0xCF);
                            if (isSof)
                            {
                                byte[] sof = new byte[5];
                                if (fs.Read(sof, 0, 5) < 5) return false;
                                h = (sof[1] << 8) | sof[2];
                                w = (sof[3] << 8) | sof[4];
                                return w > 0 && h > 0;
                            }
                            fs.Position += len - 2;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        void SaveJpeg(Bitmap bmp, string path)        {
            try
            {
                ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders()
                    .First(delegate (ImageCodecInfo c) { return c.FormatID == ImageFormat.Jpeg.Guid; });
                EncoderParameters ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
                bmp.Save(path, codec, ep);
            }
            catch { }
        }

        void SendSingleThumb(Dictionary<string, object> msg)
        {
            string srcId = Convert.ToString(Get(msg, "srcId"));
            DiagLog("thumbReq " + Convert.ToString(Get(msg, "rel")) + " " + MemStat());
            string rel = Convert.ToString(Get(msg, "rel"));
            string rid = msg.ContainsKey("rid") ? Convert.ToString(msg["rid"]) : null;
            string root;
            if (!srcPath.TryGetValue(srcId, out root))
            {
                Send(new Dictionary<string, object> { { "ev", "thumbAck" }, { "rid", rid } });
                return;
            }
            FileItem f = new FileItem();
            f.rel = rel;
            string full = Path.Combine(root, rel.Replace('/', '\\'));
            try
            {
                FileInfo fi = new FileInfo(full);
                f.name = fi.Name; f.size = fi.Length; f.mtime = ToUnix(fi.LastWriteTimeUtc);
            }
            catch
            {
                Send(new Dictionary<string, object> { { "ev", "thumbAck" }, { "rid", rid } });
                return;
            }
            string sid = srcId;
            string sroot = root;
            FileItem item = f;
            string ackId = rid;
            // 生成完成后再 ack，前端据此控制并发
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { MakeOne(sid, sroot, item); }
                finally
                {
                    Send(new Dictionary<string, object> { { "ev", "thumbAck" }, { "rid", ackId } });
                }
            });
        }

        /* ---------------- 其它命令 ---------------- */
        void Reveal(Dictionary<string, object> msg)
        {
            string srcId = Convert.ToString(Get(msg, "srcId"));
            string rel = Convert.ToString(Get(msg, "rel"));
            string root = null;
            if (!string.IsNullOrEmpty(srcId)) srcPath.TryGetValue(srcId, out root);

            if (!string.IsNullOrEmpty(rel) && root != null)
            {
                string full = Path.Combine(root, rel.Replace('/', '\\'));
                if (File.Exists(full))
                {
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + full + "\"");
                    return;
                }
            }
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
            {
                System.Diagnostics.Process.Start("explorer.exe", "\"" + root + "\"");
            }
        }

        /* ---------------- 文件操作：复制 / 删除(回收站) / 导出 / 打开目录 ---------------- */
        List<Dictionary<string, object>> GetItemList(Dictionary<string, object> msg)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            object v;
            if (msg == null || !msg.TryGetValue("items", out v) || v == null) return list;
            System.Collections.IEnumerable ie = v as System.Collections.IEnumerable;
            if (ie == null || v is string) return list;
            foreach (object o in ie)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null)
                {
                    System.Collections.IDictionary idict = o as System.Collections.IDictionary;
                    if (idict != null)
                    {
                        d = new Dictionary<string, object>();
                        foreach (System.Collections.DictionaryEntry de in idict)
                            d[Convert.ToString(de.Key)] = de.Value;
                    }
                }
                if (d != null) list.Add(d);
            }
            return list;
        }

        string FullOf(object srcIdObj, object relObj)
        {
            string srcId = Convert.ToString(srcIdObj);
            string rel = Convert.ToString(relObj);
            if (string.IsNullOrEmpty(srcId) || string.IsNullOrEmpty(rel)) return null;
            string root;
            if (!srcPath.TryGetValue(srcId, out root) || string.IsNullOrEmpty(root)) return null;
            return Path.Combine(root, rel.Replace('/', '\\'));
        }

        void Guard(string rid, string cmd, Action body)
        {
            try { DiagLog("cmd=" + cmd + " rid=" + rid + " " + MemStat()); } catch { }
            try { body(); }
            catch (Exception ex)
            {
                Reply(rid, new Dictionary<string, object>
                {
                    { "fail", 1 },
                    { "ok", 0 },
                    { "okRel", new List<string>() },
                    { "firstErr", cmd + ": " + ex.GetType().Name + " " + ex.Message }, { "tb", (ex.StackTrace ?? "").Replace("\r", " ").Replace("\n", " | ") }
                });
            }
        }
        void Reply(string rid, Dictionary<string, object> extra)
        {
            Dictionary<string, object> m = new Dictionary<string, object>();
            m["ev"] = "reply";
            m["rid"] = rid;
            if (extra != null) foreach (KeyValuePair<string, object> kv in extra) m[kv.Key] = kv.Value;
            Send(m);
        }

        void CopyFiles(string rid, Dictionary<string, object> msg)
        {
            List<string> paths = new List<string>();
            foreach (Dictionary<string, object> d in GetItemList(msg))
            {
                string p = FullOf(Get(d, "srcId"), Get(d, "rel"));
                if (p != null && File.Exists(p)) paths.Add(p);
            }
            bool ok = false;
            try
            {
                if (paths.Count > 0)
                {
                    System.Collections.Specialized.StringCollection sc = new System.Collections.Specialized.StringCollection();
                    foreach (string p in paths) sc.Add(p);
                    Clipboard.SetFileDropList(sc);
                    ok = true;
                }
            }
            catch { }
            Reply(rid, new Dictionary<string, object> { { "ok", ok }, { "count", paths.Count } });
        }

        /* 从页面发起原生文件拖拽：拖到资源管理器 / 聊天软件拿到的是真实文件（CF_HDROP），而不是 https 链接 */
        void DragFiles(string rid, Dictionary<string, object> msg)
        {
            List<string> paths = new List<string>();
            foreach (Dictionary<string, object> d in GetItemList(msg))
            {
                string p = FullOf(Get(d, "srcId"), Get(d, "rel"));
                if (p != null && File.Exists(p)) paths.Add(p);
            }
            Reply(rid, new Dictionary<string, object> { { "ok", paths.Count > 0 }, { "count", paths.Count } });
            if (paths.Count == 0) return;
            try
            {
                // 只有真实按住鼠标左键时才进入 DoDragDrop 的模态循环，避免误触发后界面卡住
                if ((Control.MouseButtons & MouseButtons.Left) == 0) return;
                System.Collections.Specialized.StringCollection sc = new System.Collections.Specialized.StringCollection();
                foreach (string p in paths) sc.Add(p);
                DataObject data = new DataObject();
                data.SetFileDropList(sc);
                data.SetData("FileNameW", paths[0]);
                data.SetData("FileName", paths[0]);
                // 必须在 UI 线程、鼠标按下期间调用；DoDragDrop 会进入模态拖拽循环
                web.DoDragDrop(data, DragDropEffects.Copy);
            }
            catch { }
        }

        void DeleteFiles(string rid, Dictionary<string, object> msg)
        {
            List<string> okRel = new List<string>();
            List<string> okSrc = new List<string>();
            int fail = 0;
            string firstErr = "";

            foreach (Dictionary<string, object> d in GetItemList(msg))
            {
                string srcId = Convert.ToString(Get(d, "srcId"));
                string rel = Convert.ToString(Get(d, "rel"));
                string p = FullOf(Get(d, "srcId"), Get(d, "rel"));
                if (p == null) { fail++; continue; }
                if (!File.Exists(p)) { okRel.Add(rel); okSrc.Add(srcId); continue; }
                try
                {
                    // 一律走回收站；不支持回收站的位置会抛异常，绝不退化成永久删除
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        p,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    okRel.Add(rel);
                    okSrc.Add(srcId);
                }
                catch (Exception ex)
                {
                    fail++;
                    if (firstErr.Length == 0) firstErr = ex.Message;
                }
            }

            // 同步内存缓存与磁盘索引
            if (okRel.Count > 0)
            {
                foreach (SourceState s in st.sources)
                {
                    HashSet<string> rels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < okRel.Count; i++) if (okSrc[i] == s.id) rels.Add(okRel[i]);
                    if (rels.Count == 0) continue;
                    List<FileItem> cur;
                    if (!fileCache.TryGetValue(s.id, out cur) || cur == null) continue;
                    int before = cur.Count;
                    List<string> doomed = new List<string>();
                    cur.RemoveAll(delegate (FileItem it)
                    {
                        if (!rels.Contains(it.rel)) return false;
                        doomed.Add(ThumbKey(it));
                        return true;
                    });
                    if (cur.Count != before)
                    {
                        string root;
                        if (srcPath.TryGetValue(s.id, out root) && Directory.Exists(root)) SaveIndex(s.id, root, cur);
                        if (doomed.Count > 0)
                        {
                            // 被删文件的缩略图缓存直接删掉（不进回收站）；同一图源里若还有同 key 的现存文件则保留
                            HashSet<string> keep = new HashSet<string>();
                            foreach (FileItem it in cur) keep.Add(ThumbKey(it));
                            PurgeThumbKeys(doomed, keep);
                            DiagLog("DeleteFiles thumbs purged=" + doomed.Count + " " + MemStat());
                        }
                    }
                }
            }

            
            List<object> okItems = new List<object>();
            for (int i = 0; i < okRel.Count; i++)
                okItems.Add(new Dictionary<string, object> { { "srcId", okSrc[i] }, { "rel", okRel[i] } });

            Reply(rid, new Dictionary<string, object>
            {
                { "okRel", okRel }, { "okSrc", okSrc }, { "okItems", okItems }, { "fail", fail }, { "firstErr", firstErr }
            });
        }

        void ExportFiles(string rid, Dictionary<string, object> msg)
        {
            string target = null;
            try
            {
                using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择导出到哪个文件夹";
                    dlg.ShowNewFolderButton = true;
                    if (dlg.ShowDialog() != DialogResult.OK)
                    {
                        Reply(rid, new Dictionary<string, object> { { "cancelled", true } });
                        return;
                    }
                    target = dlg.SelectedPath;
                }
            }
            catch (Exception ex)
            {
                Reply(rid, new Dictionary<string, object> { { "ok", 0 }, { "fail", 1 }, { "firstErr", ex.Message } });
                return;
            }

            List<Dictionary<string, object>> list = GetItemList(msg);
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int ok = 0, fail = 0;
            string firstErr = "";

            foreach (Dictionary<string, object> d in list)
            {
                string p = FullOf(Get(d, "srcId"), Get(d, "rel"));
                string name = Convert.ToString(Get(d, "name"));
                if (string.IsNullOrEmpty(name) && p != null) name = Path.GetFileName(p);
                if (p == null || name == null) { fail++; continue; }
                try
                {
                    string dest = Path.Combine(target, UniqueName(name, used));
                    File.Copy(p, dest, false);
                    ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    if (firstErr.Length == 0) firstErr = ex.Message;
                }
            }

            Reply(rid, new Dictionary<string, object>
            {
                { "ok", ok }, { "fail", fail }, { "firstErr", firstErr }, { "cancelled", false }, { "dir", target }
            });
        }

        static string UniqueName(string name, HashSet<string> used)
        {
            if (used.Add(name)) return name;
            string baseName = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            int i = 1;
            while (true)
            {
                i++;
                string cand = baseName + " (" + i + ")" + ext;
                if (used.Add(cand)) return cand;
            }
        }

        void OpenFolder(string rid, Dictionary<string, object> msg)
        {
            string path = Convert.ToString(Get(msg, "path"));
            bool ok = false;
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + path + "\"");
                    ok = true;
                }
            }
            catch { }
            Reply(rid, new Dictionary<string, object> { { "ok", ok } });
        }

        /* ---------------- 灯箱高清视口区域：只解码屏幕上显示的那一块 ---------------- */
        void ViewRegion(string rid, Dictionary<string, object> msg)
        {
            string srcId = Convert.ToString(Get(msg, "srcId"));
            string rel = Convert.ToString(Get(msg, "rel"));
            string full = FullOf(srcId, rel);
            int x = (int)Math.Round(ToDouble(Get(msg, "x")));
            int y = (int)Math.Round(ToDouble(Get(msg, "y")));
            int w = (int)Math.Round(ToDouble(Get(msg, "w")));
            int h = (int)Math.Round(ToDouble(Get(msg, "h")));
            int tw = (int)Math.Round(ToDouble(Get(msg, "tw")));
            int th = (int)Math.Round(ToDouble(Get(msg, "th")));
            if (full == null || !File.Exists(full) || w < 1 || h < 1 || tw < 1 || th < 1)
            {
                Reply(rid, new Dictionary<string, object> { { "ok", false } });
                return;
            }
            tw = Math.Max(1, Math.Min(4096, tw));
            th = Math.Max(1, Math.Min(4096, th));
            string srid = rid;
            string sfull = full;
            string srel = rel;
            string srcIdCopy = srcId;
            int sx = x, sy = y, sw = w, sh = h, stw = tw, sth = th;
            Task.Run(delegate
            {
                try
                {
                    string outPath = null;
                    lock (viewLock)
                    {
                        long tick = 0;
                        try { tick = File.GetLastWriteTimeUtc(sfull).Ticks; } catch { }
                        string hashInput = srel + "|" + sx + "|" + sy + "|" + sw + "|" + sh + "|" + stw + "|" + sth + "|" + tick;
                        string key;
                        using (SHA1 sha = SHA1.Create())
                        {
                            byte[] hb = sha.ComputeHash(Encoding.UTF8.GetBytes(hashInput));
                            StringBuilder sbk = new StringBuilder();
                            for (int i = 0; i < 10; i++) sbk.Append(hb[i].ToString("x2"));
                            key = sbk.ToString();
                        }
                        string path = Path.Combine(viewDir, key + ".jpg");
                        if (!File.Exists(path))
                        {
                            if (!BuildRegion(sfull, sx, sy, sw, sh, stw, sth, path))
                            {
                                Reply(srid, new Dictionary<string, object> { { "ok", false } });
                                return;
                            }
                        }
                        outPath = path;
                    }
                    string url = "https://view.pv/" + Path.GetFileName(outPath);
                    Reply(srid, new Dictionary<string, object>
                    {
                        { "ok", true }, { "url", url },
                        { "x", sx }, { "y", sy }, { "w", sw }, { "h", sh }
                    });
                }
                catch (Exception ex)
                {
                    Reply(srid, new Dictionary<string, object> { { "ok", false }, { "firstErr", ex.Message } });
                }
            });
        }

        static double ToDouble(object o)
        {
            if (o == null) return 0;
            try { return Convert.ToDouble(o, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        /* 用 WIC 只解码 (x,y,w,h) 这块逻辑区域并缩放到 tw×th，输出 JPEG */
        /* 主图缓存：超大图只解码一次（长边 8192 的“主图”），之后所有区域都从内存里裁，秒回 */
        BitmapSource EnsureMaster(string full, int orientation, out int lw, out int lh)
        {
            lw = 0; lh = 0;
            long tick = 0;
            try { tick = File.GetLastWriteTimeUtc(full).Ticks; } catch { }
            string key = full + "|" + tick + "|" + orientation;
            if (viewMaster != null && viewMasterKey == key)
            {
                lw = viewMaster.PixelWidth; lh = viewMaster.PixelHeight;
                return viewMaster;
            }
            int pw = 0, ph = 0;
            using (FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                BitmapDecoder dec = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                BitmapFrame fr = dec.Frames[0];
                pw = fr.PixelWidth; ph = fr.PixelHeight;
            }
            const int MAXLONG = 8192;
            BitmapSource bi;
            using (FileStream fs2 = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                BitmapImage im = new BitmapImage();
                im.BeginInit();
                im.CacheOption = BitmapCacheOption.OnLoad;
                int longSide = Math.Max(pw, ph);
                if (longSide > MAXLONG)
                {
                    double sc = (double)MAXLONG / longSide;
                    if (pw >= ph) im.DecodePixelWidth = Math.Max(1, (int)Math.Round(pw * sc));
                    else im.DecodePixelHeight = Math.Max(1, (int)Math.Round(ph * sc));
                }
                im.StreamSource = fs2;
                im.EndInit();
                im.Freeze();
                bi = im;
            }
            BitmapSource res = bi;
            System.Windows.Media.Transform tf = OrientationTransform(orientation, bi.PixelWidth, bi.PixelHeight);
            if (tf != null)
            {
                TransformedBitmap tb = new TransformedBitmap(bi, tf);
                tb.Freeze();
                res = tb;
            }
            viewMaster = res;
            viewMasterKey = key;
            lw = res.PixelWidth; lh = res.PixelHeight;
            return res;
        }

        bool BuildRegion(string full, int x, int y, int w, int h, int tw, int th, string outPath)
        {
            try
            {
                int orientation = TryGetOrientation(full);
                int mw, mh;
                BitmapSource master = EnsureMaster(full, orientation, out mw, out mh);

                int ow0, oh0;
                int lw0 = mw, lh0 = mh;
                if (TryGetImageSize(full, out ow0, out oh0) && ow0 > 0 && oh0 > 0)
                {
                    bool swap = orientation >= 5 && orientation <= 8;
                    lw0 = swap ? oh0 : ow0;
                    lh0 = swap ? ow0 : oh0;
                }

                double fx = (double)mw / Math.Max(1, lw0), fy = (double)mh / Math.Max(1, lh0);
                int mx = (int)Math.Floor(x * fx), my = (int)Math.Floor(y * fy);
                int mx2 = (int)Math.Ceiling((x + w) * fx), my2 = (int)Math.Ceiling((y + h) * fy);
                mx = Math.Max(0, Math.Min(mx, mw - 1));
                my = Math.Max(0, Math.Min(my, mh - 1));
                int cw = Math.Max(1, Math.Min(mx2 - mx, mw - mx));
                int ch = Math.Max(1, Math.Min(my2 - my, mh - my));

                CroppedBitmap crop = new CroppedBitmap(master, new System.Windows.Int32Rect(mx, my, cw, ch));
                TransformedBitmap scaled = new TransformedBitmap(crop, new System.Windows.Media.ScaleTransform((double)tw / cw, (double)th / ch));
                JpegBitmapEncoder enc = new JpegBitmapEncoder();
                enc.QualityLevel = 84;
                enc.Frames.Add(BitmapFrame.Create(scaled));
                using (FileStream fo = File.Create(outPath)) enc.Save(fo);
                return true;
            }
            catch { return false; }
        }

        /* 预先把主图解码好（点「查看原图」时调用），之后放大/拖动就快了 */
        void ViewPrepare(string rid, Dictionary<string, object> msg)
        {
            string srcId = Convert.ToString(Get(msg, "srcId"));
            string rel = Convert.ToString(Get(msg, "rel"));
            string full = FullOf(srcId, rel);
            if (full == null || !File.Exists(full))
            {
                Reply(rid, new Dictionary<string, object> { { "ok", false } });
                return;
            }
            string srid = rid;
            string sfull = full;
            Task.Run(delegate
            {
                try
                {
                    int o = TryGetOrientation(sfull);
                    lock (viewLock)
                    {
                        int lw, lh;
                        EnsureMaster(sfull, o, out lw, out lh);
                    }
                    Reply(srid, new Dictionary<string, object> { { "ok", true } });
                }
                catch (Exception ex)
                {
                    Reply(srid, new Dictionary<string, object> { { "ok", false }, { "firstErr", ex.Message } });
                }
            });
        }

        /* ---------------- 背景图持久化 ---------------- */
        void SaveBg(string rid, Dictionary<string, object> msg)
        {
            try
            {
                string data = Convert.ToString(Get(msg, "data"));
                string ext = Convert.ToString(Get(msg, "ext"));
                if (string.IsNullOrEmpty(data)) { Reply(rid, new Dictionary<string, object> { { "ok", false } }); return; }
                ext = (ext ?? "jpg").ToLowerInvariant();
                ext = System.Text.RegularExpressions.Regex.Replace(ext, "[^a-z0-9]", "");
                if (ext.Length > 5) ext = ext.Substring(0, 5);
                if (ext.Length == 0) ext = "jpg";
                byte[] bytes = Convert.FromBase64String(data);
                string name = "bg_" + DateTime.UtcNow.Ticks + "." + ext;
                try { if (!Directory.Exists(bgDir)) Directory.CreateDirectory(bgDir); } catch { }
                foreach (FileInfo f in new DirectoryInfo(bgDir).GetFiles("bg_*"))
                {
                    try { f.Delete(); } catch { }
                }
                File.WriteAllBytes(Path.Combine(bgDir, name), bytes);
                Reply(rid, new Dictionary<string, object> { { "ok", true }, { "url", "https://bg.pv/" + name + "?t=" + DateTime.UtcNow.Ticks } });
            }
            catch (Exception ex)
            {
                Reply(rid, new Dictionary<string, object> { { "ok", false }, { "firstErr", ex.Message } });
            }
        }

        void GetBg(string rid)
        {
            try
            {
                FileInfo best = null;
                if (Directory.Exists(bgDir))
                {
                    foreach (FileInfo f in new DirectoryInfo(bgDir).GetFiles("bg_*"))
                        if (best == null || f.LastWriteTimeUtc > best.LastWriteTimeUtc) best = f;
                }
                if (best == null) { Reply(rid, new Dictionary<string, object> { { "ok", false } }); return; }
                string ext = best.Extension.TrimStart('.').ToLowerInvariant();
                string mime = ext == "png" ? "image/png" : ext == "webp" ? "image/webp" : ext == "gif" ? "image/gif" : ext == "bmp" ? "image/bmp" : "image/jpeg";
                byte[] bytes = File.ReadAllBytes(best.FullName);
                Reply(rid, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", "data:" + mime + ";base64," + Convert.ToBase64String(bytes) },
                    { "name", best.Name }
                });
            }
            catch (Exception ex)
            {
                Reply(rid, new Dictionary<string, object> { { "ok", false }, { "firstErr", ex.Message } });
            }
        }

        void ClearBg(string rid)
        {
            try
            {
                if (Directory.Exists(bgDir))
                {
                    foreach (FileInfo f in new DirectoryInfo(bgDir).GetFiles("bg_*"))
                    {
                        try { f.Delete(); } catch { }
                    }
                }
            }
            catch { }
            Reply(rid, new Dictionary<string, object> { { "ok", true } });
        }

        /* 把物理像素坐标映射到逻辑方向坐标（与 ToRotateFlip 的 EXIF 映射一致） */
        static System.Windows.Media.Transform OrientationTransform(int orientation, int pw, int ph)
        {
            switch (orientation)
            {
                case 2: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(-1, 0, 0, 1, pw - 1, 0));
                case 3: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(-1, 0, 0, -1, pw - 1, ph - 1));
                case 4: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(1, 0, 0, -1, 0, ph - 1));
                case 5: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(0, 1, 1, 0, 0, 0));
                case 6: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(0, 1, -1, 0, ph - 1, 0));
                case 7: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(0, -1, -1, 0, ph - 1, pw - 1));
                case 8: return new System.Windows.Media.MatrixTransform(new System.Windows.Media.Matrix(0, -1, 1, 0, 0, pw - 1));
                default: return null;
            }
        }

        /* ---------------- 内置视频播放器：DirectShow（MPC-BE 源码编译出来的 filters） ---------------- */
        void VideoPlay(string rid, Dictionary<string, object> msg)
        {
            try
            {
                string full = FullOf(Convert.ToString(Get(msg, "srcId")), Convert.ToString(Get(msg, "rel")));
                if (full == null || !File.Exists(full)) { Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", "文件不存在" } }); return; }
                bool ok = VideoOpenFile(full);
                if (ok) Reply(rid, new Dictionary<string, object> { { "ok", true } });
                else Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", "这个格式暂时没打开成功（详见 video_last.log）" } });
            }
            catch (Exception ex) { try { DiagLog("videoPlay exc: " + ex.ToString().Replace("\r\n", " | ")); } catch { } Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", ex.Message } }); }
        }

        void VideoStop(string rid)
        {
            VideoClose(false);
            if (rid != null) Reply(rid, new Dictionary<string, object> { { "ok", true } });
        }

        /* ---------------- 视频播放栏交互（自绘分层控件见 VideoBar.cs） ---------------- */
        class VidMsgFilter : IMessageFilter
        {
            MainForm f;
            public VidMsgFilter(MainForm form) { f = form; }
            public bool PreFilterMessage(ref Message m) { try { f.OnVidMessage(ref m); } catch { } return false; }
        }

        [DllImport("user32.dll")] static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

        internal void OnVidMessage(ref Message m)
        {
            if (vidHost == null || !vidHost.Visible) return;
            if (m.Msg != 0x0201) return;                    // WM_LBUTTONDOWN
            IntPtr h = m.HWnd;
            if (h != vidHost.Handle && !IsChild(vidHost.Handle, h)) return;
            // 画面单击 = 播放/暂停；双击 = 全屏切换（不依赖窗口类是否有 CS_DBLCLKS，按两次按下的间隔自己判断）
            DateTime now = DateTime.Now;
            if ((now - vClickAt).TotalMilliseconds < 350.0)
            {
                vClickAt = DateTime.MinValue;
                if (vClickTimer != null) vClickTimer.Stop();
                VidToggleFull();
                return;
            }
            vClickAt = now;
            if (vClickTimer == null)
            {
                vClickTimer = new System.Windows.Forms.Timer();
                vClickTimer.Interval = 260;
                vClickTimer.Tick += delegate { vClickTimer.Stop(); vClickAt = DateTime.MinValue; VidTogglePlay(); };
            }
            vClickTimer.Stop();
            vClickTimer.Start();
        }

        void LayoutVidOverlay()
        {
            if (vidBar == null || vidHost == null || IsDisposed) return;
            if (!vidHost.IsHandleCreated) return;
            int hv = vidHost.Height, vw = vidHost.Width;
            if (hv < 16 || vw < 40) return;
            int bh = VideoControlBar.BarH;
            if (bh > hv) bh = hv;
            Point sp;
            try { sp = vidHost.PointToScreen(Point.Empty); } catch { return; }
            vidBar.SetBounds(sp.X, sp.Y + hv - bh, vw, bh);
            if (vidExit != null && !vidExit.IsDisposed)
            {
                int ew = vidExit.Width, eh = vidExit.Height;
                int ex = sp.X + vw - ew - 16; if (ex < sp.X + 8) ex = sp.X + 8;
                int ey = sp.Y + 14;
                vidExit.SetBounds(ex, ey, ew, eh);
            }
            PositionVolPopup();
        }

        /* 软件内音量：0~100% 是线性增益百分比，换算成播放器的 dB（IBasicAudio：-10000..0，单位 0.01 dB）。
         * MPC Audio Renderer 的 put_Volume 按 10^(lVolume/2000) 缩放采样 —— 传 -2800 其实是 -28 dB（约 4% 振幅），
         * 这就是之前“声音很小”的原因；现在 100% 直接给 0 dB（不缩放，原声满音量）。 */
        void ApplyVolume()
        {
            if (vidPlayer == null) return;
            int p = vidVolume;
            int lv;
            if (p <= 0) lv = -10000;
            else if (p >= 100) lv = 0;
            else lv = (int)Math.Round(2000.0 * Math.Log10(p / 100.0));
            try { vidPlayer.SetVolume(lv); } catch { }
        }

        void PositionVolPopup()
        {
            if (vidVol == null || vidVol.IsDisposed || vidBar == null || vidBar.IsDisposed) return;
            try
            {
                Rectangle rr = vidBar.VolButtonRect;
                Point pt = vidBar.PointToScreen(new Point(rr.X + rr.Width / 2, rr.Y));
                int px = pt.X - vidVol.Width / 2;
                Rectangle br = vidBar.RectangleToScreen(vidBar.ClientRectangle);
                if (px + vidVol.Width > br.Right - 8) px = br.Right - 8 - vidVol.Width;
                if (px < br.Left + 8) px = br.Left + 8;
                int py = pt.Y - vidVol.Height - 10;
                Screen sc = Screen.FromHandle(vidBar.Handle);
                if (py < sc.WorkingArea.Top) py = sc.WorkingArea.Top;
                vidVol.Location = new Point(px, py);
            }
            catch { }
        }

        void ToggleVolPopup()
        {
            if (vidHost == null || !vidHost.Visible || vidBar == null) return;
            if (vidVol != null && !vidVol.IsDisposed && vidVol.Visible) { HideVolPopup(); return; }
            try
            {
                if (vidVol == null || vidVol.IsDisposed)
                {
                    vidVol = new VideoVolumePopup();
                    vidVol.VolumeChanged += delegate(int v)
                    {
                        vidVolume = v;
                        if (vidBar != null && !vidBar.IsDisposed) vidBar.VolumePercent = v;
                        ApplyVolume();
                    };
                }
                vidVol.VolumePercent = vidVolume;
                PositionVolPopup();
                vidVol.Show(this);
                vidVol.BringToFront();
                vidBar.VolumePanelOpen = true;
                vLastMouseMove = DateTime.Now;
            }
            catch { }
        }

        void HideVolPopup()
        {
            if (vidVol != null && !vidVol.IsDisposed && vidVol.Visible) { try { vidVol.Hide(); } catch { } }
            if (vidBar != null && !vidBar.IsDisposed) vidBar.VolumePanelOpen = false;
        }

        void BuildVideoUi()
        {
            vidHost = new Panel();
            vidHost.BackColor = Color.Black;
            vidHost.Dock = DockStyle.Fill;
            vidHost.SizeChanged += delegate
            {
                try { if (vidPlayer != null) vidPlayer.Resize(vidHost.ClientSize.Width, vidHost.ClientSize.Height); } catch { }
                LayoutVidOverlay();
            };

            vidBar = new VideoControlBar();
            vidBar.PrevClicked += delegate { VideoNav(-1); };
            vidBar.PlayPauseClicked += delegate { VidTogglePlay(); };
            vidBar.NextClicked += delegate { VideoNav(1); };
            vidBar.SubClicked += delegate { ShowSubMenu(); };
            vidBar.FullClicked += delegate { VidToggleFull(); };
            vidBar.VolumeClicked += delegate { ToggleVolPopup(); };
            vidBar.SeekRequested += delegate(long t) { if (vidPlayer != null) { try { vidPlayer.Seek(t); } catch { } } };

            vidExit = new VideoExitButton();
            vidExit.ExitClicked += delegate { try { Activate(); } catch { } VideoClose(true); };

            Controls.Add(vidHost);
            vidHost.Visible = false;
            this.Resize += delegate { LayoutVidOverlay(); };
            this.Move += delegate { LayoutVidOverlay(); };

            if (vidMsgFilter == null) { vidMsgFilter = new VidMsgFilter(this); Application.AddMessageFilter(vidMsgFilter); }

            KeyPreview = true;
            KeyDown += delegate(object s2, KeyEventArgs e2)
            {
                if (vidHost == null || !vidHost.Visible) return;
                if (e2.KeyCode == Keys.Escape)
                {
                    e2.Handled = true; e2.SuppressKeyPress = true;
                    if (vFull) VidToggleFull(); else VideoClose(true);
                }
                else if (e2.KeyCode == Keys.Space) { e2.Handled = true; e2.SuppressKeyPress = true; VidTogglePlay(); }
                else if (e2.KeyCode == Keys.F) { e2.Handled = true; e2.SuppressKeyPress = true; VidToggleFull(); }
                else if (e2.KeyCode == Keys.Left) { e2.Handled = true; e2.SuppressKeyPress = true; VidSkip(e2.Shift ? -30000 : -5000); }
                else if (e2.KeyCode == Keys.Right) { e2.Handled = true; e2.SuppressKeyPress = true; VidSkip(e2.Shift ? 30000 : 5000); }
            };
        }

        void VideoNav(int dir)
        {
            if (vidPlayer == null || vidHost == null || !vidHost.Visible) return;
            try { Send(new Dictionary<string, object> { { "ev", "videoNav" }, { "dir", dir } }); } catch { }
        }

        void VidSkip(long deltaMs)
        {
            if (vidPlayer == null || vidBar == null) return;
            long d = vidPlayer.Duration(); if (d <= 0) return;
            long p = vidPlayer.Position() + deltaMs * 10000;
            if (p < 0) p = 0;
            if (p > d) p = d;
            try { vidPlayer.Seek(p); } catch { }
            vidBar.PreviewSeek(p);
        }

        string SubBarText()
        {
            if (vidPlayer == null) return "";
            bool any = false;
            for (int i = 0; i < vidPlayer.SubTracks.Count; i++) if (vidPlayer.SubTracks[i].Text) { any = true; break; }
            if (!any) return "无字幕";
            int ci = vidPlayer.CurrentSub;
            if (ci < 0 || ci >= vidPlayer.SubTracks.Count) return "字幕";
            MpcGraphPlayer.SubTrack t = vidPlayer.SubTracks[ci];
            string nm = (t.Name ?? "").Trim();
            if (nm.Length == 0) nm = ((t.Lang ?? "") + " " + (t.Kind ?? "")).Trim();
            if (nm.Length == 0) nm = "字幕";
            if (nm.Length > 22) nm = nm.Substring(0, 21) + "…";
            return nm;
        }

        void RefreshSubBar()
        {
            if (vidBar == null || vidPlayer == null) return;
            bool any = false;
            for (int i = 0; i < vidPlayer.SubTracks.Count; i++) if (vidPlayer.SubTracks[i].Text) { any = true; break; }
            vidBar.SubtitleEnabled = any;
            vidBar.SubtitleText = SubBarText();
        }

        bool VideoOpenFile(string full)
        {
            if (vidHost == null) BuildVideoUi();
            if (subOverlay != null) { try { subOverlay.Dispose(); } catch { } subOverlay = null; }
            if (vidPlayer != null) { try { vidPlayer.Dispose(); } catch { } vidPlayer = null; }
            if (vidTimer != null) vidTimer.Stop();
            if (vidHoverTimer != null) vidHoverTimer.Stop();
            HideVolPopup();
            // 先把键盘焦点从 WebView2 收回主窗体，再隐藏网页：
            // 若直接隐藏当前持有焦点的窗口，Windows 会把前台激活权交给 z 序里的下一个窗口（常是别的程序），
            // 表现为点开视频后窗口突然失焦、被其他窗口盖住。把焦点先落到仍然可见的主窗体上，隐藏网页就不会触发前台切换。
            try { this.Activate(); this.Focus(); } catch { }
            web.Visible = false;
            vidHost.Visible = true;
            vidHost.BringToFront();
            this.PerformLayout();
            try { vidHost.PerformLayout(); } catch { }
            LayoutVidOverlay();
            try { vidBar.Show(this); vidBar.BringToFront(); } catch { }
            try { if (vidExit != null && !vFull) { vidExit.Show(this); vidExit.BringToFront(); } } catch { }
            vBarShown = true;
            vPaused = false; vEnded = false;
            vidBar.DurationTicks = 0;
            vidBar.CancelPendingSeek();
            vidBar.PositionTicks = 0;
            vidBar.PauseGlyph = true;
            vidBar.FullscreenOn = vFull;
            vidBar.VolumePercent = vidVolume;
            vidBar.SubtitleEnabled = false;
            vidBar.SubtitleText = "";
            try { PicVaultSub.SubDiag.Sink = DiagLog; } catch { }
            vidPlayer = new MpcGraphPlayer();
            bool ok = vidPlayer.Open(full, vidHost.Handle, Math.Max(64, vidHost.ClientSize.Width), Math.Max(48, vidHost.ClientSize.Height));
            // 播放器建图/开窗过程中若前台曾被别处抢走，这里再要回来一次（焦点仍在我们窗口时这一步无副作用）
            try { if (!IsDisposed && GetForegroundWindow() != Handle) { this.Activate(); this.Focus(); } } catch { }
            try { File.WriteAllText(Path.Combine(dataDir, "video_last.log"), "ok=" + ok + " file=" + full + "\r\n" + vidPlayer.Log); } catch { }
            DiagLog("vopen_trace after_open ok=" + ok + " " + MemStat());
            if (!ok) { try { vidPlayer.Dispose(); } catch { } vidPlayer = null; VideoClose(false); return false; }
            ApplyVolume();
            DiagLog("vopen_trace after_volume vol=" + vidVolume + "% " + MemStat());
            try { subOverlay = new PicVaultSub.SubtitleOverlay(this.Handle); } catch { subOverlay = null; }
            DiagLog("vopen_trace after_overlay " + MemStat());
            RefreshSubBar();
            if (vidTimer == null) { vidTimer = new System.Windows.Forms.Timer(); vidTimer.Interval = 200; vidTimer.Tick += delegate { VidTick(); }; }
            if (vidHoverTimer == null) { vidHoverTimer = new System.Windows.Forms.Timer(); vidHoverTimer.Interval = 120; vidHoverTimer.Tick += delegate { VidHoverTick(); }; }
            vLastCursorPos = Cursor.Position;
            vLastMouseMove = DateTime.Now;
            vidTimer.Start();
            vidHoverTimer.Start();
            return true;
        }

        static int vtrace = 0;
        void VidTick()
        {
            if (vidPlayer == null || vidBar == null) return;
            vtrace++; if (vtrace <= 6 || (vtrace & 31) == 1) DiagLog("vtick n=" + vtrace + " " + MemStat());
            long d = vidPlayer.Duration(), p = vidPlayer.Position();
            if (!vEnded && vidPlayer.TakeCompleted()) { vEnded = true; vPaused = true; vidBar.PauseGlyph = false; }
            vidBar.DurationTicks = d;
            if (d > 0 && p > d) p = d;
            vidBar.PositionTicks = p;
            try
            {
                if (vidHost != null && vidHost.Visible && subOverlay != null)
                {
                    if (subOverlay.SyncTo(vidHost.Handle)) { var act = vidPlayer.Subs.ActiveAt(p); subOverlay.Render(act); }
                }
            }
            catch { }
        }

        void ShowSubMenu()
        {
            if (vidPlayer == null || vidBar == null) return;
            if (vSubMenu != null) { try { vSubMenu.Dispose(); } catch { } vSubMenu = null; }
            ContextMenuStrip m = new ContextMenuStrip();
            m.ShowImageMargin = false;
            m.Font = new Font("Microsoft YaHei UI", 9.5f);
            m.BackColor = Color.FromArgb(26, 29, 40);
            m.ForeColor = Color.FromArgb(236, 238, 246);
            m.Renderer = new ToolStripProfessionalRenderer(new VidMenuColors());
            m.Padding = new Padding(0, 4, 0, 4);
            Color ink = Color.FromArgb(236, 238, 246);
            ToolStripMenuItem itOff = new ToolStripMenuItem("关闭字幕");
            itOff.ForeColor = ink;
            itOff.Checked = vidPlayer.CurrentSub < 0;
            itOff.Click += delegate { ApplySubtitle(-1); };
            m.Items.Add(itOff);
            bool any = false;
            for (int i = 0; i < vidPlayer.SubTracks.Count; i++) if (vidPlayer.SubTracks[i].Text) { any = true; break; }
            if (!any)
            {
                ToolStripMenuItem none = new ToolStripMenuItem("（无内嵌字幕）");
                none.Enabled = false;
                m.Items.Add(none);
            }
            for (int i = 0; i < vidPlayer.SubTracks.Count; i++)
            {
                int idx = i;
                ToolStripMenuItem it = new ToolStripMenuItem(vidPlayer.SubLabel(i));
                it.ForeColor = ink;
                it.Enabled = vidPlayer.SubTracks[i].Text;
                it.Checked = vidPlayer.CurrentSub == idx;
                it.Click += delegate { ApplySubtitle(idx); };
                m.Items.Add(it);
            }
            vSubMenu = m;
            try
            {
                Rectangle rr = vidBar.SubButtonRect;
                Point sp = vidBar.PointToScreen(new Point(rr.X + rr.Width / 2, rr.Y));
                m.Show(new Point(sp.X - m.PreferredSize.Width / 2, sp.Y - m.PreferredSize.Height - 8));
            }
            catch { }
        }

        void ApplySubtitle(int idx)
        {
            if (vidPlayer == null) return;
            try { vidPlayer.SelectSubtitle(idx); } catch { }
            try { if (subOverlay != null) subOverlay.Hide(); } catch { }
            vPaused = false; vEnded = false;
            if (vidBar != null) vidBar.PauseGlyph = true;
            RefreshSubBar();
        }

        static string FmtTime(long ms)
        {
            if (ms < 0) ms = 0;
            long s = ms / 1000;
            long hh = s / 3600, mm = (s % 3600) / 60, ss = s % 60;
            return (hh > 0 ? hh.ToString("00") + ":" : "") + mm.ToString("00") + ":" + ss.ToString("00");
        }

        void VidTogglePlay()
        {
            if (vidPlayer == null || vidBar == null) return;
            if (vEnded)
            {
                vEnded = false; vPaused = false;
                try { vidPlayer.Seek(0); } catch { }
                vidPlayer.Play();
                vidBar.PauseGlyph = true;
                return;
            }
            if (vPaused) { vidPlayer.Play(); vPaused = false; vidBar.PauseGlyph = true; }
            else { vidPlayer.Pause(); vPaused = true; vidBar.PauseGlyph = false; }
        }

        void VidToggleFull()
        {
            if (!vFull)
            {
                vPrevBorderStyle = FormBorderStyle; vPrevWindowState = WindowState; vPrevBounds = Bounds;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                WindowState = FormWindowState.Maximized;
                vFull = true;
            }
            else
            {
                FormBorderStyle = vPrevBorderStyle;
                WindowState = vPrevWindowState;
                Bounds = vPrevBounds;
                vFull = false;
            }
            if (vidBar != null) vidBar.FullscreenOn = vFull;
            LayoutVidOverlay();
            SyncVidExit(vidBar != null && vidBar.Visible);
        }

        void ShowVidBar(bool show)
        {
            if (vidBar == null || vidBar.IsDisposed) return;
            if (vidBar.Visible == show) return;
            if (!show) HideVolPopup();
            try
            {
                if (show) { if (vidHost != null && vidHost.Visible) { LayoutVidOverlay(); vidBar.Show(this); vidBar.BringToFront(); if (vidVol != null && vidVol.Visible) { PositionVolPopup(); vidVol.BringToFront(); vidBar.BringToFront(); } } }
                else vidBar.Hide();
            }
            catch { }
            SyncVidExit(show);
            vBarShown = show;
        }

        // 「退出播放」按钮与播放栏同步显隐；全屏模式不显示
        void SyncVidExit(bool show)
        {
            if (vidExit == null || vidExit.IsDisposed) return;
            try
            {
                bool on = show && !vFull && vidHost != null && vidHost.Visible;
                if (on) { LayoutVidOverlay(); if (!vidExit.Visible) vidExit.Show(this); vidExit.BringToFront(); }
                else if (vidExit.Visible) vidExit.Hide();
            }
            catch { }
        }

        void VidHoverTick()
        {
            if (vidHost == null || !vidHost.Visible || vidBar == null) return;
            Point cp = Cursor.Position;
            if (cp != vLastCursorPos)
            {
                vLastCursorPos = cp;
                vLastMouseMove = DateTime.Now;
                ShowVidBar(true);
            }
            Rectangle br = vidBar.RectangleToScreen(vidBar.ClientRectangle);
            Rectangle er = (vidExit != null && vidExit.Visible) ? vidExit.RectangleToScreen(vidExit.ClientRectangle) : Rectangle.Empty;
            Rectangle vr = (vidVol != null && !vidVol.IsDisposed && vidVol.Visible) ? vidVol.RectangleToScreen(vidVol.ClientRectangle) : Rectangle.Empty;
            if (br.Contains(cp) || er.Contains(cp) || vr.Contains(cp))
            {
                vLastMouseMove = DateTime.Now;
                if (!vidBar.Visible) ShowVidBar(true);
                return;
            }
            if (vidBar.IsDragging || (vidVol != null && !vidVol.IsDisposed && vidVol.IsDragging)) return;
            if ((DateTime.Now - vLastMouseMove).TotalSeconds > 2.2 && vidBar.Visible) ShowVidBar(false);
        }

        void VideoClose(bool notify)
        {
            if (vidTimer != null) vidTimer.Stop();
            if (vidHoverTimer != null) vidHoverTimer.Stop();
            if (vClickTimer != null) vClickTimer.Stop();
            if (vidPlayer != null) { try { vidPlayer.Dispose(); } catch { } vidPlayer = null; }
            if (subOverlay != null) { try { subOverlay.Dispose(); } catch { } subOverlay = null; }
            if (vFull) VidToggleFull();
            if (vidHost != null) vidHost.Visible = false;
            if (vidBar != null) { try { vidBar.Hide(); } catch { } }
            if (vidExit != null) { try { vidExit.Hide(); } catch { } }
            HideVolPopup();
            web.Visible = true;
            vPaused = false; vEnded = false;
            if (notify) { try { Send(new Dictionary<string, object> { { "ev", "videoClosed" } }); } catch { } }
            // 退回图库后把前台焦点还给主窗口与网页（否则点「退出播放」后应用会失焦）
            try
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                SetForegroundWindow(Handle);
                web.Focus();
            }
            catch { }
        }

        /* ---------------- 视频缩略图磁盘缓存：cache\vthumbs\<md5>.jpg + .json ---------------- */
        string VThumbBase(string srcId, string rel)
        {
            string dir = Path.Combine(cacheDir, "vthumbs");
            try { Directory.CreateDirectory(dir); } catch { }
            byte[] h;
            using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
                h = md5.ComputeHash(Encoding.UTF8.GetBytes(srcId + "|" + rel));
            StringBuilder sb = new StringBuilder();
            foreach (byte b in h) sb.Append(b.ToString("x2"));
            return Path.Combine(dir, sb.ToString());
        }

        void VThumbGet(string rid, Dictionary<string, object> msg)
        {
            try
            {
                string srcId = Convert.ToString(Get(msg, "srcId")), rel = Convert.ToString(Get(msg, "rel"));
                string bas = VThumbBase(srcId, rel);
                string jpg = bas + ".jpg", meta = bas + ".json";
                if (!File.Exists(jpg)) { Reply(rid, new Dictionary<string, object> { { "ok", false } }); return; }
                string thumb = "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(jpg));
                Dictionary<string, object> d = new Dictionary<string, object> { { "ok", true }, { "thumb", thumb } };
                try
                {
                    Dictionary<string, object> mj = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(meta, Encoding.UTF8));
                    if (mj != null) { foreach (string k in new string[] { "dur", "w", "h", "ratio" }) { object v; if (mj.TryGetValue(k, out v) && v != null) d[k] = v; } }
                }
                catch { }
                Reply(rid, d);
            }
            catch (Exception ex) { Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", ex.Message } }); }
        }

        void VThumbSave(string rid, Dictionary<string, object> msg)
        {
            try
            {
                string srcId = Convert.ToString(Get(msg, "srcId")), rel = Convert.ToString(Get(msg, "rel"));
                string thumb = Convert.ToString(Get(msg, "thumb"));
                int p = thumb == null ? -1 : thumb.IndexOf(',');
                if (p < 0) { Reply(rid, new Dictionary<string, object> { { "ok", false } }); return; }
                byte[] bytes = Convert.FromBase64String(thumb.Substring(p + 1));
                string bas = VThumbBase(srcId, rel);
                File.WriteAllBytes(bas + ".jpg", bytes);
                Dictionary<string, object> meta = new Dictionary<string, object>();
                meta["dur"] = Get(msg, "dur"); meta["w"] = Get(msg, "w"); meta["h"] = Get(msg, "h"); meta["ratio"] = Get(msg, "ratio");
                File.WriteAllText(bas + ".json", ser.Serialize(meta), Encoding.UTF8);
                Reply(rid, new Dictionary<string, object> { { "ok", true } });
            }
            catch (Exception ex) { Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", ex.Message } }); }
        }

        /* 视频缩略图「先探测再抓帧」：
         * 1) vthumbProbe：只让 splitter 读容器头（宽高 + 时长），不解码、不建渲染器、不占 GPU，毫秒~百毫秒级；
         *    前端拿到宽高比后立刻按真实比例放占位卡。
         * 2) vthumbGen：缓存未命中时，在主进程内用 MPC-BE 的 DirectShow 组件（EVR 硬解，回退老的软解 VR）抓一帧。
         *    不再起 --vthumb 子进程（省掉每次进程启动 + DLL 重载的开销），所有抓帧在主进程内串行（单 worker）。 */
        static readonly object vprobeGate = new object();
        void VThumbProbe(string rid, Dictionary<string, object> msg)
        {
            try
            {
                string srcId = Convert.ToString(Get(msg, "srcId")), rel = Convert.ToString(Get(msg, "rel"));
                string bas = VThumbBase(srcId, rel);
                string jpg = bas + ".jpg", meta = bas + ".json";
                if (File.Exists(jpg)) { VThumbGet(rid, msg); return; }
                string full = FullOf(srcId, rel);
                if (full == null || !File.Exists(full)) { Reply(rid, new Dictionary<string, object> { { "ok", false } }); return; }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Dictionary<string, object> res = new Dictionary<string, object> { { "ok", false } };
                    try
                    {
                        int w = 0, h = 0; double dur = 0;
                        bool ok;
                        lock (vprobeGate) { ok = MpcGraphPlayer.Probe(full, out w, out h, out dur); }
                        if (ok)
                        {
                            res["ok"] = true;
                            if (dur > 0) res["dur"] = dur;
                            if (w > 0 && h > 0) { res["w"] = w; res["h"] = h; res["ratio"] = (double)h / w; }
                            try { if (MpcGraphPlayer.LastProbeRatio > 0) res["ratio"] = MpcGraphPlayer.LastProbeRatio; } catch { }
                        }
                        res["dbg"] = MpcGraphPlayer.LastProbeLog;
                    }
                    catch { }
                    Reply(rid, res);
                });
            }
            catch (Exception ex) { Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", ex.Message } }); }
        }
        // 主进程内抓帧：同一时刻只允许一个工作项真正建图/抓帧（MpcVideoThumb.Generate 内部还有 gate 锁 + 专用 STA 线程）
        static readonly System.Threading.Semaphore vthumbSem = new System.Threading.Semaphore(1, 1);
        void VThumbGen(string rid, Dictionary<string, object> msg)
        {
            try
            {
                string srcId = Convert.ToString(Get(msg, "srcId")), rel = Convert.ToString(Get(msg, "rel"));
                string bas = VThumbBase(srcId, rel);
                string jpg = bas + ".jpg", meta = bas + ".json";
                if (File.Exists(jpg)) { VThumbGet(rid, msg); return; }
                string full = FullOf(srcId, rel);
                if (full == null || !File.Exists(full)) { Reply(rid, new Dictionary<string, object> { { "ok", false } }); return; }
                DiagLog("vthumbGen start " + rel);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    bool ok = false; string err = "";
                    try
                    {
                        vthumbSem.WaitOne();
                        try
                        {
                            if (!File.Exists(jpg))
                            {
                                // 在主进程内抓帧（不另起子进程）；一次只抓一个视频
                                ok = MpcVideoThumb.Generate(full, jpg, meta);
                                if (!ok) err = "gen_fail";
                            }
                            else ok = true;
                        }
                        finally { vthumbSem.Release(); }
                    }
                    catch (Exception ex) { err = ex.Message; }
                    // 主进程内抓帧后立刻做一次压缩 GC + 终结器，把 DirectShow/EVR 的 RCW 与托管堆尽快还给系统
                    try
                    {
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                        GC.WaitForPendingFinalizers();
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                        GC.WaitForPendingFinalizers();
                    }
                    catch { }
                    try
                    {
                        // 调试用：设置 PV_VTHUMB_LOG 环境变量时，把本次抓帧的管线日志追加到该文件
                        string lp = Environment.GetEnvironmentVariable("PV_VTHUMB_LOG");
                        if (!string.IsNullOrEmpty(lp))
                            File.AppendAllText(lp, DateTime.Now.ToString("HH:mm:ss") + " ok=" + ok + " " + MpcVideoThumb.LastLog + "\r\n");
                    }
                    catch { }
                    DiagLog("vthumbGen done ok=" + ok + " " + rel + " " + err);
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            try
                            {
                                if (ok && File.Exists(jpg)) VThumbGet(rid, msg);
                                else Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", err } });
                            }
                            catch { }
                        }));
                    }
                    catch { }
                });
            }
            catch (Exception ex) { Reply(rid, new Dictionary<string, object> { { "ok", false }, { "err", ex.Message } }); }
        }
        void SaveUi(Dictionary<string, object> msg)
        {            object ui = Get(msg, "ui");
            Dictionary<string, object> d = ui as Dictionary<string, object>;
            if (d != null) st.ui = d;
            SaveState();
        }

        void SendCacheInfo(string rid)
        {
            long total = 0;
            int count = 0;
            int vcount = 0;
            try
            {
                foreach (FileInfo f in new DirectoryInfo(thumbDir).GetFiles("*.jpg"))
                {
                    total += f.Length; count++;
                }
            }
            catch { }
            // 视频缩略图：cache\vthumbs\<md5>.jpg + 同名 .json（时长/分辨率/宽高比等元数据）
            try
            {
                string vd = Path.Combine(cacheDir, "vthumbs");
                if (Directory.Exists(vd))
                {
                    foreach (FileInfo f in new DirectoryInfo(vd).GetFiles("*"))
                    {
                        bool jpg = f.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
                        bool jsn = f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                        if (!jpg && !jsn) continue;
                        total += f.Length;
                        if (jpg) vcount++;
                    }
                }
            }
            catch { }
            Send(new Dictionary<string, object>
            {
                { "ev", "cacheInfo" }, { "rid", rid }, { "bytes", total }, { "count", count }, { "vcount", vcount },
                { "dir", thumbDir }, { "dataDir", dataDir }
            });
        }

        void ClearCache(string rid)
        {
            int n = 0, nv = 0;
            try
            {
                foreach (FileInfo f in new DirectoryInfo(thumbDir).GetFiles("*.jpg"))
                {
                    try { f.Delete(); n++; } catch { }
                }
            }
            catch { }
            // 视频缩略图一并清理（图片 + 同名元数据 json）
            try
            {
                string vd = Path.Combine(cacheDir, "vthumbs");
                if (Directory.Exists(vd))
                {
                    foreach (FileInfo f in new DirectoryInfo(vd).GetFiles("*"))
                    {
                        bool jpg = f.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
                        bool jsn = f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                        if (!jpg && !jsn) continue;
                        try { f.Delete(); if (jpg) nv++; } catch { }
                    }
                }
            }
            catch { }
            Send(new Dictionary<string, object> { { "ev", "cacheCleared" }, { "rid", rid }, { "count", n }, { "vcount", nv } });
            SendCacheInfo(null);
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);

        [STAThread]
        static void Main(string[] args)
        {
            // 子进程模式：宿主抓帧工作进程（独立进程隔离内存与崩溃），抓完一帧即退
            if (args != null && args.Length >= 4 && args[0] == "--vthumb")
            {
                bool vok = false;
                try
                {
                    MpcGraphPlayer.FiltersDir = Path.Combine(Application.StartupPath, "mpcbe-filters");
                    vok = MpcVideoThumb.Generate(args[1], args[2], args[3]);
                }
                catch { vok = false; }
                try
                {
                    // 调试用：设置 PV_VTHUMB_LOG 环境变量时，把本次抓帧的管线日志追加到该文件
                    string lp = Environment.GetEnvironmentVariable("PV_VTHUMB_LOG");
                    if (!string.IsNullOrEmpty(lp))
                    {
                        double up = -1;
                        try { up = (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds; } catch { }
                        File.AppendAllText(lp, DateTime.Now.ToString("HH:mm:ss") + " ok=" + vok + " sinceStart=" + (int)up + "ms " + MpcVideoThumb.LastLog + "\r\n");
                    }
                }
                catch { }
                Environment.Exit(vok ? 0 : 1);
                return;
            }
            bool created;
            using (Mutex mutex = new Mutex(true, "Local\\PicVault_SingleInstance_v1", out created))
            {
                if (!created)
                {
                    // 已经有一个 PicVault 在跑：同一 WebView2 用户数据目录不能被两个进程同时初始化
                    // （第二个实例会报 0x8007139F），直接把已有窗口激活到前台。
                    try
                    {
                        foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName("PicVault"))
                        {
                            try
                            {
                                IntPtr h = p.MainWindowHandle;
                                if (h != IntPtr.Zero)
                                {
                                    if (IsIconic(h)) ShowWindow(h, 9);
                                    SetForegroundWindow(h);
                                    break;
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s2, System.Threading.ThreadExceptionEventArgs e2)
                {
                    try
                    {
                        string dd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault");
                        Directory.CreateDirectory(dd);
                        File.AppendAllText(Path.Combine(dd, "crash.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ThreadException: " + e2.Exception + "\r\n");
                    }
                    catch { }
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s2, UnhandledExceptionEventArgs e2)
                {
                    try
                    {
                        string dd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault");
                        Directory.CreateDirectory(dd);
                        File.AppendAllText(Path.Combine(dd, "crash.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " Unhandled: " + e2.ExceptionObject + "\r\n");
                    }
                    catch { }
                };
                Application.Run(new MainForm());
            }
        }
    }
}
