// PicVault · 本地图片库 —— 视频播放栏（参考 B 站网页端播放器：底部黑色渐变 + 顶部细进度线 + 白色图标按钮）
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
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

/* 整条栏是一个分层弹出窗口（WS_EX_LAYERED + WS_EX_NOACTIVATE + WS_EX_TOOLWINDOW，Owner = 主窗口），
 * 用 32 位预乘 ARGB 位图 + UpdateLayeredWindow 绘制：底边纯黑，向上到进度线高度渐变为完全透明，
 * 浮在 EVR 视频画面底部之上（不占视频区域）；NOACTIVATE 保证点击它不抢主窗口焦点（空格等快捷键仍生效）。
 * 控件从左到右：上一个视频(|◀) · 播放/暂停 · 下一个视频(▶|) · 当前时间 / 总时长 …… 右侧：字幕名字 · 音量（喇叭） · 全屏切换。
 * 进度条：贴满整宽的细线（B 站样式），悬停/拖动时变粗并出现圆点，松手才真正跳转。 */
public class VideoControlBar : Form
{
    public const int BarH = 64;
    const int PY = 11;      // 进度线中心 y
    const int CY = 40;      // 控件行中心 y
    const int BTN = 32;     // 按钮热区边长
    const int CX_PREV = 24, CX_PLAY = 60, CX_NEXT = 96;
    const int TIME_X = 122;

    // ---------- 状态 ----------
    long durTicks = 0, posTicks = 0;
    bool pauseGlyph = true;     // true = 显示暂停图标（正在播放）；false = 显示播放三角（已暂停/播完）
    bool fullOn = false;
    int vol = 100;              // 软件内音量 0~100（默认 100 = 0 dB 原声）
    bool volOpen = false;       // 音量面板正展开时按钮保持高亮
    string subText = "";
    bool subEnabled = false;
    int hot = -1; bool down = false; int downIdx = -1;
    bool dragging = false; double dragFrac = 0;
    long pendSeek = -1; DateTime pendSeekAt = DateTime.MinValue;   // 刚发出跳转：等播放器位置追上来之前忽略旧的回报，避免进度条回跳一下

    // ---------- 布局 ----------
    Rectangle rPrev, rPlay, rNext, rSub, rFull, rVol, rSeek;

    // ---------- 绘制资源 ----------
    Bitmap buf; int bw, bh;
    readonly Font fTime, fSub;
    readonly StringFormat sfCenter, sfTypo;

    public static Action<string> Diag = null;
    static int dbgN = 0;
    static void Dbg(string s) { dbgN++; if (DbgOn) { try { if (Diag != null) Diag("vbar " + s); } catch { } } }
    public static bool DbgOn = false;
    public event Action PrevClicked;
    public event Action PlayPauseClicked;
    public event Action NextClicked;
    public event Action SubClicked;
    public event Action FullClicked;
    public event Action VolumeClicked;
    public event Action<long> SeekRequested;

