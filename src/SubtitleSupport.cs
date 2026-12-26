// PicVault · 本地图片库 —— 内嵌文本字幕的接收、解析与叠加渲染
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

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DirectShowLib;

/* PicVault 内置视频字幕支持（纯 C#，无外部依赖）：
 *  - SubtitleSink：一个只接收字幕样本的 DirectShow 渲染端（IMemInputPin），
 *    由 MPC-BE 的 splitter 开出的内嵌软字幕输出引脚推送样本；
 *  - SubParser：解析文本类内嵌字幕（SubRip/UTF8、ASS/SSA、WebVTT）；
 *  - SubtitleOverlay：屏幕叠加层（WS_EX_LAYERED），把当前时间段的字幕画在视频画面上。 */
namespace PicVaultSub
{
    public static class SubDiag { public static Action<string> Sink; public static void W(string s) { Action<string> h = Sink; if (h != null) { try { h(s); } catch { } } } }
    public static class SubGuid
    {
        public static readonly Guid MEDIATYPE_Subtitle = new Guid("e487eb08-6b26-4be9-9dd3-993434d313fd");
        public static readonly Guid MEDIASUBTYPE_UTF8 = new Guid("87c0b230-03a8-4fdf-8010-b27a5848200d");
        public static readonly Guid MEDIASUBTYPE_SSA = new Guid("3020560f-255a-4ddc-806e-6c5cc6dcd70a");
        public static readonly Guid MEDIASUBTYPE_ASS = new Guid("326444f7-686f-47ff-a4b2-c8c96307b4c2");
        public static readonly Guid MEDIASUBTYPE_ASS2 = new Guid("370689e7-b226-4f67-978d-f10bc1a9c6ae");
        public static readonly Guid MEDIASUBTYPE_WEBVTT = new Guid("c886d215-f485-40bb-8db6-fadbc619a45d");
        public static readonly Guid MEDIASUBTYPE_HDMVSUB = new Guid("04eba53e-9330-436c-9133-553ec87031dc");
        public static readonly Guid MEDIASUBTYPE_VOBSUB = new Guid("f7239e31-9599-4e43-8dd5-fbaf75cf37f1");
        public static readonly Guid MEDIASUBTYPE_DVB = new Guid("5858d2a7-3c5b-4d2c-8f2c-1e2e9e3a11d1");
        public const int S_OK = 0;
        public const int S_FALSE = 1;
        public const int E_NOTIMPL = unchecked((int)0x80004001);
        public const int E_INVALIDARG = unchecked((int)0x80070057);
        public const int E_FAIL = unchecked((int)0x80004005);
        public const int E_POINTER = unchecked((int)0x80004003);
        public const int VFW_E_TYPE_NOT_ACCEPTED = unchecked((int)0x8004022A);
        public const int VFW_E_NOT_CONNECTED = unchecked((int)0x80040209);
        public const int E_UNEXPECTED = unchecked((int)0x8000FFFF);
    }

    public class SubEvent
    {
        public long Start, Stop;   // REFERENCE_TIME (100ns)
        public string Text;
        public int Layer, Order, Align;   // Align 为 ASS 小键盘数字 1..9；默认 0 → 按下对齐居中
        public int MarginV;
    }

