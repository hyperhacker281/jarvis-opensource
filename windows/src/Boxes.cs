using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace Jarvis
{
    /// <summary>The look of one meeting box (captions or suggested replies), stored in Settings.</summary>
    sealed class Look
    {
        readonly Settings s;
        public readonly bool Sug;
        public Look(Settings s, bool sug) { this.s = s; Sug = sug; }

        public Color Text
        {
            get => Color.FromArgb(255, Color.FromArgb(Sug ? s.SugColor : s.MeetColor));
            set { if (Sug) s.SugColor = value.ToArgb() | unchecked((int)0xFF000000); else s.MeetColor = value.ToArgb() | unchecked((int)0xFF000000); }
        }
        public Color Bg
        {
            get => Color.FromArgb(255, Color.FromArgb((Sug ? s.SugBg : s.MeetBg) & 0xFFFFFF));
            set { if (Sug) s.SugBg = value.ToArgb() & 0xFFFFFF; else s.MeetBg = value.ToArgb() & 0xFFFFFF; }
        }
        /// <summary>Background opacity 0-90 %.</summary>
        public int Opacity
        {
            get => Math.Clamp(Sug ? s.SugOpacity : s.MeetOpacity, 0, 90);
            set { if (Sug) s.SugOpacity = Math.Clamp(value, 0, 90); else s.MeetOpacity = Math.Clamp(value, 0, 90); }
        }
        /// <summary>Text size in px at 100 % scale.</summary>
        public int Font
        {
            get => Math.Clamp(Sug ? s.SugFont : s.MeetFont, MinFont, MaxFont);
            set { if (Sug) s.SugFont = Math.Clamp(value, MinFont, MaxFont); else s.MeetFont = Math.Clamp(value, MinFont, MaxFont); }
        }
        public const int MinFont = 11, MaxFont = 40;

        public static readonly (string name, Color c)[] TextColors =
        {
            ("White", Color.White), ("Yellow", Color.FromArgb(255, 241, 118)), ("Cyan", Color.FromArgb(128, 222, 234)), ("Green", Color.FromArgb(165, 214, 167)),
        };
        public static readonly (string name, Color c)[] BgColors =
        {
            ("Dark blue", Color.FromArgb(10, 14, 24)), ("Black", Color.Black), ("Grey", Color.FromArgb(48, 52, 60)), ("White", Color.White),
        };
        static readonly int[] Opacities = { 0, 15, 35, 55, 75, 90 };

        /// <summary>Colour / background / size items: used by the box's ⚙ menu and by the tray menu.</summary>
        public void AddItems(ToolStripItemCollection d, Action changed)
        {
            var tc = new ToolStripMenuItem("Text colour");
            foreach (var (n, c) in TextColors)
                tc.DropDownItems.Add(new ToolStripMenuItem(n, Swatch(c), (_, __) => { Text = c; changed(); }) { Checked = Text.ToArgb() == c.ToArgb() });
            tc.DropDownItems.Add(new ToolStripMenuItem("Custom…", null, (_, __) => { var c = Pick(Text); if (c != null) { Text = c.Value; changed(); } }));
            d.Add(tc);

            var bg = new ToolStripMenuItem($"Background ({Opacity}%)");
            foreach (var (n, c) in BgColors)
                bg.DropDownItems.Add(new ToolStripMenuItem(n, Swatch(c), (_, __) => { Bg = c; if (Opacity == 0) Opacity = 55; changed(); }) { Checked = Bg.ToArgb() == c.ToArgb() });
            bg.DropDownItems.Add(new ToolStripMenuItem("Custom…", null, (_, __) => { var c = Pick(Bg); if (c != null) { Bg = c.Value; changed(); } }));
            bg.DropDownItems.Add(new ToolStripSeparator());
            foreach (var v in Opacities)
            {
                int vv = v;
                bg.DropDownItems.Add(new ToolStripMenuItem(v == 0 ? "No background (text only)" : $"Opacity {v}%", null, (_, __) => { Opacity = vv; changed(); }) { Checked = Opacity == v });
            }
            d.Add(bg);

            d.Add(new ToolStripMenuItem($"A+  Bigger text ({Font + 1}px)", null, (_, __) => { Font = Font + 1; changed(); }) { Enabled = Font < MaxFont });
            d.Add(new ToolStripMenuItem($"A−  Smaller text ({Font - 1}px)", null, (_, __) => { Font = Font - 1; changed(); }) { Enabled = Font > MinFont });
        }

        static Bitmap Swatch(Color c)
        {
            var b = new Bitmap(14, 14);
            using var g = Graphics.FromImage(b);
            using var br = new SolidBrush(c);
            g.FillRectangle(br, 1, 1, 12, 12);
            g.DrawRectangle(Pens.Gray, 1, 1, 11, 11);
            return b;
        }

        static Color? Pick(Color c)
        {
            using var cd = new ColorDialog { Color = c, FullOpen = true, AnyColor = true };
            return cd.ShowDialog() == DialogResult.OK ? cd.Color : null;
        }
    }


    /// <summary>
    /// A meeting box (captions / suggested replies): rounded translucent box, always on top, never takes focus, hidden from
    /// screen sharing (OverlayForm). Fixed size (the size you gave it: nothing jumps while text comes in), redrawn only when
    /// something changed (at most ~30 times a second). Drag anywhere to move, drag the corner grip to resize — both done
    /// here with SetWindowPos (no system move loop: no outline rectangle, no cursor change). Right column: ⏸/▶ (always),
    /// ⧉ copy and ⚙ menu (on hover), grip at the bottom (on hover). Place saved per meeting screen.
    /// </summary>
    abstract class BoxOverlay : OverlayForm
    {
        protected readonly Settings settings;
        public readonly Look Look;
        readonly string key;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 33 };
        /// <summary>The meeting window's screen (places are stored per screen).</summary>
        public Screen Target;
        bool dirty = true, hover;
        int drag;                     // 1 move, 2 resize
        bool moved;
        Point down;
        Rect start;
        Rect? live;                   // the place while dragging (saved on release)
        long dragEndedAt; bool dragEndedMoved;
        long lastDraw;
        RectangleF gear, grip, copyR, pauseR, closeR;
        string pressed;               // button pressed: "pause" | "copy" | "gear" | "close"
        public event Action Saved;
        public event Action MenuChanged;
        public event Action PauseClicked;
        /// <summary>✕ (caption box): stop translating entirely (not a pause). Owner 2026-11-21.</summary>
        public event Action CloseClicked;
        /// <summary>Shows a ✕ close button at the top of the right column.</summary>
        protected virtual bool HasClose => false;
        protected void RaisePause() => PauseClicked?.Invoke();
        protected void RaiseClose() => CloseClicked?.Invoke();

        protected struct Rect { public int X, Bottom, W, H; }

        protected BoxOverlay(Settings s, Look look, string key) : base(false)
        {
            settings = s; Look = look; this.key = key;
            Size = new Size(10, 10);
            tick.Tick += (_, __) => { try { Tick(); } catch (Exception e) { Log.Write($"{key} box tick: {e.Message}"); } };
        }

        protected static readonly FontFamily Fam = FontFamily.Families.Any(f => f.Name == "Segoe UI") ? new FontFamily("Segoe UI") : FontFamily.GenericSansSerif;

        /// <summary>Whether the box should be on screen now.</summary>
        protected abstract bool Wanted { get; }
        /// <summary>Default size at 100 % and place on the working area.</summary>
        protected abstract Rect Default(Rectangle wa, float k);
        /// <summary>Paints the content into area (clip already set).</summary>
        protected abstract void PaintContent(Graphics g, RectangleF area, float k, long now);
        /// <summary>The box's own menu items (above the look items).</summary>
        protected abstract void MenuItems(ToolStripItemCollection d);
        protected virtual void OnBoxClick(PointF p) { }
        /// <summary>When the content changes by itself (a status message ends...): TickCount64, or long.MaxValue.</summary>
        protected virtual long NextChange(long now) => long.MaxValue;
        protected virtual void CopyAll() { }
        /// <summary>⏸ shown as paused (▶).</summary>
        public abstract bool Paused { get; }
        protected virtual int MinW(float k) => (int)(200 * k);
        protected virtual int MinH(float k) => (int)(Look.Font * k * 2.2f + 20 * k);

        string PlaceKey => key + "|" + (Target ?? Screen.PrimaryScreen).DeviceName;

        protected Rect Place()
        {
            if (live != null) return live.Value;
            var scr = Target ?? Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            float k = K;
            if (settings.Places.TryGetValue(PlaceKey, out var v))
            {
                var p = v.Split(',').Select(x => int.TryParse(x, out var n) ? n : int.MinValue).ToArray();
                if (p.Length == 4 && p.All(x => x != int.MinValue) && p[2] >= 120 && p[3] >= 30
                    && Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(new Rectangle(p[0] + 20, p[1] - 30, Math.Max(20, p[2] - 40), 20))))
                    return new Rect { X = p[0], Bottom = p[1], W = Math.Max(p[2], MinW(k)), H = Math.Max(p[3], MinH(k)) };
            }
            return Default(scr.WorkingArea, k);
        }

        void Store(Rect r) => settings.Places[PlaceKey] = $"{r.X},{r.Bottom},{r.W},{r.H}";

        /// <summary>Back to the default place on the meeting's screen.</summary>
        public void ResetPlace()
        {
            settings.Places.Remove(PlaceKey);
            settings.Save();
            Touch();
        }

        /// <summary>Something changed: redrawn on the next tick (≤ 33 ms), shown / hidden as wanted.</summary>
        public void Touch()
        {
            dirty = true;
            if (InvokeRequired) { try { BeginInvoke(new Action(Touch)); } catch { } return; }
            if (Wanted) { if (!tick.Enabled) tick.Start(); if (!Visible) Tick(); }
            else Tick();
        }

        public void Restyle() => Touch();

        /// <summary>The screen was rearranged / the laptop woke up: back on screen, protection checked again.</summary>
        public void Recheck()
        {
            live = null;
            if (Visible) Protect("recheck");
            Touch();
        }

        void Tick()
        {
            if (!Wanted && drag == 0)
            {
                tick.Stop();
                if (Visible) Hide();
                return;
            }
            bool h = At.Contains(Cursor.Position) || drag != 0;
            if (h != hover) { hover = h; dirty = true; }
            long now = Environment.TickCount64;
            if (!dirty && now >= NextChange(lastDraw)) dirty = true;
            if (!Visible) { Draw(); ShowQuiet(); return; }                 // fresh bitmap first: never a stale / blank frame
            if (dirty && now - lastDraw >= 30) Draw();
        }

        int drawErrors;
        protected void Draw()
        {
            dirty = false;
            lastDraw = Environment.TickCount64;
            try
            {
                if (!IsHandleCreated) CreateHandle();
                var (bmp, x, y) = Render(hover || drag != 0);
                using (bmp) Push(bmp, x, y);
            }
            catch (Exception e) { if (drawErrors++ < 3) Log.Write($"{key} box draw: {e}"); }
        }

        /// <summary>Test: the box as it would look (hovered: ⚙, ⧉ and grip shown), as an image.</summary>
        public Bitmap RenderTest() { var (b, _, _) = Render(true); return b; }

        (Bitmap bmp, int x, int y) Render(bool hov)
        {
            float k = K, pad = 10 * k, col = 26 * k;
            var r = Place();
            int w = Math.Max(MinW(k), r.W), H = Math.Max(MinH(k), r.H);
            long now = Environment.TickCount64;
            var bmp = new Bitmap(w, H, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                var rc = new RectangleF(0.5f, 0.5f, w - 1, H - 1);
                // alpha >= 1 everywhere: a layered window is click-through where it's fully transparent, so the box stays draggable
                int bgA = Math.Max(1, Look.Opacity * 255 / 100);
                if (hov) bgA = Math.Max(bgA, 70);
                using (var path = Round(rc, 12 * k))
                {
                    using (var bg = new SolidBrush(Color.FromArgb(bgA, Look.Bg))) g.FillPath(bg, path);
                    if (hov) using (var pen = new Pen(Color.FromArgb(120, 120, 200, 255), 1f)) g.DrawPath(pen, path);
                }
                var area = new RectangleF(pad, pad * 0.8f, w - pad * 2 - col + 4 * k, H - pad * 1.6f);
                var state = g.Save();
                g.SetClip(new RectangleF(pad * 0.5f, pad * 0.4f, w - pad - col + 4 * k, H - pad * 0.8f));
                PaintContent(g, area, k, now);
                g.Restore(state);

                // right column: ⏸/▶ always; ⧉ ⚙ and the grip on hover
                // ✕ (caption box) + ⏸ always, ⧉ ⚙ on hover: buttons shrink a little (not below 15 px) so all fit above the grip
                int nb = (HasClose ? 1 : 0) + 1 + (hov ? 2 : 0);
                float bs = Math.Clamp((H - 5 * k - 18 * k - (nb - 1) * 3 * k) / nb, 15 * k, 20 * k), bx = w - 20 * k - 5 * k + (20 * k - bs) / 2, top = 5 * k;
                if (HasClose)
                {
                    closeR = new RectangleF(bx, top, bs, bs);                  // ✕ always visible: stops translating
                    Button(g, closeR, "✕", k, hov ? 210 : 150, false);
                    top = closeR.Bottom + 3 * k;
                }
                else closeR = RectangleF.Empty;
                pauseR = new RectangleF(bx, top, bs, bs);
                Button(g, pauseR, Paused ? "▶" : "⏸", k, hov ? 210 : 150, Paused);
                if (hov)
                {
                    copyR = new RectangleF(bx, pauseR.Bottom + 3 * k, bs, bs);
                    gear = new RectangleF(bx, copyR.Bottom + 3 * k, bs, bs);
                    if (gear.Bottom > H - 14 * k) { copyR = RectangleF.Empty; gear = new RectangleF(bx, pauseR.Bottom + 3 * k, bs, bs); }
                    if (copyR != RectangleF.Empty) Button(g, copyR, "⧉", k, 210, false);
                    Button(g, gear, "⚙", k, 210, false);
                    float gz = 14 * k;
                    grip = new RectangleF(w - gz - 3 * k, H - gz - 3 * k, gz, gz);
                    using var gp = new Pen(Color.FromArgb(200, 160, 210, 255), 1.4f * k);
                    for (int i = 1; i <= 3; i++) { float o = i * gz / 3.5f; g.DrawLine(gp, grip.Right - o, grip.Bottom, grip.Right, grip.Bottom - o); }
                }
                else { gear = RectangleF.Empty; copyR = RectangleF.Empty; grip = new RectangleF(w - 18 * k, H - 18 * k, 18 * k, 18 * k); }
            }
            return (bmp, r.X, r.Bottom - H);
        }

        static void Button(Graphics g, RectangleF r, string glyph, float k, int alpha, bool on)
        {
            using (var b = new SolidBrush(on ? Color.FromArgb(alpha, 200, 120, 30) : Color.FromArgb(alpha, 30, 40, 60))) g.FillEllipse(b, r);
            using var f = new Font("Segoe UI Symbol", 10.5f * k, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var wb = new SolidBrush(Color.FromArgb(Math.Min(255, alpha + 30), 225, 238, 255));
            g.DrawString(glyph, f, wb, new RectangleF(r.X, r.Y + 0.5f * k, r.Width, r.Height), sf);
        }

        // ------------------------------------------------------------------ mouse: own move / resize (never the system loop), buttons
        string ButtonAt(Point p) => closeR.Contains(p) ? "close" : pauseR.Contains(p) ? "pause" : copyR.Contains(p) ? "copy" : gear.Contains(p) ? "gear" : null;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            pressed = ButtonAt(e.Location);
            if (pressed != null) return;                                   // acts on release
            BeginDrag(Cursor.Position, grip.Contains(e.Location) ? 2 : 1);
            Capture = true;
        }

        /// <summary>Starts a move (1) or resize (2) at a screen point (also used by the self test).</summary>
        public void BeginDrag(Point screen, int mode)
        {
            down = screen; moved = false;
            var r = Place();
            float k = K;
            start = new Rect { X = r.X, Bottom = r.Bottom, W = Math.Max(MinW(k), r.W), H = Math.Max(MinH(k), r.H) };
            drag = mode;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (drag == 0) { if (!hover) { hover = true; dirty = true; } return; }
            DragTo(Cursor.Position);
        }

        public void DragTo(Point p)
        {
            if (drag == 0) return;
            int dx = p.X - down.X, dy = p.Y - down.Y;
            if (!moved && Math.Abs(dx) + Math.Abs(dy) <= 3) return;
            moved = true;
            var r = start;
            float k = K;
            if (drag == 1)
            {
                r.X += dx; r.Bottom += dy;
                live = r;
                MoveTo(r.X, r.Bottom - At.Height);                          // just the window: the bitmap stays
            }
            else
            {
                r.W = Math.Max(MinW(k), start.W + dx);
                r.H = Math.Max(MinH(k), start.H + dy);
                r.Bottom = start.Bottom + (r.H - start.H);                // the top edge stays
                live = r;
                if (Environment.TickCount64 - lastDraw >= 30) Draw(); else dirty = true;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { ShowMenu(); return; }
            if (e.Button != MouseButtons.Left) return;
            if (pressed != null)
            {
                var b = pressed; pressed = null;
                if (ButtonAt(e.Location) != b) return;
                if (b == "close") CloseClicked?.Invoke();
                else if (b == "pause") PauseClicked?.Invoke();
                else if (b == "copy") CopyAll();
                else ShowMenu();
                return;
            }
            // WinForms may already have released the capture (-> EndDrag) before this: a drag that moved is never a click
            bool movedNow = drag != 0 ? EndDrag() : Environment.TickCount64 - dragEndedAt < 500 && dragEndedMoved;
            Capture = false;
            if (!movedNow) OnBoxClick(e.Location);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (drag != 0 && !Capture) EndDrag();
        }

        /// <summary>Ends a drag: true when the box was moved / resized (place saved).</summary>
        public bool EndDrag()
        {
            if (drag == 0) return false;
            bool wasMove = moved;
            drag = 0;
            dragEndedAt = Environment.TickCount64; dragEndedMoved = wasMove;
            if (wasMove && live != null) { Store(live.Value); settings.Save(); Saved?.Invoke(); }
            live = null;
            dirty = true;
            Touch();
            return wasMove;
        }

        public Rectangle ScreenRect => At;

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); dirty = true; }

        protected override void OnDpiChanged2() { dirty = true; Touch(); }

        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Wheel(Math.Sign(e.Delta)); }
        protected virtual void Wheel(int steps) { }

        long menuClosedAt;
        /// <summary>⚙ opens the menu; clicking ⚙ again (or anywhere outside, or Esc) closes it. Owner 2026-11-21.</summary>
        void ShowMenu()
        {
            // the outside-click hook closes the menu on the mouse-DOWN; this ⚙ handler fires on the mouse-UP that follows,
            // so a re-click on ⚙ would otherwise reopen it — swallow that one as the toggle-off.
            if (Environment.TickCount64 - menuClosedAt < 350) return;
            var m = new ContextMenuStrip();
            MenuItems(m.Items);
            m.Items.Add(new ToolStripSeparator());
            Look.AddItems(m.Items, () => { settings.Save(); Touch(); MenuChanged?.Invoke(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("Back to the default place", null, (_, __) => { ResetPlace(); MenuChanged?.Invoke(); }));
            HideMenu(m);
            MenuDismiss.Attach(m);
            m.Closed += (_, __) => { menuClosedAt = Environment.TickCount64; if (OpenMenu == m) OpenMenu = null; BeginInvoke(new Action(() => m.Dispose())); };
            OpenMenu = m;
            m.Show(menuAt ?? Cursor.Position);
        }
        Point? menuAt;
        /// <summary>The ⚙ menu while it's open (test / status).</summary>
        public ContextMenuStrip OpenMenu { get; private set; }
        /// <summary>Test: what a click on ⚙ does (opens, or toggles shut right after a close), at a given point.</summary>
        public void GearClickTest(Point at) { menuAt = at; try { ShowMenu(); } finally { menuAt = null; } }

        /// <summary>A menu (and its submenus) is a window of its own: hidden from screen sharing too.</summary>
        public static void HideMenu(ToolStripDropDown m)
        {
            if (!hooked.TryGetValue(m, out _))
            {
                hooked.Add(m, new object());
                m.Opened += (_, __) =>
                {
                    try { ExcludeFromCapture(m.Handle); } catch { }
                    foreach (var it in m.Items.OfType<ToolStripMenuItem>()) if (it.HasDropDownItems) HideMenu(it.DropDown);   // built late
                };
            }
            foreach (var it in m.Items.OfType<ToolStripMenuItem>()) if (it.HasDropDownItems) HideMenu(it.DropDown);
        }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolStripDropDown, object> hooked = new System.Runtime.CompilerServices.ConditionalWeakTable<ToolStripDropDown, object>();

        protected static float Measure(Graphics mg, string t, float px, FontStyle st, float w, StringFormat fmt)
        {
            if (string.IsNullOrEmpty(t)) return 0;
            using var f = new Font(Fam, px, st, GraphicsUnit.Pixel);
            return mg.MeasureString(t, f, (int)Math.Max(10, w), fmt).Height;
        }

        protected static StringFormat Fmt() => new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, Trimming = StringTrimming.None };

        protected float Outline => Look.Opacity >= 45 ? 0.25f : Look.Opacity >= 20 ? 0.6f : 1f;

        protected override void Dispose(bool disposing)
        {
            if (disposing) tick.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Meeting translate captions: the newest translated lines (live partial line in place while they talk, then the
    /// corrected line), newest at the bottom, older lines fade; wheel scrolls back through the whole meeting.
    /// </summary>
    sealed class CaptionOverlay : BoxOverlay
    {
        public sealed class Line
        {
            public int Id;
            public string Text = "", Orig = "";
            public bool Draft;
            public long At = Environment.TickCount64;
            public DateTime Wall = DateTime.Now;
        }

        readonly List<Line> lines = new List<Line>();             // the whole meeting (scroll back with the wheel)
        string status = "";
        long statusUntil;
        bool shown = true;
        int back;                                                  // lines scrolled back from the newest
        long scrolledAt;
        public bool Running;
        public bool IsPaused;
        public string Placeholder = "Listening…";
        public event Action HideAsked;

        public CaptionOverlay(Settings s) : base(s, new Look(s, false), "cap") { }

        /// <summary>Ctrl+Alt+T: captions visible (translation goes on while hidden).</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool CaptionsOn { get => shown; set { shown = value; Touch(); } }

        protected override bool Wanted => Running && shown;
        public override bool Paused => IsPaused;
        protected override bool HasClose => true;

        protected override Rect Default(Rectangle wa, float k)
        {
            int w = (int)Math.Min(wa.Width * 0.9, 560 * k), h = (int)(Look.Font * k * 5.6f + 24 * k);
            return new Rect { X = wa.Left + (wa.Width - w) / 2, Bottom = wa.Bottom - (int)(28 * k), W = w, H = h };
        }

        // ------------------------------------------------------------------ content (UI thread)
        /// <summary>A line: partial (draft) updates in place; once the final line is shown, later partials for it are ignored.</summary>
        public void Set(int id, string text, string orig, bool draft)
        {
            var l = lines.FirstOrDefault(x => x.Id == id);
            if (l != null && draft && !l.Draft) return;
            if (string.IsNullOrWhiteSpace(text)) { if (l != null) { lines.Remove(l); Touch(); } return; }
            if (l == null)
            {
                l = new Line { Id = id };
                int at = lines.FindIndex(x => x.Id > id);              // keep phrase order even when a final comes late
                if (at < 0) lines.Add(l); else lines.Insert(at, l);
                while (lines.Count > 3000) lines.RemoveAt(0);
                if (back > 0) back++;                                    // scrolled up: the view stays where it is
            }
            text = text.Trim(); orig = (orig ?? "").Trim();
            if (l.Text == text && l.Orig == orig && l.Draft == draft) return;     // nothing new: no redraw
            l.Text = text; l.Orig = orig; l.Draft = draft;
            l.At = Environment.TickCount64;
            Touch();
        }

        /// <summary>The final pass failed: the live line stays, as a normal line.</summary>
        public void Settle(int id)
        {
            var l = lines.FirstOrDefault(x => x.Id == id);
            if (l != null && l.Draft) { l.Draft = false; Touch(); }
        }

        public void Status(string text, int ms = 4000)
        {
            status = text ?? ""; statusUntil = Environment.TickCount64 + ms;
            Touch();
        }

        public void Clear() { lines.Clear(); status = ""; back = 0; Touch(); }
        public int Count => lines.Count;

        /// <summary>⧉: every caption line of the meeting, with times (and the original text when it's shown).</summary>
        protected override void CopyAll()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var l in lines)
            {
                sb.Append('[').Append(l.Wall.ToString("HH:mm:ss")).Append("] ").AppendLine(l.Text);
                if (settings.MeetOriginal && l.Orig.Length > 0) sb.Append("           ").AppendLine(l.Orig);
            }
            try { if (sb.Length > 0) { Clipboard.SetText(sb.ToString()); Status($"Copied {lines.Count} caption line(s)", 2000); } }
            catch (Exception e) { Log.Write("captions copy: " + e.Message); }
        }

        protected override void Wheel(int steps)
        {
            back = Math.Clamp(back + steps, 0, Math.Max(0, lines.Count - 1));
            scrolledAt = Environment.TickCount64;
            Touch();
        }

        List<Line> View()
        {
            int end = Math.Max(0, lines.Count - back);
            int from = Math.Max(0, end - 6);
            return lines.GetRange(from, end - from);
        }

        float Main(float k) => Look.Font * k;
        float Small(float k) => Math.Max(10, Look.Font * 0.78f) * k;

        string Header(long now) => IsPaused ? "⏸ Captions paused — ▶ resumes" + (now < statusUntil && status.Length > 0 ? " · " + status : "")
            : now < statusUntil && status.Length > 0 ? status
            : back > 0 ? $"↑ earlier lines · {back} newer below (scroll down, or wait)" : "";

        static string ShownText(Line l) => l.Text + (l.Draft ? " …" : "");

        protected override long NextChange(long drawnAt)
        {
            long n = long.MaxValue;
            if (statusUntil > drawnAt) n = Math.Min(n, statusUntil + 10);
            if (back > 0) n = Math.Min(n, scrolledAt + 8000);
            return n;
        }

        protected override void PaintContent(Graphics g, RectangleF area, float k, long now)
        {
            if (back > 0 && now - scrolledAt > 8000) back = 0;                  // back to the newest lines
            using var fmt = Fmt();
            var col = Look.Text;
            float ol = Outline;
            var show = View();
            float y = area.Bottom;
            var head = Header(now);
            float top = area.Top;
            if (head.Length > 0) top += Measure(g, head, Small(k), FontStyle.Regular, area.Width, fmt) + 3 * k;
            if (show.Count == 0)
            {
                var ph = Placeholder;
                float hh = Measure(g, ph, Small(k), FontStyle.Italic, area.Width, fmt);
                DrawOutlined(g, ph, Fam, FontStyle.Italic, Small(k), new RectangleF(area.X, y - hh, area.Width, hh + Small(k)), col, 150, fmt, ol);
            }
            for (int i = show.Count - 1; i >= 0 && y > top; i--)
            {
                var l = show[i];
                int age = show.Count - 1 - i;                               // 0 = newest
                int a = age == 0 ? 255 : age == 1 ? 215 : 165;
                if (l.Draft) a = a * 85 / 100;
                if (settings.MeetOriginal && l.Orig.Length > 0)
                {
                    float oh = Measure(g, l.Orig, Small(k), FontStyle.Regular, area.Width, fmt);
                    y -= oh;
                    DrawOutlined(g, l.Orig, Fam, FontStyle.Regular, Small(k), new RectangleF(area.X, y, area.Width, oh + Small(k)), col, a * 3 / 5, fmt, ol);
                    y -= 2 * k;
                }
                var t = ShownText(l);
                var st = l.Draft ? FontStyle.Regular : FontStyle.Bold;
                float th = Measure(g, t, Main(k), st, area.Width, fmt);
                y -= th;
                DrawOutlined(g, t, Fam, st, Main(k), new RectangleF(area.X, y, area.Width, th + Main(k)), col, a, fmt, ol);
                y -= 4 * k;
            }
            if (head.Length > 0)
            {
                float sh = top - area.Top - 3 * k;
                using (var bg = new SolidBrush(Color.FromArgb(Math.Max(150, Look.Opacity * 255 / 100), Look.Bg)))
                    g.FillRectangle(bg, area.X - 4 * k, area.Top - 2 * k, area.Width + 8 * k, sh + 4 * k);
                DrawOutlined(g, head, Fam, FontStyle.Regular, Small(k), new RectangleF(area.X, area.Top, area.Width, sh + Small(k)),
                             IsPaused ? Color.FromArgb(255, 200, 120) : Color.FromArgb(150, 220, 255), 235, fmt, ol);
            }
        }

        protected override void MenuItems(ToolStripItemCollection d)
        {
            d.Add(new ToolStripMenuItem("Captions") { Enabled = false, Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) });
            d.Add(new ToolStripMenuItem(IsPaused ? "Resume translating ▶" : "Pause translating ⏸", null, (_, __) => RaisePause()));
            d.Add(new ToolStripMenuItem("Show the original text too", null, (_, __) => { settings.MeetOriginal = !settings.MeetOriginal; settings.Save(); Touch(); }) { Checked = settings.MeetOriginal });
            d.Add(new ToolStripMenuItem("Open the meeting assistant (chat)", null, (_, __) => OpenChat?.Invoke()));
            d.Add(new ToolStripMenuItem("Hide the boxes (Ctrl+Alt+T shows them)", null, (_, __) => { CaptionsOn = false; HideAsked?.Invoke(); }));
            d.Add(new ToolStripMenuItem("✕ Stop translating (Ctrl+Alt+T or the tray starts it again)", null, (_, __) => RaiseClose()));
        }

        public event Action OpenChat;
    }

    /// <summary>
    /// Suggested replies during a meeting (owner 2026-11-21: transparent, like the captions): after each line they said,
    /// 2 short replies (what to say + meaning) appear one by one as the AI streams them. Click a reply = copy it, ⧉ copies
    /// all, the wheel scrolls through earlier suggestions, ⏸ stops asking the AI (the box and its text stay).
    /// </summary>
    sealed class SuggestBox : BoxOverlay
    {
        public sealed class Set
        {
            public int Id;
            public string Line = "";
            public readonly List<(string say, string meaning)> Replies = new List<(string, string)>();
            public string Engine = "";
            public long Ms = -1;
            public bool Done;
            public DateTime Wall = DateTime.Now;
        }

        readonly List<Set> sets = new List<Set>();
        readonly List<(RectangleF r, string text)> hits = new List<(RectangleF, string)>();
        int back;
        long scrolledAt;
        string status = ""; long statusUntil;
        public bool Running, BoxShown = true, IsPaused;

        public SuggestBox(Settings s) : base(s, new Look(s, true), "sug") { }

        protected override bool Wanted => Running && BoxShown && settings.MeetSuggest;
        public override bool Paused => IsPaused;

        protected override Rect Default(Rectangle wa, float k)
        {
            int w = (int)Math.Min(wa.Width * 0.3, 400 * k), h = (int)(Look.Font * k * 8.5f + 30 * k);
            return new Rect { X = wa.Right - w - (int)(16 * k), Bottom = wa.Bottom - (int)(28 * k), W = w, H = h };
        }

        // ------------------------------------------------------------------ content (UI thread)
        public void Clear() { sets.Clear(); back = 0; status = ""; Touch(); }

        /// <summary>The AI was asked about a new line.</summary>
        public void Begin(int id, string line)
        {
            if (sets.Any(x => x.Id == id)) return;
            sets.Add(new Set { Id = id, Line = line ?? "" });
            while (sets.Count > 300) sets.RemoveAt(0);
            if (back > 0) back++;
            Touch();
        }

        /// <summary>One reply arrived (streamed).</summary>
        public void Add(int id, string say, string meaning, string engine, long ms)
        {
            var s = sets.FirstOrDefault(x => x.Id == id);
            if (s == null) { Begin(id, ""); s = sets.Last(); }
            if (s.Replies.Count >= 2 || s.Replies.Any(r => r.say == say)) return;
            s.Replies.Add((say, meaning ?? ""));
            s.Engine = engine ?? ""; s.Ms = ms;
            Touch();
        }

        public void End(int id, string engine, long ms)
        {
            var s = sets.FirstOrDefault(x => x.Id == id);
            if (s == null) return;
            s.Done = true;
            if (s.Replies.Count == 0) sets.Remove(s);                     // nothing came: the previous suggestions stay
            else { if (!string.IsNullOrEmpty(engine)) s.Engine = engine; if (s.Ms < 0) s.Ms = ms; }
            Touch();
        }

        public void Status(string text, int ms = 2500) { status = text ?? ""; statusUntil = Environment.TickCount64 + ms; Touch(); }

        protected override void CopyAll()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var s in sets)
            {
                sb.Append('[').Append(s.Wall.ToString("HH:mm:ss")).Append("] ").AppendLine(s.Line);
                foreach (var (say, m) in s.Replies) sb.Append("  • ").Append(say).AppendLine(m.Length > 0 ? " — " + m : "");
            }
            try { if (sb.Length > 0) { Clipboard.SetText(sb.ToString()); Status($"Copied {sets.Count} suggestion(s)"); } }
            catch (Exception e) { Log.Write("suggestions copy: " + e.Message); }
        }

        protected override void OnBoxClick(PointF p)
        {
            foreach (var (r, text) in hits)
                if (r.Contains(p))
                {
                    try { Clipboard.SetText(text); Status("Copied: " + text); } catch (Exception e) { Log.Write("suggestion copy: " + e.Message); }
                    return;
                }
        }

        protected override void Wheel(int steps)
        {
            back = Math.Clamp(back + steps, 0, Math.Max(0, sets.Count - 1));
            scrolledAt = Environment.TickCount64;
            Touch();
        }

        protected override long NextChange(long drawnAt)
        {
            long n = long.MaxValue;
            if (statusUntil > drawnAt) n = Math.Min(n, statusUntil + 10);
            if (back > 0) n = Math.Min(n, scrolledAt + 15000);
            var last = sets.LastOrDefault();
            if (last != null && !last.Done) n = Math.Min(n, drawnAt + 400);       // "thinking" dots
            return n;
        }

        protected override void PaintContent(Graphics g, RectangleF area, float k, long now)
        {
            if (back > 0 && now - scrolledAt > 15000) back = 0;
            hits.Clear();
            using var fmt = Fmt();
            var col = Look.Text;
            float ol = Outline, main = Look.Font * k, small = Math.Max(10, Look.Font * 0.8f) * k;
            float y = area.Top;
            int end = sets.Count - back;
            Set cur = end > 0 ? sets[end - 1] : null;
            string head = IsPaused ? "⏸ Suggestions paused — ▶ resumes"
                : now < statusUntil && status.Length > 0 ? status
                : cur == null ? "Suggested replies appear here after each line"
                : !cur.Done && cur.Replies.Count == 0 ? "Thinking" + new string('.', (int)(now / 400 % 3) + 1)
                : "You could say" + (cur.Engine.Length > 0 ? $" · {cur.Engine}" : "") + (cur.Ms >= 0 ? $" {cur.Ms / 100 / 10.0:0.0} s" : "") + " · click = copy"
                  + (back > 0 ? $" · {back} newer ↓" : "");
            var hc = IsPaused ? Color.FromArgb(255, 200, 120) : Color.FromArgb(150, 220, 255);
            float hh = Measure(g, head, small, FontStyle.Regular, area.Width, fmt);
            DrawOutlined(g, head, Fam, FontStyle.Regular, small, new RectangleF(area.X, y, area.Width, hh + small), hc, 230, fmt, ol);
            y += hh + 5 * k;
            // the newest set, then older ones (faded) while there's room
            for (int i = end - 1, age = 0; i >= 0 && y < area.Bottom; i--, age++)
            {
                var s = sets[i];
                if (s.Replies.Count == 0) continue;
                int a = age == 0 ? 255 : 150;
                if (age > 0)
                {
                    using var pen = new Pen(Color.FromArgb(60, col), 1f);
                    g.DrawLine(pen, area.X, y, area.Right, y);
                    y += 4 * k;
                }
                foreach (var (say, meaning) in s.Replies)
                {
                    if (y >= area.Bottom) break;
                    float y0 = y;
                    float sh = Measure(g, say, main, FontStyle.Bold, area.Width, fmt);
                    DrawOutlined(g, say, Fam, FontStyle.Bold, main, new RectangleF(area.X, y, area.Width, sh + main), col, a, fmt, ol);
                    y += sh + 1 * k;
                    if (meaning.Length > 0)
                    {
                        float mh = Measure(g, meaning, small, FontStyle.Regular, area.Width, fmt);
                        DrawOutlined(g, meaning, Fam, FontStyle.Regular, small, new RectangleF(area.X, y, area.Width, mh + small), col, a * 65 / 100, fmt, ol);
                        y += mh;
                    }
                    hits.Add((new RectangleF(area.X - 4 * k, y0 - 2 * k, area.Width + 8 * k, y - y0 + 4 * k), say));
                    y += 6 * k;
                }
            }
        }

        protected override void MenuItems(ToolStripItemCollection d)
        {
            d.Add(new ToolStripMenuItem("Suggested replies") { Enabled = false, Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) });
            d.Add(new ToolStripMenuItem(IsPaused ? "Resume suggestions ▶" : "Pause suggestions ⏸", null, (_, __) => RaisePause()));
            d.Add(new ToolStripMenuItem("Open the meeting assistant (chat)", null, (_, __) => OpenChat?.Invoke()));
            d.Add(new ToolStripMenuItem("Turn suggestions off", null, (_, __) => TurnOff?.Invoke()));
        }

        public event Action OpenChat, TurnOff;
    }
}