    public VideoControlBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimizeBox = false; MaximizeBox = false;
        Text = "";
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        TabStop = false;
        fTime = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
        fSub = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        sfCenter = new StringFormat();
        sfCenter.Alignment = StringAlignment.Center;
        sfCenter.LineAlignment = StringAlignment.Center;
        sfCenter.FormatFlags = StringFormatFlags.NoWrap;
        sfTypo = (StringFormat)StringFormat.GenericTypographic.Clone();
        sfTypo.FormatFlags = sfTypo.FormatFlags | StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 /* WS_EX_LAYERED */ | 0x08000000 /* WS_EX_NOACTIVATE */ | 0x00000080 /* WS_EX_TOOLWINDOW */;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override void OnPaintBackground(PaintEventArgs pevent) { }
    protected override void OnPaint(PaintEventArgs e) { }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Dbg("OnHandleCreated vis=" + Visible); Render(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Render(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); Dbg("OnVisibleChanged vis=" + Visible + " hwndCreated=" + IsHandleCreated); if (Visible && IsHandleCreated) Render(); }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { if (buf != null) buf.Dispose(); } catch { } try { fTime.Dispose(); fSub.Dispose(); sfCenter.Dispose(); sfTypo.Dispose(); } catch { } }
        base.Dispose(disposing);
    }

    // ---------- 属性 ----------
    public long DurationTicks { get { return durTicks; } set { if (durTicks != value) { durTicks = value; Render(); } } }
    public long PositionTicks
    {
        get { return posTicks; }
        set
        {
            if (pendSeek >= 0)
            {
                double ms = (DateTime.Now - pendSeekAt).TotalMilliseconds;
                if (Math.Abs(value - pendSeek) > 1500000L && ms < 600) return;   // 跳转生效前播放器仍回报旧位置：丢弃
                pendSeek = -1;
            }
            if (posTicks != value) { posTicks = value; if (!dragging) Render(); }
        }
    }
    /* 跳转（拖进度条松手 / 键盘快进快退）后立即把进度与时间显示定在目标位置，不经过“先回退到旧位置再跳过去”的一帧 */
    public void PreviewSeek(long target)
    {
        if (target < 0) target = 0;
        posTicks = target; pendSeek = target; pendSeekAt = DateTime.Now;
        dragging = false;
        Render();
    }
    public void CancelPendingSeek() { pendSeek = -1; }
    public bool PauseGlyph { get { return pauseGlyph; } set { if (pauseGlyph != value) { pauseGlyph = value; Render(); } } }
    public bool FullscreenOn { get { return fullOn; } set { if (fullOn != value) { fullOn = value; Render(); } } }
    public bool SubtitleEnabled { get { return subEnabled; } set { if (subEnabled != value) { subEnabled = value; hot = -1; Render(); } } }
    public string SubtitleText { get { return subText; } set { string v = value ?? ""; if (subText != v) { subText = v; Render(); } } }
    public int VolumePercent { get { return vol; } set { int v = value; if (v < 0) v = 0; if (v > 100) v = 100; if (vol != v) { vol = v; Render(); } } }
    public bool VolumePanelOpen { get { return volOpen; } set { if (volOpen != value) { volOpen = value; Render(); } } }
    public Rectangle SubButtonRect { get { DoLayout(); return rSub; } }
    public Rectangle VolButtonRect { get { DoLayout(); return rVol; } }
    public bool IsDragging { get { return dragging; } }

    // ---------- 布局 ----------
    void DoLayout()
    {
        int w = Width;
        rPrev = new Rectangle(CX_PREV - BTN / 2, CY - BTN / 2, BTN, BTN);
        rPlay = new Rectangle(CX_PLAY - BTN / 2, CY - BTN / 2, BTN, BTN);
        rNext = new Rectangle(CX_NEXT - BTN / 2, CY - BTN / 2, BTN, BTN);
        rFull = new Rectangle(w - 8 - BTN, CY - BTN / 2, BTN, BTN);
        rVol = new Rectangle(rFull.X - 4 - BTN, CY - BTN / 2, BTN, BTN);
        int tw = 0;
        if (subText.Length > 0) tw = TextRenderer.MeasureText(subText, fSub, new Size(800, 40), TextFormatFlags.NoPadding).Width;
        tw = Math.Max(28, tw + 22);
        rSub = new Rectangle(rVol.X - 4 - tw, CY - 16, tw, 32);
        rSeek = new Rectangle(0, 0, w, 26);
    }

    int HitTest(Point p)
    {
        if (rPrev.Contains(p)) return 0;
        if (rPlay.Contains(p)) return 1;
        if (rNext.Contains(p)) return 2;
        if (rSub.Contains(p)) return subEnabled ? 3 : -1;
        if (rFull.Contains(p)) return 4;
        if (rVol.Contains(p)) return 6;
        if (rSeek.Contains(p)) return 5;
        return -1;
    }
    double FracAt(int x)
    {
        double f = (double)x / Math.Max(1, Width);
        if (f < 0) f = 0; if (f > 1) f = 1;
        return f;
    }

    // ---------- 鼠标 ----------
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging) { double f = FracAt(e.X); if (Math.Abs(f - dragFrac) > 0.00001) { dragFrac = f; Render(); } return; }
        int h = HitTest(e.Location);
        if (h != hot) { hot = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Render(); }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (dragging || down) return;
        if (hot != -1) { hot = -1; Cursor = Cursors.Default; Render(); }
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int h = HitTest(e.Location);
        if (h == 5) { dragging = true; dragFrac = FracAt(e.X); Capture = true; Render(); return; }
        if (h >= 0) { down = true; downIdx = h; Capture = true; Render(); }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        if (dragging)
        {
            double f = dragFrac;
            dragging = false;
            Capture = false;
            long target = durTicks > 0 ? (long)(durTicks * f) : -1;
            if (target >= 0) { posTicks = target; pendSeek = target; pendSeekAt = DateTime.Now; }
            Render();
            if (target >= 0) { Action<long> ev = SeekRequested; if (ev != null) ev(target); }
            return;
        }
        if (down)
        {
            int idx = downIdx;
            bool same = HitTest(e.Location) == idx;
            down = false; downIdx = -1;
            Capture = false;
            Render();
            if (same) Fire(idx);
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && (dragging || down)) { dragging = false; down = false; downIdx = -1; hot = HitTest(PointToClient(Cursor.Position)); Render(); }
    }
    void Fire(int idx)
    {
        if (idx == 0) { Action a = PrevClicked; if (a != null) a(); }
        else if (idx == 1) { Action a = PlayPauseClicked; if (a != null) a(); }
        else if (idx == 2) { Action a = NextClicked; if (a != null) a(); }
        else if (idx == 3) { Action a = SubClicked; if (a != null) a(); }
        else if (idx == 4) { Action a = FullClicked; if (a != null) a(); }
        else if (idx == 6) { Action a = VolumeClicked; if (a != null) a(); }
    }

    // ---------- 绘制辅助 ----------
    static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
    {
        GraphicsPath p = new GraphicsPath();
        float d = r * 2f;
        if (d > w) d = w;
        if (d > h) d = h;
        if (d <= 1f) { p.AddRectangle(new RectangleF(x, y, w, h)); return p; }
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
    static void FillRound(Graphics g, float x, float y, float w, float h, float r, Brush b)
    {
        using (GraphicsPath p = RoundRect(x, y, w, h, r)) g.FillPath(b, p);
    }
    static string Fmt(long ms)
    {
        if (ms < 0) ms = 0;
        long s = ms / 1000; long hh = s / 3600, mm = (s % 3600) / 60, ss = s % 60;
        return (hh > 0 ? hh.ToString("00") + ":" : "") + mm.ToString("00") + ":" + ss.ToString("00");
    }

    // ---------- 渲染 ----------
    void Render()
    {
        if (!IsHandleCreated || IsDisposed) return;
        int w = Width, h = Height;
        if (w < 40 || h < 8) return;
        DoLayout();
        if (buf == null || bw != w || bh != h)
        {
            if (buf != null) buf.Dispose();
            buf = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            bw = w; bh = h;
        }
        using (Graphics g = Graphics.FromImage(buf))
        {
            // 整块用 alpha=1 打底：分层窗口按像素 alpha 命中测试，alpha=0 会让点击穿透到视频画面（单击视频=暂停）导致进度条点不到
            g.Clear(Color.FromArgb(1, 0, 0, 0));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            DrawGradient(g, w, h);
            DrawSeek(g, w);
            DrawTime(g, w);
            DrawSub(g);
            DrawIconButton(g, 0, rPrev);
            DrawIconButton(g, 1, rPlay);
            DrawIconButton(g, 2, rNext);
            DrawIconButton(g, 6, rVol);
            DrawIconButton(g, 4, rFull);
        }
        PushLayered();
    }

    void DrawGradient(Graphics g, int w, int h)
    {
        int top = PY;
        if (h <= top + 1) return;
        using (LinearGradientBrush lg = new LinearGradientBrush(new Point(0, top), new Point(0, h + 1), Color.FromArgb(1, 0, 0, 0), Color.FromArgb(255, 0, 0, 0)))
            g.FillRectangle(lg, 0, top, w, h - top);
    }

    void DrawSeek(Graphics g, int w)
    {
        bool hv = dragging || hot == 5;
        float t = hv ? 5f : 3f;
        double frac = 0;
        if (durTicks > 0) frac = dragging ? dragFrac : (double)posTicks / durTicks;
        if (frac < 0) frac = 0; if (frac > 1) frac = 1;
        float fw = (float)(w * frac);
        using (SolidBrush bg = new SolidBrush(Color.FromArgb(58, 255, 255, 255)))
            g.FillRectangle(bg, 0, PY - t / 2f, w, t);
        if (fw > 0.4f)
            using (SolidBrush fg = new SolidBrush(Color.FromArgb(246, 255, 255, 255)))
                g.FillRectangle(fg, 0, PY - t / 2f, fw, t);
        if (hv && durTicks > 0)
        {
            float r = 5.5f;
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(255, 255, 255, 255)))
                g.FillEllipse(tb, fw - r, PY - r, r * 2f, r * 2f);
        }
    }

    void DrawTime(Graphics g, int w)
    {
        long d = durTicks;
        long cur = (dragging && d > 0) ? (long)(d * dragFrac) : posTicks;
        if (cur < 0) cur = 0;
        string a = d > 0 ? Fmt(cur / 10000) : "00:00";
        string b = d > 0 ? Fmt(d / 10000) : "--:--";
        float hgt = fTime.GetHeight(g);
        float y = CY - hgt / 2f - 0.5f;
        float x = TIME_X;
        using (SolidBrush sb1 = new SolidBrush(Color.FromArgb(246, 255, 255, 255)))
            g.DrawString(a, fTime, sb1, x, y, sfTypo);
        float wa = g.MeasureString(a, fTime, 1000, sfTypo).Width;
        using (SolidBrush sb2 = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
        {
            float ws = g.MeasureString(" / ", fTime, 1000, sfTypo).Width;
            g.DrawString(" / " + b, fTime, sb2, x + wa, y, sfTypo);
        }
    }

    void DrawSub(Graphics g)
    {
        if (subText.Length == 0) return;
        bool press = down && downIdx == 3;
        if (subEnabled && (hot == 3 || press))
        {
            using (GraphicsPath p = RoundRect(rSub.X, rSub.Y + 1, rSub.Width, rSub.Height - 2, 15f))
            using (SolidBrush b = new SolidBrush(press ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(30, 255, 255, 255)))
                g.FillPath(b, p);
        }
        int a = !subEnabled ? 78 : (press ? 175 : 246);
        using (SolidBrush sb = new SolidBrush(Color.FromArgb(a, 255, 255, 255)))
            g.DrawString(subText, fSub, sb, new RectangleF(rSub.X, rSub.Y, rSub.Width, rSub.Height), sfCenter);
    }

    void DrawIconButton(Graphics g, int idx, Rectangle r)
    {
        bool hover = hot == idx || (idx == 6 && volOpen);
        bool press = down && downIdx == idx;
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        if (hover || press)
        {
            using (SolidBrush hb = new SolidBrush(press ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(30, 255, 255, 255)))
                g.FillEllipse(hb, cx - 16f, cy - 16f, 32f, 32f);
        }
        int a = press ? 170 : 246;
        float s = press ? 0.84f : 1f;   // 按下时图标略微缩小
        using (SolidBrush sb = new SolidBrush(Color.FromArgb(a, 255, 255, 255)))
        using (Pen pen = new Pen(Color.FromArgb(a, 255, 255, 255), 1.9f))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
            if (idx == 0)
            {
                // 上一个视频：竖线在左，三角指向左（|◀）
                FillRound(g, cx - 9.2f * s, cy - 7f * s, 2.6f * s, 14f * s, 1.2f, sb);
                g.FillPolygon(sb, new PointF[] { new PointF(cx + 8.4f * s, cy - 6.9f * s), new PointF(cx - 3.6f * s, cy), new PointF(cx + 8.4f * s, cy + 6.9f * s) });
            }
            else if (idx == 1)
            {
                if (pauseGlyph)
                {
                    FillRound(g, cx - 6.9f * s, cy - 7f * s, 4.4f * s, 14f * s, 1.5f * s, sb);
                    FillRound(g, cx + 2.5f * s, cy - 7f * s, 4.4f * s, 14f * s, 1.5f * s, sb);
                }
                else
                {
                    g.FillPolygon(sb, new PointF[] { new PointF(cx - 4.6f * s, cy - 7.4f * s), new PointF(cx + 8.2f * s, cy), new PointF(cx - 4.6f * s, cy + 7.4f * s) });
                }
            }
            else if (idx == 2)
            {
                // 下一个视频：三角指向右，竖线在右（▶|）
                g.FillPolygon(sb, new PointF[] { new PointF(cx - 8.4f * s, cy - 6.9f * s), new PointF(cx + 3.6f * s, cy), new PointF(cx - 8.4f * s, cy + 6.9f * s) });
                FillRound(g, cx + 6.6f * s, cy - 7f * s, 2.6f * s, 14f * s, 1.2f, sb);
            }
            else if (idx == 6)
            {
                // 音量喇叭：小矩形 + 喇叭口 + 声波弧线；静音时画 ×，小音量一条弧，大音量两条弧
                FillRound(g, cx - 9.6f * s, cy - 3.2f * s, 5.2f * s, 6.4f * s, 1.2f, sb);
                g.FillPolygon(sb, new PointF[] { new PointF(cx - 5.2f * s, cy - 3.2f * s), new PointF(cx + 0.4f * s, cy - 8.2f * s), new PointF(cx + 0.4f * s, cy + 8.2f * s), new PointF(cx - 5.2f * s, cy + 3.2f * s) });
                if (vol <= 0)
                {
                    g.DrawLine(pen, cx + 4.2f * s, cy - 3.8f * s, cx + 10.4f * s, cy + 3.8f * s);
                    g.DrawLine(pen, cx + 10.4f * s, cy - 3.8f * s, cx + 4.2f * s, cy + 3.8f * s);
                }
                else
                {
                    float r1 = 4.8f * s;
                    g.DrawArc(pen, cx + 1.6f - r1, cy - r1, r1 * 2f, r1 * 2f, -48f, 96f);
                    if (vol >= 55)
                    {
                        float r2 = 9.2f * s;
                        g.DrawArc(pen, cx + 1.6f - r2, cy - r2, r2 * 2f, r2 * 2f, -48f, 96f);
                    }
                }
            }
            else if (idx == 4)
            {
                if (!fullOn)
                {
                    float e = 7.6f * s, m = 2.6f * s;
                    g.DrawLines(pen, new PointF[] { new PointF(cx - e, cy - m), new PointF(cx - e, cy - e), new PointF(cx - m, cy - e) });
                    g.DrawLines(pen, new PointF[] { new PointF(cx + m, cy - e), new PointF(cx + e, cy - e), new PointF(cx + e, cy - m) });
                    g.DrawLines(pen, new PointF[] { new PointF(cx + e, cy + m), new PointF(cx + e, cy + e), new PointF(cx + m, cy + e) });
                    g.DrawLines(pen, new PointF[] { new PointF(cx - m, cy + e), new PointF(cx - e, cy + e), new PointF(cx - e, cy + m) });
                }
                else
                {
                    float e = 8f * s, i0 = 2f * s;
                    float[,] cs = new float[,] { { -1f, -1f }, { 1f, -1f }, { 1f, 1f }, { -1f, 1f } };
                    for (int k = 0; k < 4; k++)
                    {
                        float sx = cs[k, 0], sy = cs[k, 1];
                        float px = cx + sx * i0, py = cy + sy * i0;
                        g.DrawLine(pen, cx + sx * e, cy + sy * e, px, py);
                        g.DrawLine(pen, px, py, px + sx * 4.6f * s, py + sy * 0.8f * s);
                        g.DrawLine(pen, px, py, px + sx * 0.8f * s, py + sy * 4.6f * s);
                    }
                }
            }
        }
    }

    // ---------- 分层窗口推送 ----------
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [StructLayout(LayoutKind.Sequential)] struct POINT32 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE32 { public int CX, CY; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT32 pptDst, ref SIZE32 psize, IntPtr hdcSrc, ref POINT32 pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    void PushLayered()
    {
        if (buf == null || !IsHandleCreated) return;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hBmp = buf.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(memDc, hBmp);
            BLENDFUNCTION bf = new BLENDFUNCTION();
            bf.BlendOp = 0; bf.BlendFlags = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1; // AC_SRC_OVER / AC_SRC_ALPHA
            POINT32 dst = new POINT32(); dst.X = Left; dst.Y = Top; SIZE32 sz = new SIZE32(); sz.CX = bw; sz.CY = bh; POINT32 src = new POINT32(); src.X = 0; src.Y = 0;
            bool ulwOk = UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref bf, 2);
            if (dbgN < 400) Dbg("ulw ok=" + ulwOk + " err=" + Marshal.GetLastWin32Error() + " w=" + bw + " h=" + bh + " vis=" + Visible + " hwnd=" + Handle);
        }
        catch { }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}