    public class SubtitleStore
    {
        readonly object gate = new object();
        List<SubEvent> events = new List<SubEvent>();
        public int Count { get { lock (gate) return events.Count; } }
        public void Clear() { lock (gate) events.Clear(); }
        public void Add(SubEvent e)
        {
            if (e == null || string.IsNullOrEmpty(e.Text)) return;
            lock (gate)
            {
                // 拖动/点击进度条跳转时，Matroska 分离器会从片头把已经发过的字幕样本重发一遍。
                // 这里按 (起, 止, 文本) 去重，避免重复叠加显示。
                for (int i = events.Count - 1; i >= 0; i--)
                {
                    SubEvent o = events[i];
                    if (o.Start == e.Start && o.Stop == e.Stop && o.Text == e.Text) return;
                }
                events.Add(e);
                if (events.Count > 20000) events.RemoveRange(0, 10000);
            }
        }
        public List<SubEvent> ActiveAt(long pos)
        {
            List<SubEvent> r = new List<SubEvent>();
            lock (gate)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    SubEvent e = events[i];
                    if (pos >= e.Start && pos < e.Stop) r.Add(e);
                }
            }
            r.Sort(delegate(SubEvent a, SubEvent b)
            {
                if (a.Layer != b.Layer) return a.Layer.CompareTo(b.Layer);
                int c = a.Start.CompareTo(b.Start);
                if (c != 0) return c;
                return a.Order.CompareTo(b.Order);
            });
            return r;
        }
    }

    /* 字幕解码：把 splitter 推来的样本数据变成可显示的纯文本 */
    public static class SubParser
    {
        static readonly Regex ReTag = new Regex("<[^>]+>", RegexOptions.Compiled);
        static readonly Regex ReAssBlock = new Regex(@"\{[^}]*\}", RegexOptions.Compiled);
        static readonly Regex ReAn = new Regex(@"\\an([1-9])", RegexOptions.Compiled);

        public static string KindName(Guid subtype)
        {
            if (subtype == SubGuid.MEDIASUBTYPE_UTF8) return "SRT";
            if (subtype == SubGuid.MEDIASUBTYPE_ASS) return "ASS";
            if (subtype == SubGuid.MEDIASUBTYPE_ASS2) return "ASS";
            if (subtype == SubGuid.MEDIASUBTYPE_SSA) return "SSA";
            if (subtype == SubGuid.MEDIASUBTYPE_WEBVTT) return "VTT";
            if (subtype == SubGuid.MEDIASUBTYPE_HDMVSUB) return "PGS";
            if (subtype == SubGuid.MEDIASUBTYPE_VOBSUB) return "VOBSUB";
            return "?";
        }
        public static bool IsTextSubtype(Guid subtype)
        {
            return subtype == SubGuid.MEDIASUBTYPE_UTF8 || subtype == SubGuid.MEDIASUBTYPE_ASS || subtype == SubGuid.MEDIASUBTYPE_ASS2
                || subtype == SubGuid.MEDIASUBTYPE_SSA || subtype == SubGuid.MEDIASUBTYPE_WEBVTT;
        }
        static bool IsAssSubtype(Guid subtype)
        {
            return subtype == SubGuid.MEDIASUBTYPE_ASS || subtype == SubGuid.MEDIASUBTYPE_ASS2 || subtype == SubGuid.MEDIASUBTYPE_SSA;
        }
        static string Unescape(string s)
        {
            if (s.IndexOf('&') < 0) return s;
            s = s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&apos;", "'");
            return s;
        }
        public static SubEvent Decode(byte[] data, Guid subtype, long tStart, long tStop)
        {
            if (data == null || data.Length == 0) return null;
            bool ass = IsAssSubtype(subtype);
            string raw;
            try { raw = Encoding.UTF8.GetString(data); } catch { return null; }
            raw = raw.Trim('\0', ' ', '\r', '\n', '\t');
            if (raw.Length == 0) return null;

            SubEvent e = new SubEvent();
            e.Start = tStart;
            e.Stop = tStop;
            e.Align = 2;   // 底部居中
            string text;
            if (ass)
            {
                // 9 个字段：ReadOrder,Layer,Style,Name,MarginL,MarginR,MarginV,Effect,Text(最后一段可含逗号)
                string[] f = new string[10];
                int pos = 0; int idx = 0;
                while (idx < 8)
                {
                    int k = raw.IndexOf(',', pos);
                    if (k < 0) break;
                    f[idx++] = raw.Substring(pos, k - pos);
                    pos = k + 1;
                }
                if (idx == 8)
                {
                    f[8] = raw.Substring(pos);
                    int v;
                    if (int.TryParse(f[0], out v)) e.Order = v;
                    if (int.TryParse(f[1], out v)) e.Layer = v;
                    if (int.TryParse(f[6], out v)) e.MarginV = v;
                    text = f[8];
                }
                else
                {
                    // 有些分离器直接给 Dialogue 文本（可能带 "Dialogue:" 前缀）
                    text = raw;
                    if (text.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) text = text.Substring(9);
                }
                Match ma = ReAn.Match(text);
                if (ma.Success) e.Align = int.Parse(ma.Groups[1].Value);
                text = ReAssBlock.Replace(text, "");
                text = text.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
            }
            else
            {
                text = raw.Replace("\r\n", "\n").Replace('\r', '\n');
                text = text.Replace("\\N", "\n");
                text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
                text = ReTag.Replace(text, "");
                text = Unescape(text);
            }
            text = text.Trim();
            if (text.Length == 0) return null;
            if (text.Length > 4000) text = text.Substring(0, 4000);
            e.Text = text;
            if (e.Stop <= e.Start) e.Stop = e.Start + 30000000L;   // 无结束时间：先显示 3 秒（下一句到达前保持）
            return e;
        }
        /* 把事件流切成"显示块"：对齐/层不同的行分开返回，各自带对齐方式 */
        public static List<KeyValuePair<int, string>> GroupLines(List<SubEvent> active)
        {
            List<KeyValuePair<int, string>> res = new List<KeyValuePair<int, string>>();
            if (active == null || active.Count == 0) return res;
            // 按对齐(顶/中/底) + layer 分组；最多保留两组（常见为底部对话 + 顶部注释）
            List<int> keys = new List<int>();
            Dictionary<int, List<SubEvent>> groups = new Dictionary<int, List<SubEvent>>();
            for (int i = 0; i < active.Count; i++)
            {
                SubEvent e = active[i];
                int a = e.Align;
                int zone = a >= 7 ? 0 : (a >= 4 ? 1 : 2);   // 7-9 顶，4-6 中，其余底
                int key = zone * 100 + e.Layer;
                if (!groups.ContainsKey(key)) { groups[key] = new List<SubEvent>(); keys.Add(key); }
                groups[key].Add(e);
            }
            keys.Sort();
            for (int g = 0; g < keys.Count && g < 4; g++)
            {
                List<SubEvent> evs = groups[keys[g]];
                evs.Sort(delegate(SubEvent x, SubEvent y) { return x.Order.CompareTo(y.Order); });
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < evs.Count; i++)
                {
                    if (i > 0) sb.Append("\n");
                    sb.Append(evs[i].Text);
                }
                res.Add(new KeyValuePair<int, string>(evs[0].Align, sb.ToString()));
            }
            return res;
        }
    }

    /* ---------- DirectShow 字幕接收端 ---------- */
    [ComImport, Guid("56a8689d-0ad4-11ce-b03a-0020af0ba770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMemInputPinX
    {
        [PreserveSig] int GetAllocator([Out, MarshalAs(UnmanagedType.Interface)] out IMemAllocator ppAllocator);
        [PreserveSig] int NotifyAllocator([In, MarshalAs(UnmanagedType.Interface)] IMemAllocator pAllocator, [In, MarshalAs(UnmanagedType.Bool)] bool bReadOnly);
        [PreserveSig] int GetAllocatorRequirements(IntPtr pProps); // native ALLOCATOR_PROPERTIES*: DirectShowLib.AllocatorProperties is a CLASS, out would become ** and corrupt cBuffers
        [PreserveSig] int Receive([In, MarshalAs(UnmanagedType.Interface)] IMediaSample pSample);
        [PreserveSig] int ReceiveMultiple([In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IMediaSample[] ppSamples, int nSamples, out int nSamplesProcessed);
        [PreserveSig] int ReceiveCanBlock();
    }

    [ComVisible(true)]
    public class SubtitleEnumPins : IEnumPins
    {
        IPin[] pins; int pos = 0;
        public SubtitleEnumPins(IPin[] p) { pins = p; }
        public int Next(int cPins, IPin[] ppPins, IntPtr pcFetched)
        {
            int n = 0;
            while (n < cPins && pos < pins.Length) { ppPins[n++] = pins[pos++]; }
            if (pcFetched != IntPtr.Zero) Marshal.WriteInt32(pcFetched, n);
            return n == cPins ? SubGuid.S_OK : SubGuid.S_FALSE;
        }
        public int Skip(int cSkip) { pos += cSkip; return pos <= pins.Length ? SubGuid.S_OK : SubGuid.S_FALSE; }
        public int Reset() { pos = 0; return SubGuid.S_OK; }
        public int Clone(out IEnumPins ppEnum) { SubtitleEnumPins c = new SubtitleEnumPins(pins); c.pos = pos; ppEnum = c; return SubGuid.S_OK; }
    }

    [ComVisible(true)]
    public class SubtitlePin : IPin, IMemInputPinX
    {
        public SubtitleSink Filter;
        IPin connected;
        public Guid Subtype = Guid.Empty;
        public bool TextSubtype;
        public string Kind = "";
        public string Lang = "";
        public string TrackName = "";
        public int SampleCount = 0; public static int RecvCalls = 0;
        public int DecodedCount = 0;

        static int pCalls = 0;
        void Tr(string m) { int n = ++pCalls; if (n <= 80) SubDiag.W("pin " + m + " n=" + n); }
        public SubtitlePin(SubtitleSink f) { Filter = f; }

        static bool IsSubtitleMajor(Guid g) { return g == SubGuid.MEDIATYPE_Subtitle || g == new Guid("73716274-8fed-462f-b42f-e1e1ac5b9bc6"); }

        // ---------- IPin ----------
        public int Connect(IPin pReceivePin, AMMediaType pmt) { return SubGuid.E_NOTIMPL; }
        public int ReceiveConnection(IPin pConnector, AMMediaType pmt)
        {
            Tr("ReceiveConnection");
            if (pConnector == null || pmt == null) return SubGuid.E_POINTER;
            if (!IsSubtitleMajor(pmt.majorType)) return SubGuid.VFW_E_TYPE_NOT_ACCEPTED;
            connected = pConnector;
            Subtype = pmt.subType;
            Kind = SubParser.KindName(Subtype);
            TextSubtype = SubParser.IsTextSubtype(Subtype);
            if (pmt.formatPtr != IntPtr.Zero && pmt.formatSize >= 520)
            {
                try
                {
                    Lang = Marshal.PtrToStringAnsi(new IntPtr(pmt.formatPtr.ToInt64() + 4)) ?? "";
                    TrackName = Marshal.PtrToStringUni(new IntPtr(pmt.formatPtr.ToInt64() + 8)) ?? "";
                    int z = TrackName.IndexOf('\0'); if (z >= 0) TrackName = TrackName.Substring(0, z);
                }
                catch { }
            }
            return SubGuid.S_OK;
        }
        public int Disconnect() { Tr("Disconnect"); connected = null; return SubGuid.S_OK; }
        public int ConnectedTo(out IPin ppPin) { ppPin = connected; return SubGuid.S_OK; }
        public int ConnectionMediaType(AMMediaType pmt) { return SubGuid.VFW_E_NOT_CONNECTED; }
        public int QueryPinInfo(out PinInfo pInfo)
        {
            PinInfo pi = new PinInfo();
            pi.dir = PinDirection.Input;
            pi.name = "Subtitle In";
            pi.filter = Filter;
            pInfo = pi;
            return SubGuid.S_OK;
        }
        public int QueryDirection(out PinDirection pPinDir) { pPinDir = PinDirection.Input; return SubGuid.S_OK; }
        public int QueryId(out string Id) { Id = "In"; return SubGuid.S_OK; }
        public int QueryAccept(AMMediaType pmt) { Tr("QueryAccept"); return (pmt != null && IsSubtitleMajor(pmt.majorType)) ? SubGuid.S_OK : SubGuid.VFW_E_TYPE_NOT_ACCEPTED; }
        public int EnumMediaTypes(out IEnumMediaTypes ppEnum) { Tr("EnumMediaTypes"); ppEnum = null; return SubGuid.E_NOTIMPL; }
        public int QueryInternalConnections(IPin[] ppPins, ref int nPin) { nPin = 0; return SubGuid.S_OK; }
        public int EndOfStream() { Tr("EndOfStream"); return SubGuid.S_OK; }
        public int BeginFlush() { Tr("BeginFlush"); return SubGuid.S_OK; }   // 不清空：跳转后旧字幕仍可用于回看位置，重发的样本由 Add 去重
        public int EndFlush() { Tr("EndFlush"); return SubGuid.S_OK; }
        public int NewSegment(long tStart, long tStop, double dRate) { Tr("NewSegment"); return SubGuid.S_OK; }

        // ---------- IMemInputPin ----------
        [PreserveSig] public int GetAllocator(out IMemAllocator ppAllocator) { Tr("GetAllocator"); ppAllocator = null; return SubGuid.E_NOTIMPL; }
        [PreserveSig] public int NotifyAllocator(IMemAllocator pAllocator, bool bReadOnly) { Tr("NotifyAllocator"); return SubGuid.S_OK; }
        [PreserveSig] public int GetAllocatorRequirements(IntPtr pProps) { Tr("GetAllocatorReq"); if (pProps != IntPtr.Zero) { for (int i = 0; i < 4; i++) Marshal.WriteInt32(pProps, i * 4, 0); } return SubGuid.E_NOTIMPL; }
        [PreserveSig] public int Receive(IMediaSample pSample)
        {
            if (pSample == null) return SubGuid.S_OK;
            int rc0 = ++RecvCalls;
            if (rc0 <= 5) SubDiag.W("subrecv enter n=" + rc0);
            try
            {
                int len = pSample.GetActualDataLength();
                if (len <= 0) return SubGuid.S_OK;
                if (len > 2 * 1024 * 1024) len = 2 * 1024 * 1024;
                IntPtr ptr;
                if (pSample.GetPointer(out ptr) < 0 || ptr == IntPtr.Zero) return SubGuid.S_OK;
                if ((rc0 & 255) == 1) { SubDiag.W("subrecv n=" + rc0 + " len=" + len); }
                byte[] buf = new byte[len];
                Marshal.Copy(ptr, buf, 0, len);
                long s = 0, e = 0;
                int hrt = pSample.GetTime(out s, out e);
                if (hrt < 0) { s = 0; e = 0; }
                if (rc0 <= 8) SubDiag.W("subrecv n=" + rc0 + " len=" + len + " s=" + s + " e=" + e + " hrt=" + hrt);
                SampleCount++;
                if (TextSubtype)
                {
                    SubEvent ev = SubParser.Decode(buf, Subtype, s, e);
                    if (ev != null) { Filter.Store.Add(ev); DecodedCount++; }
                }
            }
            catch { }
            finally
            {
                // 关键：入参 RCW 持有 AddRef，不释放则单缓冲分配器拿不回样本，字幕只收到 1~2 条后就卡死
                try { int rr = Marshal.ReleaseComObject(pSample); if (rc0 <= 8) SubDiag.W("subrel n=" + rc0 + " rr=" + rr); } catch { }
            }
            return SubGuid.S_OK;
        }
        [PreserveSig] public int ReceiveMultiple(IMediaSample[] ppSamples, int nSamples, out int nSamplesProcessed)
        {
            int n = 0;
            if (ppSamples != null) for (; n < nSamples && n < ppSamples.Length; n++) Receive(ppSamples[n]);
            nSamplesProcessed = n;
            return SubGuid.S_OK;
        }
        [PreserveSig] public int ReceiveCanBlock() { Tr("ReceiveCanBlock"); return SubGuid.S_FALSE; }
    }

    [ComVisible(true), Guid("6C2F3B57-2D1B-4F4E-9A7E-3F5A4E2B1C9D")]
    public class SubtitleSink : IBaseFilter
    {
        static int sCalls = 0;
        static void Tr(string m) { int n = ++sCalls; if (n <= 60) SubDiag.W("sink " + m + " n=" + n); }
        public SubtitleStore Store;
        public SubtitlePin Pin;
        IFilterGraph graph;
        string fname = "PicVault Subtitle Sink";

        public SubtitleSink(SubtitleStore store) { Store = store; Pin = new SubtitlePin(this); }

        public int GetClassID(out Guid pClassID) { Tr("GetClassID"); pClassID = typeof(SubtitleSink).GUID; return SubGuid.S_OK; }
        public int Stop() { Tr("Stop"); return SubGuid.S_OK; }
        public int Pause() { Tr("Pause"); return SubGuid.S_OK; }
        public int Run(long tStart) { Tr("Run " + tStart); return SubGuid.S_OK; }
        public int GetState(int dwMilliSecsTimeout, out FilterState filtState) { Tr("GetState"); filtState = FilterState.Stopped; return SubGuid.S_OK; }
        public int SetSyncSource(IReferenceClock pClock) { Tr("SetSyncSource"); return SubGuid.S_OK; }
        public int GetSyncSource(out IReferenceClock pClock) { Tr("GetSyncSource"); pClock = null; return SubGuid.S_OK; }
        public int EnumPins(out IEnumPins ppEnum) { Tr("EnumPins"); ppEnum = new SubtitleEnumPins(new IPin[] { Pin }); return SubGuid.S_OK; }
        public int FindPin(string Id, out IPin ppPin) { Tr("FindPin " + Id); if (Id == "In") { ppPin = Pin; return SubGuid.S_OK; } ppPin = null; return SubGuid.E_FAIL; }
        public int QueryFilterInfo(out FilterInfo pInfo)
        {
            Tr("QueryFilterInfo");
            FilterInfo fi = new FilterInfo();
            fi.achName = fname;
            fi.pGraph = graph;
            pInfo = fi;
            return SubGuid.S_OK;
        }
        public int JoinFilterGraph(IFilterGraph pGraph, string pName) { Tr("JoinFilterGraph " + pName); graph = pGraph; if (pName != null) fname = pName; return SubGuid.S_OK; }
        public int QueryVendorInfo(out string pVendorInfo) { pVendorInfo = null; return SubGuid.E_NOTIMPL; }
    }

    /* ---------- 字幕叠加层：分层窗口 + GDI+ 文字描边 ---------- */
    public class SubtitleOverlay : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER
        {
            public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
        }
        [StructLayout(LayoutKind.Sequential)] struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct WNDCLASSEX
        {
            public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
        }
        delegate IntPtr WndProcDel(IntPtr h, uint m, IntPtr w, IntPtr l);
        static WndProcDel procKeep; static bool clsReg = false; const string ClsName = "PicVaultSubOverlayWnd";

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowEx(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

        IntPtr hwnd = IntPtr.Zero;
        int x, y, w, h;
        bool hasShown = false;
        string lastKey = "";
        bool disposed = false;

        public SubtitleOverlay(IntPtr owner)
        {
            try
            {
                if (!clsReg)
                {
                    procKeep = new WndProcDel(DefWindowProc);
                    WNDCLASSEX wc = new WNDCLASSEX();
                    wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
                    wc.style = 0;
                    wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(procKeep);
                    wc.hInstance = GetModuleHandle(null);
                    wc.lpszClassName = ClsName;
                    RegisterClassEx(ref wc);
                    clsReg = true;
                }
                uint ex = 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080; // LAYERED | TRANSPARENT | NOACTIVATE | TOOLWINDOW
                hwnd = CreateWindowEx(ex, ClsName, "", 0x80000000 /*WS_POPUP*/, 0, 0, 16, 16, owner, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            }
            catch { hwnd = IntPtr.Zero; }
        }

        /* 让叠加层对齐到宿主控件区域；返回是否可见 */
        public bool SyncTo(IntPtr hostHwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            RECT r;
            if (hostHwnd == IntPtr.Zero || !GetWindowRect(hostHwnd, out r)) return false;
            int nw = r.right - r.left, nh = r.bottom - r.top;
            if (nw <= 0 || nh <= 0) return false;
            bool changed = (x != r.left || y != r.top || w != nw || h != nh);
            x = r.left; y = r.top; w = nw; h = nh;
            if (changed)
            {
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0004 | 0x0010 | 0x0040); // NOZORDER | NOACTIVATE | SHOWWINDOW
                lastKey = "";
            }
            return true;
        }

        public void Hide()
        {
            if (hwnd == IntPtr.Zero) return;
            if (hasShown) { ShowWindow(hwnd, 0); hasShown = false; lastKey = ""; }
        }

        /* 根据当前时间段的活动字幕重绘（文本没变就不重画） */
        public static int RenderCalls = 0; public static int DrawCalls = 0;
        public void Render(List<SubEvent> active)
        {
            RenderCalls++;
            if ((RenderCalls & 255) == 1) SubDiag.W("subrender n=" + RenderCalls + " active=" + (active == null ? -1 : active.Count));
            if (hwnd == IntPtr.Zero || w <= 1 || h <= 1) return;
            if (active == null || active.Count == 0) { Hide(); return; }
            List<KeyValuePair<int, string>> groups = SubParser.GroupLines(active);
            if (groups.Count == 0) { Hide(); return; }
            StringBuilder keyb = new StringBuilder();
            keyb.Append(w).Append('x').Append(h).Append('x').Append(x).Append(',').Append(y);
            for (int i = 0; i < groups.Count; i++) { keyb.Append('|').Append(groups[i].Key).Append('!').Append(groups[i].Value); }
            string key = keyb.ToString();
            if (key == lastKey && hasShown) return;
            lastKey = key;
            try { DrawGroups(groups); hasShown = true; }
            catch { }
        }

        void DrawGroups(List<KeyValuePair<int, string>> groups)
        {
            DrawCalls++;
            if ((DrawCalls & 15) == 1) SubDiag.W("subdraw n=" + DrawCalls + " w=" + w + " h=" + h + " groups=" + groups.Count);
            int fs = Math.Max(13, (int)Math.Round(h * 0.056));
            float marginV = (float)(h * 0.045);
            using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    for (int gi = 0; gi < groups.Count; gi++)
                    {
                        int align = groups[gi].Key;
                        if (align < 1 || align > 9) align = 2;
                        string text = groups[gi].Value;
                        string[] lines = text.Replace("\r", "").Split('\n');
                        int zone = align >= 7 ? 0 : (align >= 4 ? 1 : 2);   // 0=顶 1=中 2=底
                        int hmode = (align == 1 || align == 4 || align == 7) ? 0 : ((align == 3 || align == 6 || align == 9) ? 2 : 1);
                        float lineH = fs * 1.28f;
                        float totalH = lineH * lines.Length;
                        float top;
                        if (zone == 0) top = marginV;
                        else if (zone == 1) top = (h - totalH) / 2f;
                        else top = h - marginV - totalH;
                        for (int li = 0; li < lines.Length; li++)
                        {
                            string line = lines[li];
                            if (line.Length == 0) continue;
                            using (GraphicsPath path = new GraphicsPath())
                            {
                                using (FontFamily ff = PickFamily())
                                using (StringFormat sf = StringFormat.GenericTypographic)
                                {
                                    sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                                    path.AddString(line, ff, (int)FontStyle.Regular, fs, new PointF(0, 0), sf);
                                }
                                RectangleF b = path.GetBounds();
                                float lx;
                                if (hmode == 0) lx = w * 0.045f;
                                else if (hmode == 2) lx = w - w * 0.045f - b.Width - b.X;
                                else lx = (w - b.Width) / 2f - b.X;
                                float ly = top + li * lineH;
                                using (Matrix m = new Matrix())
                                {
                                    m.Translate(lx, ly);
                                    path.Transform(m);
                                }
                                using (Pen pen = new Pen(Color.FromArgb(235, 0, 0, 0), Math.Max(2.2f, fs * 0.085f)))
                                using (SolidBrush brush = new SolidBrush(Color.FromArgb(255, 250, 250, 250)))
                                {
                                    pen.LineJoin = LineJoin.Round;
                                    g.DrawPath(pen, path);
                                    g.FillPath(brush, path);
                                }
                            }
                        }
                    }
                }
                PushBitmap(bmp);
            }
        }

        static FontFamily PickFamily()
        {
            string[] names = new string[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "SimSun" };
            for (int i = 0; i < names.Length; i++) { try { return new FontFamily(names[i]); } catch { } }
            return FontFamily.GenericSansSerif;
        }

        void PushBitmap(Bitmap bmp)
        {
            POINT dst = new POINT(); dst.x = x; dst.y = y;
            SIZE size = new SIZE(); size.cx = w; size.cy = h;
            POINT src = new POINT(); src.x = 0; src.y = 0;
            BLENDFUNCTION blend = new BLENDFUNCTION(); blend.BlendOp = 0; blend.BlendFlags = 0; blend.SourceConstantAlpha = 255; blend.AlphaFormat = 1;
            IntPtr hdcMem = CreateCompatibleDC(IntPtr.Zero);
            if (hdcMem == IntPtr.Zero) return;
            BITMAPINFO bi = new BITMAPINFO();
            bi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bi.bmiHeader.biWidth = w; bi.bmiHeader.biHeight = -h; bi.bmiHeader.biPlanes = 1; bi.bmiHeader.biBitCount = 32; bi.bmiHeader.biCompression = 0;
            IntPtr bits;
            IntPtr hb = CreateDIBSection(hdcMem, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (hb == IntPtr.Zero) { DeleteDC(hdcMem); return; }
            IntPtr old = SelectObject(hdcMem, hb);
            try
            {
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int row = w * 4;
                    byte[] tmp = new byte[row];
                    for (int yy = 0; yy < h; yy++)
                    {
                        Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + yy * bd.Stride), tmp, 0, row);
                        Marshal.Copy(tmp, 0, new IntPtr(bits.ToInt64() + yy * row), row);
                    }
                }
                finally { bmp.UnlockBits(bd); }
                UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, hdcMem, ref src, 0, ref blend, 2);
                if (!hasShown) ShowWindow(hwnd, 8); // SW_SHOWNA
                hasShown = true;
            }
            finally
            {
                SelectObject(hdcMem, old);
                DeleteObject(hb);
                DeleteDC(hdcMem);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { if (hwnd != IntPtr.Zero) DestroyWindow(hwnd); } catch { }
            hwnd = IntPtr.Zero;
        }
    }
}
