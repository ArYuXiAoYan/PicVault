using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

    public class MainForm : Form
    {
        static readonly string[] Exts = { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp", ".svg" };
        static readonly string[] GdiExts = { ".jpg", ".jpeg", ".png", ".gif", ".bmp" };

        WebView2 web;
        CoreWebView2 core;

        string installDir;
        string dataDir;
        string cacheDir;
        string thumbDir;
        string webRoot;
        string stateFile;

        AppState st = new AppState();
        Dictionary<string, string> hostOf = new Dictionary<string, string>();   // srcId -> virtual host
        Dictionary<string, string> srcPath = new Dictionary<string, string>();  // srcId -> folder
        Dictionary<string, List<FileItem>> fileCache = new Dictionary<string, List<FileItem>>();

        JavaScriptSerializer ser = new JavaScriptSerializer();
        int thumbBusy = 0;
        volatile bool cancelScan = false;
        bool booted = false;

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
        }

        /* ---------------- 启动 ---------------- */
        void InitPaths()
        {
            installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PicVault");
            cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PicVault", "cache");
            thumbDir = Path.Combine(cacheDir, "thumbs");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(thumbDir);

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
                string host = "src" + i + ".pv";
                hostOf[s.id] = host;
                srcPath[s.id] = s.path;
                try
                {
                    core.SetVirtualHostNameToFolderMapping(host, s.path, CoreWebView2HostResourceAccessKind.Allow);
                }
                catch { }
            }
        }

        async void OnLoaded(object sender, EventArgs e)
        {
            InitPaths();
            LoadState();
            try
            {
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(
                    null, Path.Combine(dataDir, "webview"));
                await web.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    "WebView2 初始化失败：\n" + ex.Message + "\n\n请确认系统已安装 Microsoft Edge WebView2 Runtime。",
                    "PicVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            core = web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            try { core.SetVirtualHostNameToFolderMapping("app.pv", webRoot, CoreWebView2HostResourceAccessKind.Allow); }
            catch { }
            try { core.SetVirtualHostNameToFolderMapping("cache.pv", thumbDir, CoreWebView2HostResourceAccessKind.Allow); }
            catch { }

            RemapSources();
            core.WebMessageReceived += OnMessage;
            core.Navigate("https://app.pv/index.html");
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
                case "scan": Scan(Convert.ToString(Get(msg, "srcId"))); break;
                case "removeSource": RemoveSource(Convert.ToString(Get(msg, "srcId"))); break;
                case "reveal": Reveal(msg); break;
                case "saveUi": SaveUi(msg); break;
                case "cacheInfo": SendCacheInfo(rid); break;
                case "clearCache": ClearCache(rid); break;
                case "thumb": SendSingleThumb(msg); break;
                case "cancelScan": cancelScan = true; break;
            }
        }

        object Get(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) ? v : null;
        }

        void Send(object payload)
        {
            if (core == null) return;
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

            SourceState exist = st.sources.FirstOrDefault(delegate (SourceState x)
            {
                return string.Equals(x.path.TrimEnd('\\'), picked.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            });
            if (exist != null)
            {
                Send(new Dictionary<string, object> { { "ev", "toast" }, { "text", "这个文件夹已经在图源里了" }, { "rid", rid } });
                return;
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
            hostOf.Remove(srcId);
            srcPath.Remove(srcId);
            fileCache.Remove(srcId);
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

        void Scan(string srcId)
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
            Task.Run(delegate { DoScan(sip, sRoot); });
        }

        void DoScan(string srcId, string root)
        {
            cancelScan = false;
            SendIndex[srcId] = 0;
            // 通知前端：这次扫描会从头开始，请清空该源已有条目（防止重复累积）
            Send(new Dictionary<string, object> { { "ev", "scanBegin" }, { "srcId", srcId } });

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
                    if (all.Count % 400 == 0) Flush(srcId, all, false);
                }
            }
            catch (Exception ex) { err = ex.Message; }

            fileCache[srcId] = all;
            Flush(srcId, all, true);
            if (err != null) Send(new Dictionary<string, object> { { "ev", "scanError" }, { "srcId", srcId }, { "message", err } });
            // 缩略图改为按需生成（前端请求哪张生成哪张），不再全量预生成
        }

        long ToUnix(DateTime utc)
        {
            return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        void Flush(string srcId, List<FileItem> all, bool done)
        {
            // 分批发送，避免一次几 MB 的消息
            int sent = SendIndex.ContainsKey(srcId) ? SendIndex[srcId] : 0;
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
            string s = f.rel + "|" + f.size + "|" + f.mtime;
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

        void BuildThumbs(string srcId, List<FileItem> all)
        {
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

        void MakeOne(string srcId, string root, FileItem f)
        {
            string key = ThumbKey(f);
            string outPath = Path.Combine(thumbDir, key + ".jpg");
            string full = Path.Combine(root, f.rel.Replace('/', '\\'));
            int w = 0, h = 0;

            if (File.Exists(outPath))
            {
                // 命中缓存：尺寸要取原图的，不能拿缩略图尺寸冒充
                if (!TryGetImageSize(full, out w, out h))
                {
                    try
                    {
                        using (Image t = Image.FromFile(outPath)) { w = t.Width; h = t.Height; }
                    }
                    catch { w = 0; h = 0; }
                }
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
            else
            {
                try
                {
                    using (Image img = Image.FromFile(full))
                    {
                        int ow = img.Width, oh = img.Height;
                        double sc = Math.Min(1.0, 560.0 / Math.Max(ow, oh));
                        int tw = Math.Max(1, (int)Math.Round(ow * sc));
                        int th = Math.Max(1, (int)Math.Round(oh * sc));
                        using (Bitmap bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                        {
                            using (Graphics g = Graphics.FromImage(bmp))
                            {
                                g.Clear(Color.White);
                                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                                g.DrawImage(img, 0, 0, tw, th);
                            }
                            SaveJpeg(bmp, outPath);
                        }
                        w = ow; h = oh;
                    }
                }
                catch
                {
                    Send(new Dictionary<string, object>
                    {
                        { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel }, { "url", null }, { "w", 0 }, { "h", 0 }
                    });
                    return;
                }
            }

            Send(new Dictionary<string, object>
            {
                { "ev", "thumb" }, { "srcId", srcId }, { "rel", f.rel },
                { "url", "https://cache.pv/" + key + ".jpg?t=" + f.mtime },
                { "w", w }, { "h", h }
            });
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

        void SaveUi(Dictionary<string, object> msg)
        {
            object ui = Get(msg, "ui");
            Dictionary<string, object> d = ui as Dictionary<string, object>;
            if (d != null) st.ui = d;
            SaveState();
        }

        void SendCacheInfo(string rid)
        {
            long total = 0;
            int count = 0;
            try
            {
                foreach (FileInfo f in new DirectoryInfo(thumbDir).GetFiles("*.jpg"))
                {
                    total += f.Length; count++;
                }
            }
            catch { }
            Send(new Dictionary<string, object>
            {
                { "ev", "cacheInfo" }, { "rid", rid }, { "bytes", total }, { "count", count },
                { "dir", thumbDir }, { "dataDir", dataDir }
            });
        }

        void ClearCache(string rid)
        {
            int n = 0;
            try
            {
                foreach (FileInfo f in new DirectoryInfo(thumbDir).GetFiles("*.jpg"))
                {
                    try { f.Delete(); n++; } catch { }
                }
            }
            catch { }
            Send(new Dictionary<string, object> { { "ev", "cacheCleared" }, { "rid", rid }, { "count", n } });
            SendCacheInfo(null);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