/* 非全屏播放时，整个窗口右上角的「退出播放」按钮：半透明黑底 + 白字的圆角胶囊，
 * 与播放栏同为分层弹出窗口（不抢焦点），显示/隐藏由主窗口的 ShowVidBar 同步控制；全屏模式不显示。 */
public class VideoExitButton : Form
{
    public const string BtnText = "退出播放";
    public event Action ExitClicked;

    readonly Font fText;
    readonly StringFormat sf;
    bool hot = false, down = false;
    Bitmap buf; int bw, bh;

    public VideoExitButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimizeBox = false; MaximizeBox = false;
        Text = "";
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        TabStop = false;
        fText = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        sf = new StringFormat();
        sf.Alignment = StringAlignment.Center;
        sf.LineAlignment = StringAlignment.Center;
        sf.FormatFlags = StringFormatFlags.NoWrap;
        int tw = TextRenderer.MeasureText(BtnText, fText, new Size(600, 40), TextFormatFlags.NoPadding).Width;
        Size = new Size(Math.Max(64, tw + 30), 32);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 /* WS_EX_LAYERED */ | 0x08000000 /* WS_EX_NOACTIVATE */ | 0x00000080 /* WS_EX_TOOLWINDOW */;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override void OnPaintBackground(PaintEventArgs pevent) { }
    protected override void OnPaint(PaintEventArgs e) { }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Render(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Render(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible && IsHandleCreated) Render(); }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { if (buf != null) buf.Dispose(); } catch { } try { fText.Dispose(); sf.Dispose(); } catch { } }
        base.Dispose(disposing);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!hot) { hot = true; Cursor = Cursors.Hand; Render(); }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (down) return;
        if (hot) { hot = false; Cursor = Cursors.Default; Render(); }
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        down = true; Capture = true; Render();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !down) return;
        down = false;
        bool inside = ClientRectangle.Contains(e.Location);
        Capture = false;
        hot = inside;
        Render();
        if (inside) { Action a = ExitClicked; if (a != null) a(); }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && down) { down = false; hot = ClientRectangle.Contains(PointToClient(Cursor.Position)); Render(); }
    }

    static GraphicsPath Pill(float x, float y, float w, float h)
    {
        GraphicsPath p = new GraphicsPath();
        float d = h;
        if (d > w) d = w;
        p.AddArc(x, y, d, d, 90, 180);
        p.AddArc(x + w - d, y, d, d, 270, 180);
        p.CloseFigure();
        return p;
    }

    void Render()
    {
        if (!IsHandleCreated || IsDisposed) return;
        int w = Width, h = Height;
        if (w < 16 || h < 8) return;
        if (buf == null || bw != w || bh != h)
        {
            if (buf != null) buf.Dispose();
            buf = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            bw = w; bh = h;
        }
        using (Graphics g = Graphics.FromImage(buf))
        {
            g.Clear(Color.FromArgb(0, 0, 0, 0));      // 圆角外完全透明：点击穿透，不会挡住视频
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int a = down ? 236 : (hot ? 196 : 150);
            using (GraphicsPath p = Pill(0.5f, 0.5f, w - 1f, h - 1f))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(a, 0, 0, 0)))
                g.FillPath(b, p);
            Color ink = Color.FromArgb(down ? 255 : 246, 255, 255, 255);
            using (SolidBrush tb = new SolidBrush(ink))
                g.DrawString(BtnText, fText, tb, new RectangleF(0, 0, w, h), sf);
        }
        PushLayered();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [StructLayout(LayoutKind.Sequential)] struct POINT32 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE32 { public int CX, CY; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT32 pptDst, ref SIZE32 psize, IntPtr hdcSrc, ref POINT32 pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    void PushLayered()
    {
        if (buf == null || !IsHandleCreated) return;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hBmp = buf.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(memDc, hBmp);
            BLENDFUNCTION bf = new BLENDFUNCTION();
            bf.BlendOp = 0; bf.BlendFlags = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
            POINT32 dst = new POINT32(); dst.X = Left; dst.Y = Top; SIZE32 sz = new SIZE32(); sz.CX = bw; sz.CY = bh; POINT32 src = new POINT32(); src.X = 0; src.Y = 0;
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref bf, 2);
        }
        catch { }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}

