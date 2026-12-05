using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Jarvis
{
    /// <summary>
    /// Per-pixel transparent windows that never take focus and are left out of screen sharing / recording.
    /// Owner 2026-11-21 (after a real meeting): no flicker, no cursor change, no drag outline. So:
    ///  - content = one 32-bpp premultiplied bitmap pushed with UpdateLayeredWindow (no WM_PAINT, no WinForms painting)
    ///  - WM_SETCURSOR is answered without touching the cursor: it stays exactly what it was (arrow, I-beam...) everywhere
    ///  - WM_NCHITTEST always says HTCLIENT: Windows' own move / size loop (and its outline rectangle) never starts;
    ///    the boxes move / resize themselves with SetWindowPos while the mouse is captured
    ///  - WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | topmost; WM_MOUSEACTIVATE -> MA_NOACTIVATE
    ///  - SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) on every handle creation and again whenever shown
    ///  - WM_DPICHANGED is handled here (WinForms would resize the window behind our back)
    /// </summary>
    abstract class OverlayForm : Form
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        const uint WDA_NONE = 0, WDA_MONITOR = 0x01, WDA_EXCLUDEFROMCAPTURE = 0x11;
        const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8;
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        /// <summary>"excluded" (invisible to capture), "black" (WDA_MONITOR: shows as a black box), or "failed".</summary>
        public static string Hidden { get; private set; } = "not shown yet";
        /// <summary>Test only (meetingtranslate.capturetest show=true): every box visible to capture, to look at it.</summary>
        public static bool TestVisible;
        protected bool clickThrough;
        int dpi;
        /// <summary>Where the window is on screen (physical pixels), as last pushed / moved.</summary>
        protected Rectangle At { get; private set; }

        protected OverlayForm(bool clickThrough)
        {
            this.clickThrough = clickThrough;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ControlBox = false; MinimizeBox = false; MaximizeBox = false;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | (clickThrough ? WS_EX_TRANSPARENT : 0);
                return cp;
            }
        }
        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x21: m.Result = (IntPtr)3; return;                                    // WM_MOUSEACTIVATE -> MA_NOACTIVATE
                case 0x20: m.Result = (IntPtr)1; return;                                    // WM_SETCURSOR: leave the cursor as it is
                case 0x84: m.Result = (IntPtr)(clickThrough ? -1 : 1); return;              // WM_NCHITTEST: HTCLIENT, never caption / border
                case 0xA1: case 0xA4: case 0x112: m.Result = IntPtr.Zero; return;           // NC button down / SC_MOVE / SC_SIZE: never the system loop
                case 0x2E0:                                                                 // WM_DPICHANGED: our own size, no WinForms rescale
                    dpi = (int)((long)m.WParam >> 16 & 0xFFFF);
                    try { OnDpiChanged2(); } catch (Exception e) { Log.Write("overlay dpi: " + e.Message); }
                    m.Result = IntPtr.Zero; return;
            }
            base.WndProc(ref m);
        }

        protected virtual void OnDpiChanged2() { }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { dpi = (int)GetDpiForWindow(Handle); } catch { dpi = 0; }
            Protect("created");
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) Protect("shown");
        }

        /// <summary>Applies (or checks) the capture exclusion; logs when it had to be set again or failed.</summary>
        public void Protect(string why)
        {
            if (!IsHandleCreated) return;
            if (TestVisible) { SetWindowDisplayAffinity(Handle, WDA_NONE); return; }
            if (GetWindowDisplayAffinity(Handle, out var a) && a == WDA_EXCLUDEFROMCAPTURE) return;
            var r = ExcludeFromCapture(Handle);
            Hidden = r;
            Log.Write($"overlay capture protection ({GetType().Name}, {why}): {r}");
        }

        /// <summary>Leaves a top-level window out of screen sharing / recording / screenshots: "excluded", "black" or "failed".</summary>
        public static string ExcludeFromCapture(IntPtr hwnd)
        {
            if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) return "excluded";
            int err = Marshal.GetLastWin32Error();
            if (SetWindowDisplayAffinity(hwnd, WDA_MONITOR)) return "black";          // before Windows 10 2004
            return "failed (" + err + ")";
        }

        public static string Affinity(IntPtr hwnd) => GetWindowDisplayAffinity(hwnd, out var a) ? (a == WDA_EXCLUDEFROMCAPTURE ? "excluded" : a == WDA_MONITOR ? "black" : a == 0 ? "none" : a.ToString()) : "?";
        public static void TestAffinity(IntPtr hwnd, bool visible) => SetWindowDisplayAffinity(hwnd, visible ? WDA_NONE : WDA_EXCLUDEFROMCAPTURE);

        protected void SetClickThrough(bool on)
        {
            clickThrough = on;
            if (!IsHandleCreated) return;
            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            SetWindowLong(Handle, GWL_EXSTYLE, on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT);
        }

        protected float K => (dpi > 0 ? dpi : DeviceDpi) / 96f;

        /// <summary>Moves the window (no size / z-order change, no activation, no repaint needed: a layered window keeps its bitmap).</summary>
        protected void MoveTo(int x, int y)
        {
            if (!IsHandleCreated) return;
            SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            At = new Rectangle(x, y, At.Width, At.Height);
        }

        /// <summary>Shows the window without activating it, kept topmost (after its bitmap was pushed: no blank frame).</summary>
        protected void ShowQuiet()
        {
            if (!IsHandleCreated) CreateHandle();
            if (!Visible) Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        // ------------------------------------------------------------------ UpdateLayeredWindow
        [StructLayout(LayoutKind.Sequential)] struct PT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct SZ { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref PT pptDst, ref SZ psize, IntPtr hdcSrc, ref PT pprSrc, int crKey, ref BLEND pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
        int pushErrors;

        /// <summary>Shows bmp (32-bpp premultiplied ARGB) as the window: its own size, at x,y, in one atomic step.</summary>
        protected void Push(Bitmap bmp, int x, int y, byte alpha = 255)
        {
            if (!IsHandleCreated) return;
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hb = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hb = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, hb);
                var size = new SZ { cx = bmp.Width, cy = bmp.Height }; var src = new PT(); var dst = new PT { x = x, y = y };
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = alpha, Format = 1 };
                if (UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2)) At = new Rectangle(x, y, bmp.Width, bmp.Height);
                else if (pushErrors++ < 3) Log.Write($"overlay push failed ({Marshal.GetLastWin32Error()})");
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (hb != IntPtr.Zero) DeleteObject(hb);
                DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ------------------------------------------------------------------ GDI / USER objects (leak check)
        [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);
        public static object GuiObjects()
        {
            var p = System.Diagnostics.Process.GetCurrentProcess();
            return new { gdi = GetGuiResources(p.Handle, 0), user = GetGuiResources(p.Handle, 1), handles = p.HandleCount, mb = p.PrivateMemorySize64 >> 20, threads = p.Threads.Count };
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = Math.Max(1, rad * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        /// <summary>Text with a soft dark outline + shadow: readable on any background without a box.</summary>
        public static float DrawOutlined(Graphics g, string text, FontFamily fam, FontStyle style, float px, RectangleF box, Color fill, int alpha, StringFormat fmt, float outline = 1f)
        {
            outline = Math.Clamp(outline, 0f, 1f);
            using var path = new GraphicsPath();
            path.AddString(text, fam, (int)style, px, box, fmt);
            using (var shadow = (GraphicsPath)path.Clone())
            {
                using var m = new Matrix(); m.Translate(px * 0.06f, px * 0.08f); shadow.Transform(m);
                using var sb = new SolidBrush(Color.FromArgb((int)(alpha * 90 / 255 * Math.Max(outline, 0.5f)), 0, 0, 0));
                g.FillPath(sb, shadow);
            }
            if (outline > 0.05f)
                using (var pen = new Pen(Color.FromArgb((int)(alpha * 200 / 255 * outline), 8, 10, 16), Math.Max(1.5f, px * 0.16f * outline)) { LineJoin = LineJoin.Round })
                    g.DrawPath(pen, path);
            using (var br = new SolidBrush(Color.FromArgb(alpha, fill))) g.FillPath(br, path);
            return path.GetBounds().Bottom;
        }
    }

    /// <summary>"Translate this meeting?" Yes / No, in the captions' place. Clickable but never takes focus; hidden from sharing.</summary>
    sealed class AskCard : OverlayForm
    {
        readonly string title, sub;
        readonly Action<bool> answer;
        RectangleF yes, no;
        readonly System.Windows.Forms.Timer timeout = new System.Windows.Forms.Timer { Interval = 30000 };
        bool done;
        readonly Screen screen;

        public AskCard(string title, string sub, Screen screen, Action<bool> answer) : base(false)
        {
            this.title = title; this.sub = sub; this.answer = answer; this.screen = screen ?? Screen.PrimaryScreen;
            Size = new Size(10, 10);
            timeout.Tick += (_, __) => Answer(false, timedOut: true);
        }

        public void Pop()
        {
            if (!IsHandleCreated) CreateHandle();
            Draw();                     // the bitmap first, then show: no empty frame
            ShowQuiet();
            timeout.Start();
        }

        void Draw()
        {
            float k = K;
            int w = (int)(380 * k), h = (int)(112 * k);
            var wa = screen.WorkingArea;
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                var rc = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
                using (var path = Round(rc, 16 * k))
                {
                    using var bg = new LinearGradientBrush(rc, Color.FromArgb(235, 22, 30, 52), Color.FromArgb(235, 10, 14, 28), 90f);
                    g.FillPath(bg, path);
                    using var pen = new Pen(Color.FromArgb(110, 120, 200, 255), 1f);
                    g.DrawPath(pen, path);
                }
                using var tf = new Font("Segoe UI Semibold", 15 * k, GraphicsUnit.Pixel);
                using var sf = new Font("Segoe UI", 12 * k, GraphicsUnit.Pixel);
                using (var tb = new SolidBrush(Color.White)) g.DrawString(title, tf, tb, 16 * k, 12 * k);
                using (var sb = new SolidBrush(Color.FromArgb(150, 210, 255))) g.DrawString(sub, sf, sb, 16 * k, 36 * k);
                float bw = 92 * k, bh = 32 * k, by = h - bh - 12 * k;
                no = new RectangleF(w - 16 * k - bw, by, bw, bh);
                yes = new RectangleF(no.X - 10 * k - bw, by, bw, bh);
                using var bf = new Font("Segoe UI Semibold", 13 * k, GraphicsUnit.Pixel);
                using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using (var p = Round(yes, 9 * k)) using (var b = new SolidBrush(Color.FromArgb(255, 40, 150, 255))) g.FillPath(b, p);
                using (var p = Round(no, 9 * k)) using (var b = new SolidBrush(Color.FromArgb(255, 50, 58, 80))) g.FillPath(b, p);
                using (var wb = new SolidBrush(Color.White)) { g.DrawString("Yes", bf, wb, yes, center); g.DrawString("No", bf, wb, no, center); }
            }
            Push(bmp, wa.Left + (wa.Width - w) / 2, wa.Bottom - h - (int)(120 * k));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (yes.Contains(e.Location)) Answer(true);
            else if (no.Contains(e.Location)) Answer(false);
        }

        public void Answer(bool ok, bool timedOut = false)
        {
            if (done) return;
            done = true;
            timeout.Stop();
            try { answer(ok); } catch (Exception e) { Log.Write("ask card: " + e.Message); }
            if (timedOut) Log.Write("meeting translate: no answer to the card");
            Close();
        }
    }

    /// <summary>Global hotkeys: Ctrl+Alt+T show/hide the meeting boxes, Ctrl+Alt+M boxes back to their default place.</summary>
    sealed class HotKeys : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
        readonly Dictionary<int, Action> actions = new Dictionary<int, Action>();

        public HotKeys() { CreateHandle(new CreateParams()); }

        /// <summary>Ctrl+Alt+key. False when another app already has it.</summary>
        public bool Add(Keys key, Action a)
        {
            int id = (int)key;
            if (actions.ContainsKey(id)) return false;
            if (RegisterHotKey(Handle, id, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)key)) { actions[id] = a; return true; }
            Log.Write($"hotkey Ctrl+Alt+{key} is taken by another app");
            return false;
        }

        public void Remove(Keys key)
        {
            if (actions.Remove((int)key)) UnregisterHotKey(Handle, (int)key);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && actions.TryGetValue((int)m.WParam, out var a)) { try { a(); } catch (Exception e) { Log.Write("hotkey: " + e.Message); } }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            foreach (var id in actions.Keys) UnregisterHotKey(Handle, id);
            DestroyHandle();
        }
    }
}
