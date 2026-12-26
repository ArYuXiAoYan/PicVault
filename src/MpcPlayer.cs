// PicVault · 本地图片库 —— 视频播放与抓帧（DirectShow 建图、MPC-BE 滤镜加载、EVR 渲染）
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
// 本文件在运行时从 mpcbe-filters\ 加载 MPC-BE 滤镜（GPLv3）；第三方声明见仓库根目录 NOTICE.md。

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using DirectShowLib;
/* PicVault 内置视频播放器核心：
 * 在 PicVault 进程内用 DirectShow 建图，使用由 MPC-BE 源码编译出来的组件
 * （各 splitter / MPCVideoDec / MpaDecFilter / MpcAudioRenderer），
 * 通过 DllGetClassObject 直接从 .ax 加载，不写注册表、不启动外部 exe。
 * 视频画面渲染到调用方给的窗口句柄（PictureBox/Panel）。 */
public struct MRECT { public int left, top, right, bottom; }

public class MpcGraphPlayer : IDisposable
{
    public static string FiltersDir = "";
    IFilterGraph2 graph;
    IMediaControl mc;
    IMediaSeeking ms;
    IBasicAudio ba;
    IVideoWindow vw;
    IMFVideoDisplayControlApi evrDisplay = null;
    IVideoWindow evrVw = null;
    IBasicVideo bv = null;
    public string Log = "";
    public string SplitterUsed = "";
    readonly List<object> keep = new List<object>();
    bool released = false;
    // ---------- 内置软字幕（由 splitter 的字幕输出引脚喂给 C# 接收端） ----------
    public class SubTrack { public IPin Pin; public Guid Subtype; public string Kind = ""; public string Lang = ""; public string Name = ""; public bool Text; public AMMediaType MediaType; }
    public readonly List<SubTrack> SubTracks = new List<SubTrack>();
    public readonly PicVaultSub.SubtitleStore Subs = new PicVaultSub.SubtitleStore();
    PicVaultSub.SubtitleSink subSink = null;
    readonly List<IPin> subPinsKeep = new List<IPin>();
    int subCurrent = -1;
    public int CurrentSub { get { return subCurrent; } }
    public bool SelectSubtitle(int idx)
    {
        long pos = 0;
        try { pos = Position(); } catch { }
        try { if (mc != null) mc.Stop(); } catch { }
        Subs.Clear();
        if (subSink != null) { try { graph.Disconnect(subSink.Pin); } catch { } }
        subCurrent = -1;
        bool ok = false;
        if (idx >= 0 && idx < SubTracks.Count && SubTracks[idx].Text)
        {
            ok = ConnectSub(idx);
            if (!ok) subCurrent = -1;
        }
        if (pos > 0) Seek(pos);
        try { if (mc != null) mc.Run(); } catch { }
        return ok || idx < 0;
    }
    bool ConnectSub(int idx)
    {
        try
        {
            SubTrack t = SubTracks[idx];
            if (subSink == null)
            {
                PicVaultSub.SubDiag.W("ConnectSub: creating sink");
                subSink = new PicVaultSub.SubtitleSink(Subs);
                int ha = graph.AddFilter(subSink, "PicVault Subtitle Sink");
                Log += " sub_add=0x" + ha.ToString("X8");
                PicVaultSub.SubDiag.W("ConnectSub: AddFilter hr=0x" + ha.ToString("X8"));
                if (ha < 0) return false;
                subPinsKeep.Add(subSink.Pin);
            }
            PicVaultSub.SubDiag.W("ConnectSub: before ConnectDirect");
            int hc = graph.ConnectDirect(t.Pin, subSink.Pin, t.MediaType);
            PicVaultSub.SubDiag.W("ConnectSub: after ConnectDirect hc=0x" + hc.ToString("X8"));
            if (hc < 0)
            {
                try { graph.Disconnect(subSink.Pin); } catch { }
                hc = graph.ConnectDirect(t.Pin, subSink.Pin, null);
            }
            Log += " sub_conn(" + idx + ")=0x" + hc.ToString("X8");
            if (hc >= 0) { subCurrent = idx; return true; }
        }
        catch (Exception ex) { Log += " sub_err:" + ex.Message; }
        return false;
    }
    int ChooseDefaultSub()
    {
        int best = -1; int bestScore = -1;
        for (int i = 0; i < SubTracks.Count; i++)
        {
            SubTrack t = SubTracks[i];
            if (!t.Text) continue;
            int score = 5;
            string lg = (t.Lang ?? "").ToLowerInvariant();
            string nm = (t.Name ?? "").ToLowerInvariant();
            if (lg.StartsWith("zh") || lg.StartsWith("chi") || lg.StartsWith("zho") || lg == "chs" || lg == "cht") score += 40;
            if (nm.Contains("中") || nm.Contains("简") || nm.Contains("繁") || nm.Contains("chs") || nm.Contains("cht") || nm.Contains("chi")) score += 30;
            if (nm.Contains("default") || nm.Contains("默认")) score += 10;
            if (nm.Contains("forced")) score -= 8;
            if (score > bestScore) { bestScore = score; best = i; }
        }
        return best;
    }
    public string SubLabel(int i)
    {
        if (i < 0 || i >= SubTracks.Count) return "";
        SubTrack t = SubTracks[i];
        string nm = t.Name ?? "";
        string s = "[" + (i + 1) + "] " + (nm.Length > 0 ? nm : ("轨道 " + (i + 1)));
        if (!string.IsNullOrEmpty(t.Lang)) s += " (" + t.Lang + ")";
        if (!t.Text) s += " · 图形字幕暂不支持";
        else if (t.Kind.Length > 0) s += " · " + t.Kind;
        return s;
    }
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibrary(string path);
    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)] static extern IntPtr GetProcAddress(IntPtr h, string proc);
    [DllImport("ole32.dll")] static extern int CoCreateInstance(ref Guid clsid, IntPtr unkOuter, uint ctx, ref Guid riid, out IntPtr ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int DllGetClassObjectFn(ref Guid clsid, ref Guid iid, out IntPtr ppv);
    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClassFactory
    {
        [PreserveSig] int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool f);
    }
    static readonly Guid IID_IBaseFilter = new Guid("56a86895-0ad4-11ce-b03a-0020af0ba770");
    static readonly Guid IID_IClassFactory = new Guid("00000001-0000-0000-C000-000000000046");
    static readonly Dictionary<string, IntPtr> libs = new Dictionary<string, IntPtr>();
    static IBaseFilter NewFilter(string ax, string clsid)
    {
        string path = Path.Combine(FiltersDir, ax);
        IntPtr h;
        lock (libs)
        {
            if (!libs.TryGetValue(path, out h))
            {
                h = LoadLibrary(path);
                if (h == IntPtr.Zero) throw new Exception("LoadLibrary failed " + ax + " err=" + Marshal.GetLastWin32Error());
                libs[path] = h;
            }
        }
        IntPtr p = GetProcAddress(h, "DllGetClassObject");
        if (p == IntPtr.Zero) throw new Exception("DllGetClassObject not found in " + ax);
        DllGetClassObjectFn fn = (DllGetClassObjectFn)Marshal.GetDelegateForFunctionPointer(p, typeof(DllGetClassObjectFn));
        Guid g = new Guid(clsid);
        Guid iid = IID_IClassFactory;
        IntPtr cfp;
        int hr = fn(ref g, ref iid, out cfp);
        if (hr < 0 || cfp == IntPtr.Zero) throw new Exception("DllGetClassObject failed 0x" + hr.ToString("X8") + " " + ax);
        IClassFactory cf = (IClassFactory)Marshal.GetObjectForIUnknown(cfp);
        Marshal.Release(cfp);   // GetObjectForIUnknown 自己 AddRef 了一次，原引用要还掉
        Guid iidf = IID_IBaseFilter;
        IntPtr fp;
        hr = cf.CreateInstance(IntPtr.Zero, ref iidf, out fp);
        try { Marshal.FinalReleaseComObject(cf); } catch { }   // 释放类工厂 RCW（否则每建一个 filter 漏一个）
        if (hr < 0 || fp == IntPtr.Zero) throw new Exception("CreateInstance failed 0x" + hr.ToString("X8") + " " + ax);
        IBaseFilter f = (IBaseFilter)Marshal.GetObjectForIUnknown(fp);
        Marshal.Release(fp);    // 同上：out fp 的原始引用由 RCW 接管后归还
        return f;
    }
    static IBaseFilter NewCoFilter(string clsid)
    {
        Guid g = new Guid(clsid);
        Guid iid = IID_IBaseFilter;
        IntPtr fp;
        int hr = CoCreateInstance(ref g, IntPtr.Zero, 1, ref iid, out fp);
        if (hr < 0 || fp == IntPtr.Zero) throw new Exception("CoCreateInstance failed 0x" + hr.ToString("X8") + " " + clsid);
        IBaseFilter f = (IBaseFilter)Marshal.GetObjectForIUnknown(fp);
        Marshal.Release(fp);
        return f;
    }
    static IPin[] Pins(IBaseFilter f, PinDirection dir)
    {
        List<IPin> r = new List<IPin>();
        IEnumPins e;
        int hr = f.EnumPins(out e);
        if (hr < 0 || e == null) return r.ToArray();
        IPin[] one = new IPin[1];
        while (e.Next(1, one, IntPtr.Zero) == 0 && one[0] != null)
        {
            PinInfo pi;
            one[0].QueryPinInfo(out pi);
            if (pi.dir == dir) r.Add(one[0]);
        }
        return r.ToArray();
    }
    [ComImport, Guid("FA993888-4383-415A-A930-DD472A8CF6F7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFGetServiceApi
    {
        [PreserveSig] int GetService(ref Guid guidservice, ref Guid riid, out IntPtr ppvObject);
    }
    [ComImport, Guid("a490b1e4-ab84-4d31-a1b2-181e03b1077a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFVideoDisplayControlApi
    {
        [PreserveSig] int GetNativeVideoSize(IntPtr pszVideo, IntPtr pszARVideo);
        [PreserveSig] int GetIdealVideoSize(IntPtr pszMin, IntPtr pszMax);
        [PreserveSig] int SetVideoPosition(IntPtr pnrcSource, ref MRECT prcDest);
        [PreserveSig] int GetVideoPosition(IntPtr pnrcSource, IntPtr prcDest);
        [PreserveSig] int SetAspectRatioMode(int dwAspectRatioMode);
        [PreserveSig] int GetAspectRatioMode(out int pdwAspectRatioMode);
        [PreserveSig] int SetVideoWindow(IntPtr hwndVideo);
        [PreserveSig] int GetVideoWindow(out IntPtr phwndVideo);
        [PreserveSig] int RepaintVideo();
        [PreserveSig] int GetCurrentImage(IntPtr pBih, out IntPtr ppDib, out uint pcbDib, IntPtr pTimeStamp);
        [PreserveSig] int SetBorderColor(uint clr);
        [PreserveSig] int GetBorderColor(out uint pclr);
        [PreserveSig] int SetRenderingPrefs(uint dwRenderFlags);
        [PreserveSig] int GetRenderingPrefs(out uint pdwRenderFlags);
        [PreserveSig] int SetFullscreen([MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
        [PreserveSig] int GetFullscreen([MarshalAs(UnmanagedType.Bool)] out bool pfFullscreen);
    }
    [ComImport, Guid("CDC3B5B3-A8B0-4c70-A805-9FC80CDEF262"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMPCVideoDecApi
    {
        [PreserveSig] int SetThreadNumber(int nValue);
        [PreserveSig] int GetThreadNumber();
        [PreserveSig] int SetDiscardMode(int nValue);
        [PreserveSig] int GetDiscardMode();
        [PreserveSig] int SetScanType(int nValue);
        [PreserveSig] int GetScanType();
        [PreserveSig] int SetARMode(int nValue);
        [PreserveSig] int GetARMode();
        [PreserveSig] int SetHwCodec(int hwcodec, [MarshalAs(UnmanagedType.U1)] bool enable);
        [PreserveSig]
        [return: MarshalAs(UnmanagedType.U1)]
        bool GetHwCodec(int hwcodec);
        [PreserveSig] int SetHwDecoder(int value);
        [PreserveSig] int GetHwDecoder();
    }
    static readonly string[][] Splitters = new string[][] {
        new string[]{"MP4Splitter.ax", "61F47056-E400-43d3-AF1E-AB7DFFD4C4AD", "MPC MP4/MOV Splitter"},
        new string[]{"MatroskaSplitter.ax", "149D2E01-C32E-4939-80F6-C07B81015A7A", "MPC Matroska Splitter"},
        new string[]{"FLVSplitter.ax", "47E792CF-0BBE-4F7A-859C-194B0768650A", "MPC FLV Splitter"},
        new string[]{"AviSplitter.ax", "9736D831-9D6C-4E72-B6E7-560EF9181001", "MPC AVI Splitter"},
        new string[]{"MpegSplitter.ax", "DC257063-045F-4BE2-BD5B-E12279C464F0", "MPC MPEG Splitter"},
        new string[]{"RealMediaSplitter.ax", "E21BE468-5C18-43EB-B0CC-DB93A847D769", "MPC RealMedia Splitter"},
        new string[]{"OggSplitter.ax", "9FF48807-E133-40AA-826F-9B2959E5232D", "MPC Ogg Splitter"},
        new string[]{"BinkSplitter.ax", "C14684E8-CCA6-468D-9ABC-1CED631CC31C", "MPC Bink Splitter"},
        new string[]{"DSMSplitter.ax", "0912B4DD-A30A-4568-B590-7179EBB420EC", "MPC DSM Splitter"},
        new string[]{"AudioSplitter.ax", "AA77A669-E10F-4C70-BBD7-77923DF34BF3", "MPC Audio Splitter"},
        new string[]{"MpaSplitter.ax", "0E9D4BF7-CBCB-46C7-BD80-4EF223A3DC2B", "MPC MPA Splitter"},
        new string[]{"DVRSplitter.ax", "69D5E2F8-55D8-41B9-A95E-24A240F5F127", "MPC DVR Splitter"},
        new string[]{"RoQSplitter.ax", "C73DF7C1-21F2-44C7-A430-D35FB9BB298F", "MPC RoQ Splitter"},
        new string[]{"RawVideoSplitter.ax", "486AA463-EE67-4F75-B941-F1FAB217B342", "MPC Raw Video Splitter"},
    };
    public bool Open(string file, IntPtr hwnd, int w, int h)
    {
        return Open(file, hwnd, w, h, true, true);
    }
    public bool Open(string file, IntPtr hwnd, int w, int h, bool useEvr, bool withAudio)
    {
        try
        {
            System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
            string _t = "";
            graph = (IFilterGraph2)new FilterGraph();
            mc = (IMediaControl)graph;
            ms = (IMediaSeeking)graph;
            ba = (IBasicAudio)graph;
            vw = (IVideoWindow)graph;
            IBaseFilter src;
            int hr = graph.AddSourceFilter(file, null, out src);
            if (hr < 0) { Log = "AddSourceFilter 0x" + hr.ToString("X8"); return false; }
            keep.Add(src);
            IPin[] souts = Pins(src, PinDirection.Output);
            _t += " src=" + _sw.ElapsedMilliseconds;
            if (souts.Length == 0) { Log = "no source output"; return false; }
            IPin srcOut = souts[0];
            keep.Add(srcOut);
            IBaseFilter splitter = null;
            string splitterErr = "";
            foreach (string[] s in Splitters)
            {
                try
                {
                    IBaseFilter f = NewFilter(s[0], s[1]);
                    hr = graph.AddFilter(f, s[2]);
                    if (hr < 0) { splitterErr += " add:" + s[2] + "=0x" + hr.ToString("X8"); continue; }
                    IPin[] ins = Pins(f, PinDirection.Input);
                    if (ins.Length == 0) { splitterErr += " " + s[2] + ":noinput"; graph.RemoveFilter(f); continue; }
                    hr = graph.ConnectDirect(srcOut, ins[0], null);
                    if (hr >= 0) { splitter = f; SplitterUsed = s[2]; keep.Add(f); keep.Add(ins[0]); break; }
                    splitterErr += " " + s[2] + "=0x" + hr.ToString("X8");
                    graph.RemoveFilter(f);
                }
                catch (Exception ex) { splitterErr += " " + s[2] + ":" + ex.Message; }
            }
            if (splitter == null) { Log = "No splitter accepted file." + splitterErr; return false; }
            _t += " split=" + _sw.ElapsedMilliseconds;
            IPin[] outs = new IPin[0];
            for (int i = 0; i < 200; i++) { outs = Pins(splitter, PinDirection.Output); if (outs.Length > 0) break; Application.DoEvents(); Thread.Sleep(8); }
            Log += "splitter=" + SplitterUsed + " outs=" + outs.Length;
            _t += " outs=" + _sw.ElapsedMilliseconds;
            IBaseFilter vdec = null, adec = null;
            IBaseFilter vrend = null, arend = null;
            string vrendKind = "";
            foreach (IPin pin in outs)
            {
                keep.Add(pin);
                Guid major = Guid.Empty;
                AMMediaType mt0 = new AMMediaType();
                bool haveMt0 = false;
                try
                {
                    IEnumMediaTypes em; pin.EnumMediaTypes(out em);
                    if (em != null)
                    {
                        AMMediaType[] mas = new AMMediaType[1];
                        if (em.Next(1, mas, IntPtr.Zero) == 0 && mas[0] != null) { major = mas[0].majorType; mt0 = mas[0]; haveMt0 = true; }
                    }
                }
                catch { }
                if (major == PicVaultSub.SubGuid.MEDIATYPE_Subtitle && haveMt0)
                {
                    try
                    {
                        SubTrack st = new SubTrack();
                        st.Pin = pin; st.Subtype = mt0.subType; st.MediaType = mt0;
                        st.Kind = PicVaultSub.SubParser.KindName(st.Subtype);
                        st.Text = PicVaultSub.SubParser.IsTextSubtype(st.Subtype);
                        if (mt0.formatPtr != IntPtr.Zero && mt0.formatSize >= 520)
                        {
                            st.Lang = Marshal.PtrToStringAnsi(new IntPtr(mt0.formatPtr.ToInt64() + 4)) ?? "";
                            st.Name = Marshal.PtrToStringUni(new IntPtr(mt0.formatPtr.ToInt64() + 8)) ?? "";
                            int z = st.Name.IndexOf('\0'); if (z >= 0) st.Name = st.Name.Substring(0, z);
                        }
                        SubTracks.Add(st);
                        Log += " subtrack[" + (SubTracks.Count - 1) + "]=" + st.Kind + ":" + st.Lang + ":" + st.Name;
                    }
                    catch (Exception ex) { Log += " subtrack_err:" + ex.Message; }
                    continue;
                }
                if (major == MediaType.Video && vdec == null)
                {
                    try
                    {
                        vdec = NewFilter("MPCVideoDec.ax", "008BAC12-FBAF-497b-9670-BC6F6FBAE2C4");
                        graph.AddFilter(vdec, "MPC Video Decoder");
                        try { IMPCVideoDecApi a0 = vdec as IMPCVideoDecApi; if (a0 != null) { int sr = a0.SetHwDecoder(0); Log += " set_hwdec0=0x" + sr.ToString("X8"); } } catch { }
                        keep.Add(vdec);
                        IPin vin = Pins(vdec, PinDirection.Input)[0]; keep.Add(vin);
                        hr = graph.ConnectDirect(pin, vin, null);
                        Log += " vdec_conn=0x" + hr.ToString("X8");
                        if (hr < 0) vdec = null;
                        else
                        {
                            try
                            {
                                IMPCVideoDecApi api = vdec as IMPCVideoDecApi;
                                if (api != null) { int hw = api.GetHwDecoder(); int th = api.GetThreadNumber(); Log += " hwdec_mode=" + hw + " threads=" + th; }
                            }
                            catch (Exception ex2) { Log += " decapi_err:" + ex2.Message; }
                        }
                    }
                    catch (Exception ex) { Log += " vdec_err:" + ex.Message; }
                }
                else if (major == MediaType.Audio && adec == null && withAudio)
                {
                    try
                    {
                        adec = NewFilter("MpaDecFilter.ax", "3D446B6F-71DE-4437-BE15-8CE47174340F");
                        graph.AddFilter(adec, "MPA Decoder");
                        keep.Add(adec);
                        IPin ain = Pins(adec, PinDirection.Input)[0]; keep.Add(ain);
                        hr = graph.ConnectDirect(pin, ain, null);
                        Log += " adec_conn=0x" + hr.ToString("X8");
                        if (hr < 0) adec = null;
                    }
                    catch (Exception ex) { Log += " adec_err:" + ex.Message; }
                }
            }
            if (vdec != null)
            {
                IPin[] vouts = new IPin[0];
                for (int i = 0; i < 200; i++) { vouts = Pins(vdec, PinDirection.Output); if (vouts.Length > 0) break; Application.DoEvents(); Thread.Sleep(8); }
                Log += " vdec_outs=" + vouts.Length;
                _t += " vouts=" + _sw.ElapsedMilliseconds;
                if (vouts.Length > 0)
                {
                    keep.Add(vouts[0]);
                    string[][] renderers = useEvr ? new string[][] {
                        new string[] { "", "FA10746C-9B63-4B6C-BC49-FC300EA5F256", "EVR" },
                        new string[] { "", "6BC1CFFA-8FC1-4261-AC22-CFB4CC38DB50", "Video Renderer" },
                        new string[] { "MpcVideoRenderer64.ax", "71F080AA-8661-4093-B15E-4F6903E77D0A", "MPC Video Renderer" },
                    } : new string[][] {
                        new string[] { "", "6BC1CFFA-8FC1-4261-AC22-CFB4CC38DB50", "Video Renderer" },
                    };
                    foreach (string[] rx in renderers)
                    {
                        try
                        {
                            IBaseFilter rv = rx[0].Length > 0 ? NewFilter(rx[0], rx[1]) : NewCoFilter(rx[1]);
                            graph.AddFilter(rv, rx[2]);
                            IPin rin = Pins(rv, PinDirection.Input)[0];
                            hr = graph.ConnectDirect(vouts[0], rin, null);
                            Log += " vrend(" + rx[2] + ")_conn=0x" + hr.ToString("X8");
                            if (hr >= 0) { vrend = rv; vrendKind = rx[2]; keep.Add(rv); keep.Add(rin); break; }
                            graph.RemoveFilter(rv);
                        }
                        catch (Exception ex) { Log += " vrend_err(" + rx[2] + "):" + ex.Message; }
                    }
                    _t += " vrend=" + _sw.ElapsedMilliseconds;
                }
            }
            if (adec != null && withAudio)
            {
                IPin[] aouts = new IPin[0];
                for (int i = 0; i < 200; i++) { aouts = Pins(adec, PinDirection.Output); if (aouts.Length > 0) break; Application.DoEvents(); Thread.Sleep(8); }
                Log += " adec_outs=" + aouts.Length;
                if (aouts.Length > 0)
                {
                    keep.Add(aouts[0]);
                    try
                    {
                        arend = NewFilter("MpcAudioRenderer.ax", "601D2A2B-9CDE-40bd-8650-0485E3522727");
                        graph.AddFilter(arend, "MPC Audio Renderer");
                        IPin ain = Pins(arend, PinDirection.Input)[0];
                        hr = graph.ConnectDirect(aouts[0], ain, null);
                        Log += " arend_conn=0x" + hr.ToString("X8");
                        if (hr >= 0) { keep.Add(arend); keep.Add(ain); }
                    }
                    catch (Exception ex) { Log += " arend_err:" + ex.Message; }
                }
            }
            if (vrendKind == "EVR")
            {
                try
                {
                    IVideoWindow evrw = vrend as IVideoWindow;
                    Log += " evr_as_vw=" + (evrw != null);
                    if (evrw != null)
                    {
                        int h0 = evrw.put_Owner(hwnd); Log += " evrw_owner=0x" + h0.ToString("X8");
                        evrw.put_WindowStyle((WindowStyle)(0x40000000 | 0x04000000 | 0x02000000));
                        evrw.put_Visible(OABool.True);
                        evrw.SetWindowPosition(0, 0, w, h);
                        evrVw = evrw; keep.Add(evrw);
                    }
                    else
                    {
                        IMFGetServiceApi gs = (IMFGetServiceApi)vrend;
                        Guid svc = new Guid("1092a86c-ab1a-459a-a336-831fbc4d11ff");
                        Guid iid = new Guid("a490b1e4-ab84-4d31-a1b2-181e03b1077a");
                        IntPtr pvd;
                        int hrg = gs.GetService(ref svc, ref iid, out pvd);
                        Log += " evr_getservice=0x" + hrg.ToString("X8");
                        if (hrg >= 0 && pvd != IntPtr.Zero)
                        {
                            IMFVideoDisplayControlApi vdc = (IMFVideoDisplayControlApi)Marshal.GetObjectForIUnknown(pvd);
                            Marshal.Release(pvd);   // GetService 给的引用已被 RCW 接管
                            int h1 = vdc.SetVideoWindow(hwnd); Log += " evr_setwin=0x" + h1.ToString("X8");
                            int h2 = vdc.SetAspectRatioMode(1); Log += " evr_ar=0x" + h2.ToString("X8");
                            MRECT rc0 = new MRECT(); rc0.left = 0; rc0.top = 0; rc0.right = w; rc0.bottom = h;
                            int h3 = vdc.SetVideoPosition(IntPtr.Zero, ref rc0); Log += " evr_pos=0x" + h3.ToString("X8");
                            evrDisplay = vdc; keep.Add(vdc);
                        }
                    }
                }
                catch (Exception ex) { Log += " evr_display_err:" + ex.Message; }
            }            else
            {
                hr = vw.put_Owner(hwnd);
                Log += " put_Owner=0x" + hr.ToString("X8");
                vw.put_WindowStyle((WindowStyle)(0x40000000 | 0x04000000 | 0x02000000));
                vw.put_Visible(OABool.True);
                vw.SetWindowPosition(0, 0, w, h);
                try { bv = graph as IBasicVideo; } catch { bv = null; }
            }
            try
            {
                int di = ChooseDefaultSub();
                if (Environment.GetEnvironmentVariable("PV_NOSUB") == "1") { di = -1; PicVaultSub.SubDiag.W("open: PV_NOSUB=1 skip subtitle"); }
                PicVaultSub.SubDiag.W("open: before connectSub di=" + di);
                if (di >= 0) { if (!ConnectSub(di)) subCurrent = -1; }
                else subCurrent = -1;
                Log += " subtracks=" + SubTracks.Count + " sub_cur=" + subCurrent;
            }
            catch (Exception ex) { Log += " sub_init_err:" + ex.Message; }
            PicVaultSub.SubDiag.W("open: before run");
            hr = mc.Run();
            Log += " run=0x" + hr.ToString("X8");
            PicVaultSub.SubDiag.W("open: after run hr=0x" + hr.ToString("X8"));
            _t += " run=" + _sw.ElapsedMilliseconds;
            Log += " |" + _t;
            return true;
        }
        catch (Exception ex)
        {
            Log = "EXCEPTION: " + ex;
            return false;
        }
    }
    /* 轻量探测：只建「源 + splitter」两级图并连起来（不接解码器、不建渲染器、不 Run，不解码、不占 GPU），
     * 读容器时长 + splitter 视频输出引脚上报的宽高。毫秒级。
     * 前端拿到宽高比后先按真实比例放占位卡，缩略图在后台由主进程慢慢抓。 */
    public static string LastProbeLog = "";
    public static double LastProbeRatio = 0;
    public static bool Probe(string file, out int w, out int h, out double durSec)
    {
        w = 0; h = 0; durSec = 0; LastProbeRatio = 0;
        bool ok = false;
        int pw = 0, ph = 0; double pd = 0;
        Thread t = new Thread(delegate ()
        {
            try { ok = ProbeOnSta(file, out pw, out ph, out pd); } catch { ok = false; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        t.Join();
        w = pw; h = ph; durSec = pd;
        return ok;
    }
    static bool ProbeOnSta(string file, out int w, out int h, out double durSec)
    {
        w = 0; h = 0; durSec = 0;
        IFilterGraph2 g = null;
        List<object> keep = new List<object>();
        try
        {
            g = (IFilterGraph2)new FilterGraph();
            IBaseFilter src;
            int hr = g.AddSourceFilter(file, null, out src);
            if (hr < 0) return false;
            keep.Add(src);
            IPin[] souts = Pins(src, PinDirection.Output);
            if (souts.Length == 0) return false;
            keep.Add(souts[0]);
            IBaseFilter splitter = null;
            foreach (string[] s in Splitters)
            {
                try
                {
                    IBaseFilter f = NewFilter(s[0], s[1]);
                    hr = g.AddFilter(f, s[2]);
                    if (hr < 0) { Marshal.FinalReleaseComObject(f); continue; }
                    IPin[] ins = Pins(f, PinDirection.Input);
                    if (ins.Length == 0) { g.RemoveFilter(f); Marshal.FinalReleaseComObject(f); continue; }
                    hr = g.ConnectDirect(souts[0], ins[0], null);
                    if (hr >= 0) { splitter = f; keep.Add(f); keep.Add(ins[0]); break; }
                    g.RemoveFilter(f);
                    Marshal.FinalReleaseComObject(f);
                }
                catch { }
            }
            if (splitter == null) return false;
            try
            {
                IMediaSeeking ms = g as IMediaSeeking;
                long d;
                if (ms != null && ms.GetDuration(out d) >= 0 && d > 0) durSec = d / 1e7;
            }
            catch { }
            IPin[] outs = Pins(splitter, PinDirection.Output);
            string plog = "outs=" + outs.Length;
            for (int i = 0; i < outs.Length && w <= 0; i++)
            {
                try
                {
                    IEnumMediaTypes em; int ehr = outs[i].EnumMediaTypes(out em);
                    if (ehr < 0 || em == null) continue;
                    AMMediaType[] mas = new AMMediaType[1];
                    int guard = 0;
                    while (guard++ < 64 && em.Next(1, mas, IntPtr.Zero) == 0 && mas[0] != null)
                    {
                        AMMediaType mt = mas[0];
                        if (mt.majorType != MediaType.Video || mt.formatPtr == IntPtr.Zero || mt.formatSize < 64) continue;
                        // 格式块都以 BITMAPINFOHEADER 描述画面：VideoInfo(VIDEOINFOHEADER 40 字节，BITMAPINFOHEADER 在 +40)
                        // 或 VideoInfo2 / MPEG2Video(VIDEOINFOHEADER2 72 字节，BITMAPINFOHEADER 在 +72)。
                        // biWidth = BITMAPINFOHEADER +4，biHeight = +8；VIDEOINFOHEADER2 的显示宽高比在 +56 / +60。
                        int baseOff = -1; bool vih2 = false;
                        if (mt.formatType == FormatType.VideoInfo) baseOff = 40;
                        else if (mt.formatType == FormatType.VideoInfo2 || mt.formatType == new Guid("e06d80e3-db46-11cf-b4d1-00805f6cbbea")) { baseOff = 72; vih2 = true; }
                        if (baseOff < 0 || mt.formatSize < baseOff + 16) continue;
                        int bw = Marshal.ReadInt32(mt.formatPtr, baseOff + 4);
                        int bh = Math.Abs(Marshal.ReadInt32(mt.formatPtr, baseOff + 8));
                        plog += " bw=" + bw + " bh=" + bh;
                        if (vih2)
                        {
                            // 显示宽高比（变形视频的 coded 尺寸可能不是显示比例）
                            int ax = Marshal.ReadInt32(mt.formatPtr, 56), ay = Marshal.ReadInt32(mt.formatPtr, 60);
                            plog += " ax=" + ax + " ay=" + ay;
                            if (ax > 0 && ay > 0 && ax != ay && bw > 0) { LastProbeRatio = (double)ay / ax; }
                        }
                        if (bw > 0 && bh > 0) { w = bw; h = bh; break; }
                    }
                }
                catch (Exception ex) { plog += " EXC:" + ex.Message; }
            }
            LastProbeLog = plog;
            return (w > 0 && h > 0) || durSec > 0;
        }
        finally
        {
            for (int i = keep.Count - 1; i >= 0; i--) { try { Marshal.FinalReleaseComObject(keep[i]); } catch { } }
            try { if (g != null) Marshal.FinalReleaseComObject(g); } catch { }
        }
    }
    public void Resize(int w, int h) { try { if (evrDisplay != null && w > 0 && h > 0) { MRECT rc = new MRECT(); rc.right = w; rc.bottom = h; evrDisplay.SetVideoPosition(IntPtr.Zero, ref rc); } else if (evrVw != null) evrVw.SetWindowPosition(0, 0, w, h); else if (vw != null && w > 0 && h > 0) vw.SetWindowPosition(0, 0, w, h); } catch { } }
    public void Play() { try { mc.Run(); } catch { } }
    public void Pause() { try { mc.Pause(); } catch { } }
    public void StopPlay() { try { mc.Stop(); } catch { } }
    public long Duration() { try { long d; ms.GetDuration(out d); return d; } catch { return 0; } }
    public long Position() { try { long p; ms.GetCurrentPosition(out p); return p; } catch { return 0; } }
    // 取走滤镜图里排队的事件；遇到 EC_COMPLETE（播放到结尾）返回 true
    public bool TakeCompleted()
    {
        bool done = false;
        try
        {
            IMediaEventEx ev = graph as IMediaEventEx;
            if (ev == null) return false;
            EventCode code; IntPtr p1, p2;
            while (ev.GetEvent(out code, out p1, out p2, 0) == 0)
            {
                if (code == EventCode.Complete) done = true;
                ev.FreeEventParams(code, p1, p2);
            }
        }
        catch { }
        return done;
    }
    public void Seek(long pos) { try { ms.SetPositions(new DsLong(pos), AMSeekingSeekingFlags.AbsolutePositioning, null, AMSeekingSeekingFlags.NoPositioning); } catch { } }
    public int SetVolume(int v) { try { return ba.put_Volume(v); } catch { return -1; } }
    public int GetVolume() { try { int v; ba.get_Volume(out v); return v; } catch { return -1; } }
    /* 查询 EVR 协商出的原始视频尺寸（用于把渲染目标设成同比例，抓帧不带黑边） */
    public void GetNativeSize(out int w, out int h)
    {
        w = 0; h = 0;
        try
        {
            if (evrDisplay == null) return;
            IntPtr a = Marshal.AllocHGlobal(8), b = Marshal.AllocHGlobal(8);
            try
            {
                for (int i = 0; i < 8; i++) { Marshal.WriteByte(a, i, 0); Marshal.WriteByte(b, i, 0); }
                int hr = evrDisplay.GetNativeVideoSize(a, b);
                if (hr >= 0) { w = Marshal.ReadInt32(a, 0); h = Marshal.ReadInt32(a, 4); }
            }
            finally { Marshal.FreeHGlobal(a); Marshal.FreeHGlobal(b); }
        }
        catch { }
    }
    /* DIB（BIMTAPINFOHEADER 在 hdr，像素在 pix）→ 缩放为最长边 maxSide 的 JPEG。
     * lum = 平均亮度（0-255）；variance = 亮度方差；vw/vh = 原始帧尺寸。 */
    byte[] DibToJpeg(IntPtr hdr, IntPtr pix, int avail, int maxSide, out double lum, out double variance, out int vw, out int vh)
    {
        lum = 0; variance = 0; vw = 0; vh = 0;
        int biSize = Marshal.ReadInt32(hdr, 0);
        int bw = Marshal.ReadInt32(hdr, 4);
        int bh = Marshal.ReadInt32(hdr, 8);
        int bits = (int)Marshal.ReadInt16(hdr, 14);
        int comp = Marshal.ReadInt32(hdr, 16);
        bool topDown = bh < 0; int height = Math.Abs(bh);
        if (biSize < 40 || bw <= 0 || height <= 0 || (bits != 24 && bits != 32)) { Log += " dib_bad w=" + bw + " h=" + bh + " bits=" + bits + " comp=" + comp; return null; }
        int stride = ((bw * bits + 31) / 32) * 4;
        long need = (long)stride * height;
        if (avail > 0 && need > avail) { Log += " dib_short need=" + need + " avail=" + avail; return null; }
        PixelFormat fmt = bits == 32 ? PixelFormat.Format32bppRgb : PixelFormat.Format24bppRgb;
        Bitmap mem = new Bitmap(bw, height, stride, fmt, pix);
        Bitmap src = mem.Clone(new Rectangle(0, 0, bw, height), fmt);
        mem.Dispose();
        try
        {
            if (!topDown) src.RotateFlip(RotateFlipType.RotateNoneFlipY);
            // 平均亮度/方差：采样网格
            int sx = Math.Max(1, bw / 32), sy = Math.Max(1, height / 32);
            double sum = 0, sq = 0; int n = 0;
            for (int y = 0; y < height; y += sy)
                for (int x = 0; x < bw; x += sx)
                {
                    Color c = src.GetPixel(x, y);
                    double l = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                    sum += l; sq += l * l; n++;
                }
            lum = n > 0 ? sum / n : 0;
            variance = n > 0 ? Math.Max(0, sq / n - lum * lum) : 0;
            vw = bw; vh = height;
            double s = Math.Min(1.0, (double)maxSide / Math.Max(bw, height));
            int ow = Math.Max(1, (int)Math.Round(bw * s)), oh = Math.Max(1, (int)Math.Round(height * s));
            using (Bitmap dst = new Bitmap(ow, oh))
            {
                using (Graphics g = Graphics.FromImage(dst))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.DrawImage(src, 0, 0, ow, oh);
                }
                using (MemoryStream msout = new MemoryStream())
                {
                    ImageCodecInfo jc = null;
                    foreach (ImageCodecInfo ci in ImageCodecInfo.GetImageEncoders()) if (ci.MimeType == "image/jpeg") { jc = ci; break; }
                    EncoderParameters ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 72L);
                    if (jc != null) dst.Save(msout, jc, ep); else dst.Save(msout, ImageFormat.Jpeg);
                    return msout.ToArray();
                }
            }
        }
        finally { src.Dispose(); }
    }
    /* 抓一帧：EVR 走 IMFVideoDisplayControl.GetCurrentImage（GPU 解码/渲染后回读），
     * 老 Video Renderer 走 IBasicVideo.GetCurrentImage。失败返回 null。 */
    public byte[] GrabJpeg(int maxSide, out double lum, out double variance, out int vw, out int vh)
    {
        lum = 0; variance = 0; vw = 0; vh = 0;
        if (evrDisplay != null)
        {
            IntPtr hdr = Marshal.AllocCoTaskMem(64);
            try
            {
                for (int i = 0; i < 64; i++) Marshal.WriteByte(hdr, i, 0);
                Marshal.WriteInt32(hdr, 0, 40);
                IntPtr pd = IntPtr.Zero; uint cb = 0;
                int he = evrDisplay.GetCurrentImage(hdr, out pd, out cb, IntPtr.Zero);
                if (he < 0 || pd == IntPtr.Zero || cb == 0) { Log += " evr_gci=0x" + he.ToString("X8") + " cb=" + cb; return null; }
                try
                {
                    if (cb >= 40 && Marshal.ReadInt32(pd, 0) == 40 && Marshal.ReadInt32(pd, 4) > 0 && Marshal.ReadInt32(pd, 8) != 0)
                        return DibToJpeg(pd, new IntPtr(pd.ToInt64() + 40), (int)cb - 40, maxSide, out lum, out variance, out vw, out vh);
                    return DibToJpeg(hdr, pd, (int)cb, maxSide, out lum, out variance, out vw, out vh);
                }
                finally { Marshal.FreeCoTaskMem(pd); }
            }
            catch (Exception ex) { Log += " evr_grab_err:" + ex.Message; return null; }
            finally { Marshal.FreeCoTaskMem(hdr); }
        }
        if (bv == null) return null;
        try
        {
            int sz = 0;
            int hr = bv.GetCurrentImage(ref sz, IntPtr.Zero);
            if (sz <= 0) { Log += " gci1=0x" + hr.ToString("X8") + " sz=0"; return null; }
            IntPtr p = Marshal.AllocCoTaskMem(sz);
            try
            {
                hr = bv.GetCurrentImage(ref sz, p);
                if (hr < 0) { Log += " gci2=0x" + hr.ToString("X8"); return null; }
                return DibToJpeg(p, new IntPtr(p.ToInt64() + 40), sz - 40, maxSide, out lum, out variance, out vw, out vh);
            }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        catch (Exception ex) { Log += " grab_err:" + ex.Message; return null; }
    }
    public void Dispose()
    {
        if (released) return;
        released = true;
        // 先停图、隐藏画面；不要 put_Owner(0)（那会把渲染器窗口变成独立顶层窗残留），
        // 而是把所有 RCW 确定性释放，让渲染器连同它创建的子窗口一起销毁。
        try { if (mc != null) mc.Stop(); } catch { }
        try { if (vw != null) vw.put_Visible(OABool.False); } catch { }
        for (int i = keep.Count - 1; i >= 0; i--)
        {
            try { Marshal.FinalReleaseComObject(keep[i]); } catch { }
        }
        keep.Clear();
        // graph 的各个接口转换也是独立的 RCW，之前只释放了 graph 本体，mc/ms/ba/vw/bv 一直挂着引用
        try { if (mc != null) Marshal.FinalReleaseComObject(mc); } catch { }
        try { if (ms != null) Marshal.FinalReleaseComObject(ms); } catch { }
        try { if (ba != null) Marshal.FinalReleaseComObject(ba); } catch { }
        try { if (vw != null) Marshal.FinalReleaseComObject(vw); } catch { }
        try { if (bv != null) Marshal.FinalReleaseComObject(bv); } catch { }
        try { if (graph != null) Marshal.FinalReleaseComObject(graph); } catch { }
        graph = null; mc = null; ms = null; ba = null; vw = null; bv = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
}

/* 宿主侧视频抓帧：用 MPC-BE 的 DirectShow 组件（splitter + MPCVideoDec + 老 Video Renderer）
 * 在专用 STA 线程的隐藏窗里解码并 GetCurrentImage 取帧，生成缩略图文件 + 元数据。
 * 不再经过 WebView2 的 <video>（那条路会触发宿主 SEHException 崩溃）。 */
public static class MpcVideoThumb
{
    static readonly object gate = new object();
    public static bool Generate(string file, string jpgPath, string metaPath)
    {
        bool ok = false;
        lock (gate)
        {
            Thread t = new Thread(delegate ()
            {
                try { ok = GenerateOnSta(file, jpgPath, metaPath); } catch { ok = false; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join();
        }
        return ok;
    }
    static void Pump(int ms)
    {
        int t0 = Environment.TickCount;
        while (Environment.TickCount - t0 < ms)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }
    public static string LastLog = "";
    static bool GenerateOnSta(string file, string jpgPath, string metaPath)
    {
        // 先走 EVR（GPU 解码/渲染后回读），失败再回退到老 Video Renderer（软解）
        bool forceLegacy = Environment.GetEnvironmentVariable("PV_VTHUMB_LEGACY") == "1";
        string log1 = "";
        if (!forceLegacy && GenerateMode(file, jpgPath, metaPath, true, out log1)) { LastLog = "EVR[" + log1 + "]"; return true; }
        string log2 = "";
        bool ok = GenerateMode(file, jpgPath, metaPath, false, out log2);
        LastLog = "EVR[" + log1 + "] LEGACY[" + log2 + "]";
        return ok;
    }
    static bool GenerateMode(string file, string jpgPath, string metaPath, bool useEvr, out string log)
    {
        log = "";
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        string tm = "";
        Form host = new Form();
        host.StartPosition = FormStartPosition.Manual;
        host.Location = new Point(-32000, -32000);
        host.FormBorderStyle = FormBorderStyle.None;
        host.ShowInTaskbar = false;
        // EVR 渲染目标越小，GPU 的混合/缩放/呈现/回读开销越低；缩略图最长边 560 已够用，取 480
        const int EvrMaxSide = 480;
        int initW = useEvr ? EvrMaxSide : 64, initH = useEvr ? EvrMaxSide * 9 / 16 : 64;
        host.Width = initW; host.Height = initH;
        host.Show();
        Pump(8);
        tm += " show=" + sw.ElapsedMilliseconds;
        MpcGraphPlayer p = new MpcGraphPlayer();
        try
        {
            bool opened = p.Open(file, host.Handle, initW, initH, useEvr, false);
            if (!opened) { log = "open_fail:" + p.Log; return false; }
            tm += " open=" + sw.ElapsedMilliseconds;
            if (useEvr)
            {
                // 等 EVR 协商出原始视频尺寸，把隐藏窗与渲染目标设成同比例，抓到的帧不带字母黑边
                int nw = 0, nh = 0;
                for (int i = 0; i < 120; i++) { Pump(8); p.GetNativeSize(out nw, out nh); if (nw > 0 && nh > 0) break; }
                tm += " nat=" + sw.ElapsedMilliseconds;
                p.Log += " native=" + nw + "x" + nh;
                if (nw > 0 && nh > 0)
                {
                    int dw, dh;
                    if (nw >= nh) { dw = EvrMaxSide; dh = (int)Math.Round((double)EvrMaxSide * nh / nw); }
                    else { dh = EvrMaxSide; dw = (int)Math.Round((double)EvrMaxSide * nw / nh); }
                    if (dw > EvrMaxSide) dw = EvrMaxSide; if (dh > EvrMaxSide) dh = EvrMaxSide;
                    if (dw < 16) dw = 16; if (dh < 16) dh = 16;
                    host.ClientSize = new Size(dw, dh);
                    p.Resize(dw, dh);
                    Pump(10);
                    tm += " rsz=" + sw.ElapsedMilliseconds;
                }
            }
            long dur = p.Duration(); // 100ns
            double ds = dur > 0 ? dur / 1e7 : 0;
            // 固定只取「时长的 5%」那一帧：不再尝试多个时间点，也不再为黑帧/纯色帧重试
            long target = 0;
            if (ds > 0.2) { target = (long)(ds * 0.05 * 1e7); if (target > dur - 1e6) target = 0; }
            if (target > 0) p.Seek(target);
            // 等待位置推进到目标附近（首帧/跳帧需要时间）
            long aw = sw.ElapsedMilliseconds;
            int t0 = Environment.TickCount; int waitMax = target > 0 ? 2500 : 800;
            while (Environment.TickCount - t0 < waitMax)
            {
                Application.DoEvents();
                if (target == 0) { if (Environment.TickCount - t0 > 300) break; }
                else { long pos = p.Position(); if (pos >= target - 100000) break; }
                Thread.Sleep(5);
            }
            tm += " wait=" + (sw.ElapsedMilliseconds - aw);
            long ag = sw.ElapsedMilliseconds;
            Pump(10);
            double lum, variance; int vw, vh;
            byte[] jpg = p.GrabJpeg(560, out lum, out variance, out vw, out vh);
            if (jpg == null && useEvr)
            {
                // 刚 seek 完时首帧可能还没送到 EVR（GetCurrentImage 返回 MF_E_INVALIDREQUEST），稍等重试几次
                // （实测正常文件 1~3 次重试就能拿到）；连续 12 次（约 0.5 秒）都拿不到说明这个文件 EVR 抓不了图
                // （如老 AVI），立刻放弃 EVR 回退软解
                for (int rty = 0; rty < 12 && jpg == null; rty++) { Pump(40); jpg = p.GrabJpeg(560, out lum, out variance, out vw, out vh); }
                if (jpg == null) tm += " evr_abort";
            }
            tm += " grab=" + (sw.ElapsedMilliseconds - ag);
            if (jpg == null || jpg.Length == 0) { log = p.Log + " best=null |" + tm; return false; }
            File.WriteAllBytes(jpgPath, jpg);
            string meta = "{\"dur\":" + ds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"w\":" + vw + ",\"h\":" + vh
                + ",\"ratio\":" + (vw > 0 ? ((double)vh / vw).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : "0") + "}";
            File.WriteAllText(metaPath, meta, System.Text.Encoding.UTF8);
            tm += " total=" + sw.ElapsedMilliseconds;
            log = p.Log + " |" + tm;
            return true;
        }
        finally
        {
            try { p.Dispose(); } catch { }
            try { host.Close(); host.Dispose(); } catch { }
        }
    }
}