/* 音量按钮弹出的软件内音量面板：浮在播放栏音量按钮正上方的暗色圆角小浮层（分层窗口，不抢焦点）。
 * 样式与播放栏一致：半透明深色底 + 白图标 + 白色已填充滑杆与圆点 + 百分比数字。
 * 0~100% 表示增益百分比：100% = 0 dB（原声满音量），50% ≈ -6 dB，0% = 静音。 */
public class VideoVolumePopup : Form
{
    public const int PanelW = 296;
    public const int PanelH = 52;
    const int TRACK_X0 = 58, TRACK_X1 = PanelW - 80;
    int vol = 100;
    bool hot = false, down = false;
    public event Action<int> VolumeChanged;
    Bitmap buf; int bw, bh;
    readonly Font fVal;
    readonly StringFormat sfR;

    public VideoVolumePopup()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimizeBox = false; MaximizeBox = false;
        Text = "";
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(18, 20, 28);
        TabStop = false;
        Size = new Size(PanelW, PanelH);
        fVal = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        sfR = new StringFormat();
        sfR.Alignment = StringAlignment.Far;
        sfR.LineAlignment = StringAlignment.Center;
        sfR.FormatFlags = StringFormatFlags.NoWrap;
    }

    public int VolumePercent
    {
        get { return vol; }
        set { int v = Math.Max(0, Math.Min(100, value)); if (vol != v) { vol = v; Render(); } }
    }
    public bool IsDragging { get { return down; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 /* WS_EX_LAYERED */ | 0x08000000 /* WS_EX_NOACTIVATE */ | 0x00000080 /* WS_EX_TOOLWINDOW */;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override void OnPaintBackground(PaintEventArgs pevent) { }
    protected override void OnPaint(PaintEventArgs e) { }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Render(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Render(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible && IsHandleCreated) Render(); }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { if (buf != null) buf.Dispose(); } catch { } try { fVal.Dispose(); sfR.Dispose(); } catch { } }
        base.Dispose(disposing);
    }

    int VolAt(int x)
    {
        double f = (double)(x - TRACK_X0) / (TRACK_X1 - TRACK_X0);
        if (f < 0) f = 0; if (f > 1) f = 1;
        return (int)Math.Round(f * 100.0);
    }
    void SetVol(int v)
    {
        if (v < 0) v = 0; if (v > 100) v = 100;
        if (v == vol) return;
        vol = v;
        Render();
        Action<int> a = VolumeChanged;
        if (a != null) a(vol);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (down) { SetVol(VolAt(e.X)); return; }
        if (!hot) { hot = true; Cursor = Cursors.Hand; Render(); }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hot && !down) { hot = false; Render(); }
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        down = true; Capture = true;
        SetVol(VolAt(e.X));
        Render();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !down) return;
        down = false; Capture = false;
        hot = ClientRectangle.Contains(e.Location);
        Render();
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && down) { down = false; hot = ClientRectangle.Contains(PointToClient(Cursor.Position)); Render(); }
    }

    static GraphicsPath RRect(float x, float y, float w, float h, float r)
    {
        GraphicsPath p = new GraphicsPath();
        float d = r * 2f;
        if (d > w) d = w;
        if (d > h) d = h;
        if (d <= 1f) { p.AddRectangle(new RectangleF(x, y, w, h)); return p; }
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
    static void FillRound(Graphics g, float x, float y, float w, float h, float r, Brush b)
    {
        using (GraphicsPath p = RRect(x, y, w, h, r)) g.FillPath(b, p);
    }

    void Render()
    {
        if (!IsHandleCreated || IsDisposed) return;
        int w = Width, h = Height;
        if (w < 40 || h < 16) return;
        if (buf == null || bw != w || bh != h)
        {
            if (buf != null) buf.Dispose();
            buf = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            bw = w; bh = h;
        }
        using (Graphics g = Graphics.FromImage(buf))
        {
            g.Clear(Color.FromArgb(0, 0, 0, 0));                 // 圆角外透明：点击穿透
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            float cy = h / 2f;
            int fa = (down || hot) ? 250 : 232;
            using (GraphicsPath p = RRect(0.5f, 0.5f, w - 1f, h - 1f, 15f))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(fa, 16, 18, 26)))
                g.FillPath(b, p);
            using (GraphicsPath p2 = RRect(0.8f, 0.8f, w - 1.6f, h - 1.6f, 15f))
            using (Pen bp = new Pen(Color.FromArgb(30, 255, 255, 255), 1.2f))
                g.DrawPath(bp, p2);
            Color ink = Color.FromArgb(246, 255, 255, 255);
            using (SolidBrush sb = new SolidBrush(ink))
            using (Pen pen = new Pen(ink, 1.8f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                // 左侧喇叭图标
                float icx = 28f, icy = cy;
                FillRound(g, icx - 8.6f, icy - 3.0f, 4.8f, 6.0f, 1.1f, sb);
                g.FillPolygon(sb, new PointF[] { new PointF(icx - 4.6f, icy - 3.0f), new PointF(icx + 0.4f, icy - 7.4f), new PointF(icx + 0.4f, icy + 7.4f), new PointF(icx - 4.6f, icy + 3.0f) });
                if (vol <= 0)
                {
                    g.DrawLine(pen, icx + 4.2f, icy - 3.4f, icx + 9.8f, icy + 3.4f);
                    g.DrawLine(pen, icx + 9.8f, icy - 3.4f, icx + 4.2f, icy + 3.4f);
                }
                else
                {
                    float r1 = 4.4f;
                    g.DrawArc(pen, icx + 1.8f - r1, icy - r1, r1 * 2f, r1 * 2f, -46f, 92f);
                    if (vol >= 55)
                    {
                        float r2 = 8.4f;
                        g.DrawArc(pen, icx + 1.8f - r2, icy - r2, r2 * 2f, r2 * 2f, -46f, 92f);
                    }
                }
                // 水平滑杆
                using (Pen tb = new Pen(Color.FromArgb(70, 255, 255, 255), 4f))
                {
                    tb.StartCap = LineCap.Round; tb.EndCap = LineCap.Round;
                    g.DrawLine(tb, TRACK_X0, cy, TRACK_X1, cy);
                }
                float tx = TRACK_X0 + (TRACK_X1 - TRACK_X0) * (vol / 100f);
                if (tx > TRACK_X0 + 0.5f)
                using (Pen tf = new Pen(ink, 4f))
                {
                    tf.StartCap = LineCap.Round; tf.EndCap = LineCap.Round;
                    g.DrawLine(tf, TRACK_X0, cy, tx, cy);
                }
                float kr = (down || hot) ? 7f : 6.2f;
                using (SolidBrush kb = new SolidBrush(ink))
                    g.FillEllipse(kb, tx - kr, cy - kr, kr * 2f, kr * 2f);
                // 右侧百分比
                g.DrawString(vol + "%", fVal, sb, new RectangleF(w - 66, 0, 52, h), sfR);
            }
        }
        PushLayered();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [StructLayout(LayoutKind.Sequential)] struct POINT32 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE32 { public int CX, CY; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT32 pptDst, ref SIZE32 psize, IntPtr hdcSrc, ref POINT32 pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    void PushLayered()
    {
        if (buf == null || !IsHandleCreated) return;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hBmp = buf.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(memDc, hBmp);
            BLENDFUNCTION bf = new BLENDFUNCTION();
            bf.BlendOp = 0; bf.BlendFlags = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
            POINT32 dst = new POINT32(); dst.X = Left; dst.Y = Top; SIZE32 sz = new SIZE32(); sz.CX = bw; sz.CY = bh; POINT32 src = new POINT32(); src.X = 0; src.Y = 0;
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref bf, 2);
        }
        catch { }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}

