using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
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
        string indexDir;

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
                case "scan": Scan(Convert.ToString(Get(msg, "srcId")), msg.ContainsKey("full") && Convert.ToBoolean(msg["full"])); break;
                case "removeSource": RemoveSource(Convert.ToString(Get(msg, "srcId"))); break;
                case "reveal": Reveal(msg); break;
                case "saveUi": SaveUi(msg); break;
                case "cacheInfo": SendCacheInfo(rid); break;
                case "clearCache": ClearCache(rid); break;
                case "thumb": SendSingleThumb(msg); break;
                case "cancelScan": cancelScan = true; break;
                case "copyFiles": Guard(rid, cmd, delegate { CopyFiles(rid, msg); }); break;
                case "deleteFiles": Guard(rid, cmd, delegate { DeleteFiles(rid, msg); }); break;
                case "exportFiles": Guard(rid, cmd, delegate { ExportFiles(rid, msg); }); break;
                case "openFolder": Guard(rid, cmd, delegate { OpenFolder(rid, msg); }); break;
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
                Send(new Dictionary<string, object> { { "ev", "toast" }, { "text", "这个早就收好啦～人家记得的哦" }, { "rid", rid } });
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
                sb.Append("PV2\n");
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
                if (lines.Length < 2 || !lines[0].StartsWith("PV2")) return false;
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
            if (!cancelScan) SaveIndex(srcId, root, all);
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
                    cur.RemoveAll(delegate (FileItem it) { return rels.Contains(it.rel); });
                    if (cur.Count != before)
                    {
                        string root;
                        if (srcPath.TryGetValue(s.id, out root) && Directory.Exists(root)) SaveIndex(s.id, root, cur);
                    }
                }
            }

            
            Reply(rid, new Dictionary<string, object>
            {
                { "okRel", okRel }, { "fail", fail }, { "firstErr", firstErr }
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
