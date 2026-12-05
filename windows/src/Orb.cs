using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Jarvis
{
    /// <summary>
    ///   The floating Jarvis orb (like the phone's): a per-pixel transparent, always-on-top window that never takes focus.
    ///   Shows on "Hey Jarvis" (or always when pinned), animates listening / thinking / speaking, with captions underneath.
    ///   Click = talk, drag = move, right-click = hide.
    /// </summary>
    sealed class OrbForm : Form
    {
        const int W = 340, H = 300, OrbD = 84;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 33 };
        readonly Settings settings;
        string mode = "idle", label = "", text = "";
        float t;
        DateTime idleSince = DateTime.UtcNow;
        Point down; bool moved, pressing;
        public bool Pinned => settings.Orb;
        public event Action Clicked;

        public OrbForm(Settings s)
        {
            settings = s;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(W, H);
            var wa = Screen.PrimaryScreen.WorkingArea;
            Location = s.OrbX > -10000 ? new Point(s.OrbX, s.OrbY) : new Point(wa.Right - W - 8, wa.Bottom - H - 8);
            tick.Tick += (_, __) => { t += 0.033f; Render(); AutoHide(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 /*LAYERED*/ | 0x08000000 /*NOACTIVATE*/ | 0x00000080 /*TOOLWINDOW*/ | 0x00000008 /*TOPMOST*/;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation => true;

        public void Pop() { if (!Visible) { Show(); } tick.Start(); Render(); }
        public void Pin(bool on) { settings.Orb = on; settings.Save(); if (on) Pop(); else if (mode == "idle") Hide(); }

        /// <summary>From the page: the conversation's state and words.</summary>
        public void Update(string m, string heard, string said)
        {
            m = string.IsNullOrEmpty(m) ? "idle" : m;
            if (m != "idle" && !Visible) Pop();
            if (m == "idle" && mode != "idle") idleSince = DateTime.UtcNow;
            mode = m;
            (label, text) = m switch
            {
                "listening" => ("LISTENING", heard ?? ""),
                "thinking" => ("THINKING", heard ?? ""),
                "speaking" => ("JARVIS", string.IsNullOrWhiteSpace(said) ? heard ?? "" : said),
                _ => (label, text),
            };
        }

        void AutoHide()
        {
            if (mode != "idle") return;
            var idle = DateTime.UtcNow - idleSince;
            if (idle > TimeSpan.FromSeconds(5)) { label = ""; text = ""; }
            if (!Pinned && idle > TimeSpan.FromSeconds(6)) { tick.Stop(); Hide(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Pin(false); Hide(); return; }
            down = Cursor.Position; moved = false; pressing = true;
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressing) return;
            var p = Cursor.Position;
            if (!moved && Math.Abs(p.X - down.X) + Math.Abs(p.Y - down.Y) > 6) moved = true;
            if (moved) { Location = new Point(Location.X + p.X - down.X, Location.Y + p.Y - down.Y); down = p; }
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!pressing) return;
            pressing = false;
            if (moved) { settings.OrbX = Location.X; settings.OrbY = Location.Y; settings.Save(); }
            else Clicked?.Invoke();
        }

        // ------------------------------------------------------------------ drawing (per-pixel alpha)
        void Render()
        {
            if (!IsHandleCreated) return;
            using var bmp = new Bitmap(W, H, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                DrawOrb(g, W / 2f, OrbD / 2f + 14);
                if (!string.IsNullOrEmpty(label)) DrawCard(g, OrbD + 28);
            }
            Push(bmp);
        }

        void DrawOrb(Graphics g, float cx, float cy)
        {
            float r = OrbD / 2f;
            float w = (t % 1f), breathe = (float)(Math.Sin(t * Math.PI * 1.5) * 0.5 + 0.5);
            (Color a, Color b) = mode switch
            {
                "listening" => (Color.FromArgb(60, 200, 255), Color.FromArgb(120, 90, 255)),
                "thinking" => (Color.FromArgb(255, 180, 70), Color.FromArgb(255, 90, 140)),
                "speaking" => (Color.FromArgb(80, 240, 200), Color.FromArgb(60, 160, 255)),
                _ => (Color.FromArgb(70, 160, 255), Color.FromArgb(110, 80, 230)),
            };
            float glow = mode == "idle" ? 0.35f + 0.25f * breathe : mode == "speaking" ? 0.55f + 0.45f * (float)Math.Abs(Math.Sin(t * 6)) : 0.85f;
            for (int i = 6; i >= 1; i--)            // soft glow
            {
                float gr = r * (1f + i * 0.07f);
                using var br = new SolidBrush(Color.FromArgb((int)(28 * glow * (7 - i) / 6f), a));
                g.FillEllipse(br, cx - gr, cy - gr, gr * 2, gr * 2);
            }
            if (mode == "listening")
                for (int i = 0; i < 3; i++)
                {
                    float p = (w + i / 3f) % 1f, rr = r * (1f + 0.45f * p);
                    using var pen = new Pen(Color.FromArgb((int)(200 * (1 - p)), a), 2.5f);
                    g.DrawEllipse(pen, cx - rr, cy - rr, rr * 2, rr * 2);
                }
            var rect = new RectangleF(cx - r, cy - r, r * 2, r * 2);
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(rect);
                using var pgb = new PathGradientBrush(path)
                {
                    CenterPoint = new PointF(cx - r * 0.3f + (float)Math.Sin(t) * r * 0.15f, cy - r * 0.35f),
                    CenterColor = Color.FromArgb(255, Blend(a, Color.White, 0.35f)),
                    SurroundColors = new[] { Color.FromArgb(255, Blend(b, Color.FromArgb(10, 20, 60), 0.35f)) },
                };
                g.FillEllipse(pgb, rect);
            }
            using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), 1.5f)) g.DrawEllipse(pen, rect);
            using var white = new Pen(Color.White, r * 0.13f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            switch (mode)
            {
                case "listening":
                    for (int i = 0; i < 5; i++)
                    {
                        float h = r * (0.25f + 0.6f * (float)(Math.Sin((w + i * 0.17f) * Math.PI * 2) * 0.5 + 0.5) * (i == 2 ? 1f : i == 1 || i == 3 ? 0.8f : 0.55f));
                        float x = cx + (i - 2) * r * 0.28f;
                        g.DrawLine(white, x, cy - h / 2, x, cy + h / 2);
                    }
                    break;
                case "thinking":
                    using (var arc = new Pen(Color.White, r * 0.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(arc, cx - r * 0.55f, cy - r * 0.55f, r * 1.1f, r * 1.1f, w * 360f, 100f);
                    break;
                case "speaking":
                    for (int i = 0; i < 3; i++)
                    {
                        float h = r * (0.3f + 0.5f * (float)(Math.Sin((w * 2 + i * 0.3f) * Math.PI * 2) * 0.5 + 0.5));
                        float x = cx + (i - 1) * r * 0.3f;
                        g.DrawLine(white, x, cy - h / 2, x, cy + h / 2);
                    }
                    break;
                default:
                    using (var dot = new SolidBrush(Color.FromArgb((int)(170 + 80 * breathe), 255, 255, 255)))
                        g.FillEllipse(dot, cx - r * 0.12f, cy - r * 0.12f, r * 0.24f, r * 0.24f);
                    break;
            }
        }

        void DrawCard(Graphics g, float top)
        {
            using var lf = new Font("Segoe UI Semibold", 8f);
            using var tf = new Font("Segoe UI", 10.5f);
            string body = text.Length > 260 ? "…" + text[^260..] : text;
            float maxW = W - 24;
            var ts = string.IsNullOrEmpty(body) ? SizeF.Empty : g.MeasureString(body, tf, (int)(maxW - 28));
            var ls = g.MeasureString(label, lf);
            float cw = Math.Min(maxW, Math.Max(ls.Width, ts.Width) + 28), ch = Math.Min(H - top - 4, ls.Height + ts.Height + 18);
            var rc = new RectangleF((W - cw) / 2, top, cw, ch);
            using (var path = Round(rc, 16))
            {
                using var bg = new LinearGradientBrush(rc, Color.FromArgb(240, 22, 30, 52), Color.FromArgb(240, 10, 14, 28), 90f);
                g.FillPath(bg, path);
                using var pen = new Pen(Color.FromArgb(90, 120, 200, 255), 1f);
                g.DrawPath(pen, path);
            }
            using (var lb = new SolidBrush(Color.FromArgb(110, 215, 255))) g.DrawString(label, lf, lb, rc.X + 14, rc.Y + 8);
            if (!string.IsNullOrEmpty(body))
                using (var tb = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
                    g.DrawString(body, tf, tb, new RectangleF(rc.X + 14, rc.Y + 10 + ls.Height, cw - 28, ch - ls.Height - 14));
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
        static Color Blend(Color a, Color b, float k) =>
            Color.FromArgb((int)(a.R + (b.R - a.R) * k), (int)(a.G + (b.G - a.G) * k), (int)(a.B + (b.B - a.B) * k));

        // ------------------------------------------------------------------ UpdateLayeredWindow
        [StructLayout(LayoutKind.Sequential)] struct PT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct SZ { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref PT pptDst, ref SZ psize, IntPtr hdcSrc, ref PT pprSrc, int crKey, ref BLEND pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);

        void Push(Bitmap bmp)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hb = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hb = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, hb);
                var size = new SZ { cx = W, cy = H }; var src = new PT(); var dst = new PT { x = Left, y = Top };
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
                UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (hb != IntPtr.Zero) DeleteObject(hb);
                DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
            }
        }

        protected override void OnMove(EventArgs e) { base.OnMove(e); Render(); }
    }
}