/* 字幕下拉菜单的深色配色（与播放栏的暗色玻璃质感一致） */
public class VidMenuColors : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground { get { return Color.FromArgb(26, 29, 40); } }
    public override Color MenuBorder { get { return Color.FromArgb(62, 70, 98); } }
    public override Color MenuItemBorder { get { return Color.FromArgb(123, 108, 243); } }
    public override Color MenuItemSelected { get { return Color.FromArgb(54, 58, 92); } }
    public override Color MenuItemSelectedGradientBegin { get { return Color.FromArgb(54, 58, 92); } }
    public override Color MenuItemSelectedGradientEnd { get { return Color.FromArgb(54, 58, 92); } }
    public override Color MenuItemPressedGradientBegin { get { return Color.FromArgb(48, 52, 82); } }
    public override Color MenuItemPressedGradientEnd { get { return Color.FromArgb(48, 52, 82); } }
    public override Color ImageMarginGradientBegin { get { return Color.FromArgb(26, 29, 40); } }
    public override Color ImageMarginGradientMiddle { get { return Color.FromArgb(26, 29, 40); } }
    public override Color ImageMarginGradientEnd { get { return Color.FromArgb(26, 29, 40); } }
    public override Color CheckBackground { get { return Color.FromArgb(123, 108, 243); } }
    public override Color CheckSelectedBackground { get { return Color.FromArgb(139, 123, 250); } }
    public override Color CheckPressedBackground { get { return Color.FromArgb(139, 123, 250); } }
    public override Color SeparatorDark { get { return Color.FromArgb(52, 58, 82); } }
    public override Color SeparatorLight { get { return Color.FromArgb(26, 29, 40); } }
}
