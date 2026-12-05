using System.Drawing.Imaging;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Jarvis
{
    /// <summary>
    /// The meeting assistant: a chat panel (WebView2, local page chat.html) next to the meeting. Shows their caption lines,
    /// suggested replies after each line (click = copy), the owner's own questions to the AI with answers (markdown), "Read
    /// screen" (screenshot of the meeting's screen sent to Claude), pasted / dropped images, a context field used by every
    /// suggestion and answer, copy buttons, and earlier meetings' chats (saved under %LOCALAPPDATA%\Jarvis\meetings).
    /// No Windows frame (owner 2026-11-21: no drag outline / cursor change in screen sharing): the page's top strip moves it
    /// and its corner grip resizes it, both done here with SetWindowPos while the left button is down (never the system
    /// move loop). Doesn't take focus on clicks (WS_EX_NOACTIVATE) — only when you click into a text field, so you can type.
    /// Tool window (no taskbar / Alt-Tab), always on top, hidden from screen sharing (WDA_EXCLUDEFROMCAPTURE, which also
    /// covers the WebView2 content inside it). Window opacity from settings (PanelOpacity).
    /// </summary>
    sealed class ChatPanel : Form
    {
        readonly Settings settings;
        readonly MeetingAssistant ai;
        readonly Func<Screen> meetingScreen;
        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        readonly Look look;
        bool ready, initStarted;
        readonly Queue<string> outbox = new Queue<string>();
        MeetingLog current, viewing;
        bool live;
        readonly List<string> captions = new List<string>();      // current meeting: "their words (translation)"
        readonly Dictionary<int, ChatItem> suggestStream = new Dictionary<int, ChatItem>();   // streamed suggestion sets, by line id
        bool suggestPaused;
        public string Hidden { get; private set; } = "not shown yet";

        public ChatPanel(Settings settings, MeetingAssistant ai, Func<Screen> meetingScreen)
        {
            this.settings = settings; this.ai = ai; this.meetingScreen = meetingScreen;
            look = new Look(settings, true);
            Text = "Jarvis · meeting assistant (hidden from screen sharing)";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(300, 300);
            BackColor = look.Bg;
            Controls.Add(web);
            Restyle();
        }

        protected override bool ShowWithoutActivation => true;           // pops up without taking focus

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80; return cp; }   // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x21: if (!wantFocus) { m.Result = (IntPtr)3; return; } break;            // WM_MOUSEACTIVATE -> MA_NOACTIVATE
                case 0x20: m.Result = (IntPtr)1; return;                                        // WM_SETCURSOR: cursor unchanged
                case 0x84: m.Result = (IntPtr)1; return;                                        // HTCLIENT: never the system move / size loop
                case 0xA1: case 0xA4: case 0x112 when ((int)m.WParam & 0xFFF0) is 0xF010 or 0xF000: m.Result = IntPtr.Zero; return;
                case 0x2E0:                                                                     // WM_DPICHANGED: keep our own size
                    m.Result = IntPtr.Zero; return;
            }
            base.WndProc(ref m);
        }
        bool wantFocus;

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        /// <summary>
        /// Gives the panel the keyboard. The click lands in the WebView2 browser process, not ours, so Windows' foreground
        /// lock often refused a plain Activate() (the caret blinked but keys went to the meeting). Join the foreground
        /// thread's input queue to be allowed, then hand Win32 focus to the WebView itself (the DOM focus is already in the field).
        /// </summary>
        void TakeKeyboard()
        {
            wantFocus = true;
            try
            {
                if (GetForegroundWindow() != Handle)
                {
                    var fg = GetForegroundWindow();
                    uint me = GetCurrentThreadId(), other = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, IntPtr.Zero);
                    bool joined = other != 0 && other != me && AttachThreadInput(me, other, true);
                    try { BringWindowToTop(Handle); SetForegroundWindow(Handle); Activate(); }
                    finally { if (joined) AttachThreadInput(me, other, false); }
                    if (GetForegroundWindow() != Handle)
                    {
                        keybd_event(0x87, 0, 0, UIntPtr.Zero); keybd_event(0x87, 0, 2, UIntPtr.Zero);   // a harmless key press (F24) unlocks SetForegroundWindow
                        SetForegroundWindow(Handle); Activate();
                    }
                    if (GetForegroundWindow() != Handle) Log.Write("assistant panel: couldn't take the keyboard");
                }
                web.Focus();
            }
            catch (Exception e) { Log.Write("assistant panel focus: " + e.Message); }
            finally { wantFocus = false; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Protect("created");
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) Protect("shown");
        }

        bool testVisible;
        /// <summary>Capture exclusion on (or checked); logs when it had to be set again.</summary>
        public void Protect(string why)
        {
            if (!IsHandleCreated) return;
            if (testVisible) { OverlayForm.TestAffinity(Handle, true); return; }
            if (OverlayForm.Affinity(Handle) == "excluded") return;
            Hidden = OverlayForm.ExcludeFromCapture(Handle);
            Log.Write($"assistant panel capture protection ({why}): " + Hidden);
        }

        /// <summary>Test only: visible to capture (to look at it) or back to hidden.</summary>
        public void TestVisible(bool on) { testVisible = on; if (IsHandleCreated) { if (on) OverlayForm.TestAffinity(Handle, true); else { OverlayForm.TestAffinity(Handle, false); Protect("test end"); } } }

        public bool Ready => ready;

        // ------------------------------------------------------------------ own move / resize (the page's strip and grip)
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        readonly System.Windows.Forms.Timer dragTimer = new System.Windows.Forms.Timer { Interval = 15 };
        int dragMode;                       // 1 move, 2 resize
        Point dragDown; Rectangle dragStart;

        void BeginDrag(int mode)
        {
            dragMode = mode; dragDown = Cursor.Position; dragStart = Bounds;
            if (!dragHooked) { dragHooked = true; dragTimer.Tick += (_, __) => DragTick(); }
            dragTimer.Start();
        }
        bool dragHooked;

        void DragTick()
        {
            bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0 && SystemInformation.MouseButtonsSwapped;
            var p = Cursor.Position;
            int dx = p.X - dragDown.X, dy = p.Y - dragDown.Y;
            float k = DeviceDpi / 96f;
            const uint flags = 0x4 | 0x10 | 0x200;                         // NOZORDER | NOACTIVATE | NOOWNERZORDER
            if (dragMode == 1) SetWindowPos(Handle, IntPtr.Zero, dragStart.X + dx, dragStart.Y + dy, 0, 0, flags | 0x1);
            else SetWindowPos(Handle, IntPtr.Zero, 0, 0, Math.Max((int)(300 * k), dragStart.Width + dx), Math.Max((int)(300 * k), dragStart.Height + dy), flags | 0x2);
            if (!down)
            {
                dragTimer.Stop(); dragMode = 0;
                settings.Places[PlaceKey] = $"{Left},{Top},{Width},{Height}"; settings.Save();
            }
        }

        // ------------------------------------------------------------------ place (per meeting screen)
        string PlaceKey => "chat|" + (meetingScreen() ?? Screen.PrimaryScreen).DeviceName;

        void Place()
        {
            var scr = meetingScreen() ?? Screen.PrimaryScreen;
            float k = DeviceDpi / 96f;
            if (settings.Places.TryGetValue(PlaceKey, out var v))
            {
                var p = v.Split(',').Select(x => int.TryParse(x, out var n) ? n : int.MinValue).ToArray();
                if (p.Length == 4 && p.All(x => x != int.MinValue) && p[2] >= 250 && p[3] >= 250
                    && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(p[0] + 30, p[1], p[2] - 60, 30))))
                { Bounds = new Rectangle(p[0], p[1], p[2], p[3]); return; }
            }
            var wa = scr.WorkingArea;
            int w = (int)Math.Min(wa.Width * 0.32, 420 * k), h = (int)Math.Min(wa.Height * 0.8, 640 * k);
            Bounds = new Rectangle(wa.Right - w - (int)(16 * k), wa.Top + (int)(16 * k), w, h);
        }

        public void ResetPlace() { settings.Places.Remove(PlaceKey); settings.Save(); if (Visible) Place(); }


        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }

        /// <summary>Shows the panel; activate = the owner opened it (focus the input).</summary>
        public void Open(bool activate)
        {
            if (!Visible) { Place(); Restyle(); Show(); }
            Init();
            if (activate) { TakeKeyboard(); Send(new { type = "focusInput" }); }
        }

        public void Restyle()
        {
            // window opacity (a layered window): applied only when < 100 %
            try { double op = Math.Clamp(settings.PanelOpacity, 40, 100) / 100.0; if (Math.Abs(Opacity - op) > 0.001) Opacity = op; } catch (Exception e) { Log.Write("assistant panel opacity: " + e.Message); }
            BackColor = look.Bg;
            if (web.CoreWebView2 != null) web.DefaultBackgroundColor = look.Bg;
            Send(new { type = "look", fg = Css(look.Text), bg = Css(look.Bg), font = look.Font });
        }

        static string Css(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        // ------------------------------------------------------------------ WebView2
        async void Init()
        {
            if (initStarted) return;
            initStarted = true;
            try
            {
                var ui = Path.Combine(Paths.Dir, "chatui");
                Directory.CreateDirectory(ui);
                Directory.CreateDirectory(MeetingLog.Root);
                using (var s = typeof(ChatPanel).Assembly.GetManifestResourceStream("chat.html"))
                using (var f = File.Create(Path.Combine(ui, "index.html"))) s.CopyTo(f);
                // same options as the main window: one browser process for both
                var opts = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                var env = await CoreWebView2Environment.CreateAsync(null, Paths.Dir, opts);
                await web.EnsureCoreWebView2Async(env);
                web.DefaultBackgroundColor = look.Bg;
                var c = web.CoreWebView2;
                c.Settings.AreDevToolsEnabled = false;
                c.Settings.IsStatusBarEnabled = false;
                c.Settings.AreDefaultContextMenusEnabled = true;
                c.SetVirtualHostNameToFolderMapping("jarvis-chat.local", ui, CoreWebView2HostResourceAccessKind.Deny);
                c.SetVirtualHostNameToFolderMapping(MeetingLog.Host, MeetingLog.Root, CoreWebView2HostResourceAccessKind.Allow);
                c.WebMessageReceived += (_, e) => OnMessage(e.WebMessageAsJson);
                c.NewWindowRequested += (_, e) => { e.Handled = true; OpenLink(e.Uri); };
                c.Navigate("https://jarvis-chat.local/index.html");
            }
            catch (Exception e)
            {
                Log.Write("assistant panel: " + e);
                initStarted = false;
            }
        }

        void Send(object o)
        {
            var json = J.S(o);
            if (!ready) { outbox.Enqueue(json); while (outbox.Count > 400) outbox.Dequeue(); return; }
            try { web.CoreWebView2?.PostWebMessageAsJson(json); } catch (Exception e) { Log.Write("assistant panel send: " + e.Message); }
        }

        void SendMeetings()
        {
            var list = MeetingLog.List().Select(x => new { x.id, x.title }).ToList();
            Send(new { type = "meetings", list, current = current?.Id, viewing = (viewing ?? current)?.Id, live });
        }

        void SendEntries()
        {
            var v = viewing ?? current;
            bool ro = v != null && current != null && v.Id != current.Id;
            Send(new { type = "entries", items = v?.Load() ?? new List<ChatItem>(), context = ro ? v.Context : settings.MeetNotes ?? "", readOnly = ro });
        }

        async void OnMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var m = doc.RootElement;
                switch (m.Str("type"))
                {
                    case "ready":
                        ready = true;
                        while (outbox.Count > 0) { var j = outbox.Dequeue(); if (!j.Contains("\"type\":\"add\"") && !j.Contains("\"type\":\"update\"")) web.CoreWebView2.PostWebMessageAsJson(j); }
                        Restyle();
                        SendMeetings();
                        SendEntries();
                        Status();
                        Send(new { type = "paused", on = suggestPaused });
                        break;
                    case "copy":
                        var t = m.Str("text") ?? "";
                        if (t.Length > 0) Clipboard.SetText(t);
                        break;
                    case "menu":
                        ShowMenu();
                        break;
                    case "dragStart":
                        BeginDrag(1);
                        break;
                    case "resizeStart":
                        BeginDrag(2);
                        break;
                    case "focus":                     // clicked into a text field: now it may take the keyboard
                        TakeKeyboard();
                        break;
                    case "close":
                        Hide();
                        break;
                    case "pauseSuggest":
                        PauseSuggestClicked?.Invoke();
                        break;
                    case "link":
                        OpenLink(m.Str("url"));
                        break;
                    case "context":
                        settings.MeetNotes = m.Str("text") ?? "";
                        settings.Save();
                        if (current != null) current.Context = settings.MeetNotes;
                        break;
                    case "useContext":
                        settings.MeetNotes = m.Str("text") ?? "";
                        settings.Save();
                        if (current != null) current.Context = settings.MeetNotes;
                        Send(new { type = "flash", text = "Context copied — it's used from now on" });
                        break;
                    case "open":
                        var id = m.Str("id");
                        viewing = string.IsNullOrEmpty(id) || id == current?.Id ? null : MeetingLog.Open(id);
                        if (viewing == null && current == null && !string.IsNullOrEmpty(id)) { current = MeetingLog.Open(id); LoadCaptions(); }
                        SendMeetings();
                        SendEntries();
                        break;
                    case "send":
                    {
                        var imgs = new List<string>();
                        var arr = m.Prop("images");
                        if (arr.ValueKind == JsonValueKind.Array) foreach (var x in arr.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) imgs.Add(x.GetString());
                        await Ask(m.Str("text") ?? "", imgs, false);
                        break;
                    }
                    case "readScreen":
                        await Ask(m.Str("text") ?? "", new List<string>(), true);
                        break;
                    case "cropScreen":
                        StartCrop(m.Str("text") ?? "");
                        break;
                }
            }
            catch (Exception e) { Log.Write("assistant panel message: " + e.Message); }
        }

        /// <summary>⚙: the panel's colours / text size, suggestions on or off, which AI.</summary>
        public event Action MenuChanged;
        long menuClosedAt;
        void ShowMenu()
        {
            // clicking ⚙ again (or anywhere outside / Esc) closes the menu: the outside-click hook closes it on mouse-DOWN,
            // then the page's ⚙ click posts "menu" again on mouse-UP — swallow that one as the toggle-off. Owner 2026-11-21.
            if (Environment.TickCount64 - menuClosedAt < 350) return;
            var m = new ContextMenuStrip();
            m.Items.Add(new ToolStripMenuItem("Suggest replies after each line", null, (_, __) => { settings.MeetSuggest = !settings.MeetSuggest; settings.Save(); MenuChanged?.Invoke(); }) { Checked = settings.MeetSuggest });
            var aiItem = new ToolStripMenuItem("AI");
            foreach (var (k, l) in new[] { ("auto", "Free models (FreeLLM), Claude on this laptop when they are slow"), ("claude", "Claude on this laptop only"), ("server", "Free models (FreeLLM) only") })
                aiItem.DropDownItems.Add(new ToolStripMenuItem(l, null, (_, __) => { settings.MeetSuggestAi = k; settings.Save(); MenuChanged?.Invoke(); }) { Checked = (settings.MeetSuggestAi ?? "auto") == k });
            m.Items.Add(aiItem);
            var op = new ToolStripMenuItem($"Panel opacity ({settings.PanelOpacity}%)");
            foreach (var v in new[] { 100, 90, 80, 70, 60 })
                op.DropDownItems.Add(new ToolStripMenuItem(v + " %", null, (_, __) => { settings.PanelOpacity = v; settings.Save(); Restyle(); }) { Checked = settings.PanelOpacity == v });
            m.Items.Add(op);
            m.Items.Add(new ToolStripSeparator());
            look.AddItems(m.Items, () => { settings.Save(); Restyle(); MenuChanged?.Invoke(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("Back to the default place", null, (_, __) => { ResetPlace(); Place(); }));
            m.Items.Add(new ToolStripMenuItem("Open the meetings folder", null, (_, __) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(MeetingLog.Root) { UseShellExecute = true }); } catch { } }));
            BoxOverlay.HideMenu(m);
            MenuDismiss.Attach(m);
            m.Closed += (_, __) => { menuClosedAt = Environment.TickCount64; BeginInvoke(new Action(() => m.Dispose())); };
            m.Show(Cursor.Position);
        }

        static void OpenLink(string url)
        {
            if (url == null || !(url.StartsWith("https://") || url.StartsWith("http://")) || url.Contains("jarvis-chat.local")) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        void Status()
        {
            Send(new { type = "status", text = live ? "Live · suggestions after each line · Ctrl+Alt+T hides" : current != null ? "Meeting ended · you can still ask about it" : "No meeting yet · type context for the next one" });
        }

        // ------------------------------------------------------------------ meeting side (UI thread)
        /// <summary>A meeting started: its own saved chat.</summary>
        public void StartMeeting(MeetingLog log)
        {
            current = log; viewing = null; live = true;
            captions.Clear();
            suggestStream.Clear();
            current.Context = settings.MeetNotes ?? "";
            ai.Reset();
            ai.Warm();
            SendMeetings(); SendEntries(); Status();
        }

        public void EndMeeting()
        {
            live = false;
            SendMeetings(); Status();
        }

        public bool Live => live;

        void LoadCaptions()
        {
            captions.Clear();
            if (current == null) return;
            foreach (var it in current.Load()) if (it.kind == "caption") captions.Add(it.text + (it.orig.Length > 0 ? "  (" + it.orig + ")" : ""));
        }

        /// <summary>A final caption line: (their words, translation) shown and saved.</summary>
        public void AddCaption(string src, string shown)
        {
            if (current == null) return;
            captions.Add(src != shown ? $"{src}  ({shown})" : src);
            var it = new ChatItem { kind = "caption", text = shown, orig = src != shown ? src : "" };
            Add(it);
        }

        public ChatItem AddSuggestions(List<(string say, string meaning)> r, string engine)
        {
            var it = new ChatItem { kind = "suggest", engine = engine, replies = r.Select(x => new ChatItem.Reply { say = x.say, meaning = x.meaning }).ToList() };
            Add(it);
            return it;
        }

        // ------------------------------------------------------------------ streamed suggestions (one chat bubble per heard line)
        // Owner 2026-11-21: the suggested replies live in this chat window again (not a separate box). They stream in like before:
        // a "Thinking" bubble when the AI is asked, each reply appended as it arrives, click a reply to copy. Saved once complete.

        /// <summary>A new heard line is being answered: a pending suggestion bubble (shown live, saved only when it's complete).</summary>
        public void BeginSuggest(int id, string line)
        {
            if (viewing != null || suggestStream.ContainsKey(id)) return;
            var it = new ChatItem { kind = "suggest", orig = line ?? "", pending = true, replies = new List<ChatItem.Reply>() };
            suggestStream[id] = it;
            if (suggestStream.Count > 300) suggestStream.Remove(suggestStream.Keys.Min());
            Send(new { type = "add", item = it });
        }

        /// <summary>One suggested reply streamed in (at most two per line, no duplicates).</summary>
        public void AddSuggest(int id, string say, string meaning, string engine, long ms)
        {
            if (viewing != null) return;
            if (!suggestStream.TryGetValue(id, out var it)) { BeginSuggest(id, ""); if (!suggestStream.TryGetValue(id, out it)) return; }
            if (it.replies.Count >= 2 || it.replies.Any(r => r.say == say)) return;
            it.replies.Add(new ChatItem.Reply { say = say, meaning = meaning ?? "" });
            if (!string.IsNullOrEmpty(engine)) it.engine = engine;
            Send(new { type = "update", item = it });
        }

        /// <summary>The suggestions for a line are complete: finalise engine/time and save the set (nothing came = drop the bubble).</summary>
        public void EndSuggest(int id, string engine, long ms)
        {
            if (!suggestStream.TryGetValue(id, out var it)) return;
            suggestStream.Remove(id);
            it.pending = false;
            if (it.replies.Count == 0) { if (viewing == null) Send(new { type = "remove", id = it.id }); return; }
            if (!string.IsNullOrEmpty(engine)) it.engine = engine;
            if (ms >= 0) it.engine = (it.engine.Length > 0 ? it.engine + " · " : "") + $"{ms / 100 / 10.0:0.0} s";
            it.t = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            current?.Add(it);                                         // persist the final set once (later-line-wins jsonl)
            if (viewing == null) Send(new { type = "update", item = it });
        }

        /// <summary>The ⏸/▶ suggestions-pause button on the panel was clicked.</summary>
        public event Action PauseSuggestClicked;

        /// <summary>Reflects the suggestions-pause state on the panel's button (also set from the tray / device action).</summary>
        public void SetPaused(bool on) { suggestPaused = on; Send(new { type = "paused", on }); }

        /// <summary>Test only (capture test): a sample caption, streamed suggestions and a Q&amp;A shown in the panel, not saved.</summary>
        public void DemoContent()
        {
            Send(new { type = "add", item = new ChatItem { kind = "caption", text = "Can you please send me the documents by Friday?", orig = "Können Sie mir bitte die Unterlagen bis Freitag schicken?" } });
            BeginSuggest(900, "Können Sie mir bitte die Unterlagen bis Freitag schicken?");
            AddSuggest(900, "Ja, ich schicke sie Ihnen bis Freitag.", "Yes, I'll send them to you by Friday.", "FreeLLM", 640);
            AddSuggest(900, "Reicht es auch am Montag?", "Is Monday also fine?", "FreeLLM", 690);
            EndSuggest(900, "FreeLLM", 690);
            Send(new { type = "add", item = new ChatItem { kind = "user", text = "Polite way to ask for a bit more time?" } });
            Send(new { type = "add", item = new ChatItem { kind = "ai", text = "You could say **\"Would Monday work instead?\"** — it's friendly and offers a concrete alternative.", engine = "Claude · 1.1 s" } });
        }

        void Add(ChatItem it)
        {
            current?.Add(it);
            if (viewing == null) Send(new { type = "add", item = it });
        }

        void Update(ChatItem it)
        {
            current?.Add(it);
            if (viewing == null) Send(new { type = "update", item = it });
        }

        // ------------------------------------------------------------------ the owner asks
        async Task Ask(string text, List<string> dataUrls, bool screen, byte[] cropJpg = null)
        {
            if (viewing != null) return;
            if (current == null) { current = MeetingLog.Create("chat"); current.Context = settings.MeetNotes ?? ""; SendMeetings(); }
            var log = current;
            var images = new List<(byte[] data, string type)>();
            var urls = new List<string>();
            foreach (var d in dataUrls)
            {
                try
                {
                    int comma = d.IndexOf(',');
                    if (comma < 0) continue;
                    var jpg = Shrink(Convert.FromBase64String(d[(comma + 1)..]));
                    images.Add((jpg, "image/jpeg"));
                    urls.Add(log.SaveImage(jpg, "jpg"));
                }
                catch (Exception e) { Log.Write("assistant image: " + e.Message); }
            }
            if (screen)
            {
                try
                {
                    var scr = meetingScreen() ?? Screen.FromControl(this);
                    var jpg = await Task.Run(() => Screenshot(scr));
                    images.Add((jpg, "image/jpeg"));
                    urls.Add(log.SaveImage(jpg, "jpg"));
                }
                catch (Exception e) { Send(new { type = "flash", text = "Couldn't take a screenshot: " + e.Message }); Log.Write("assistant screenshot: " + e.Message); return; }
            }
            if (cropJpg != null)
            {
                images.Add((cropJpg, "image/jpeg"));
                urls.Add(log.SaveImage(cropJpg, "jpg"));
            }
            bool shot = screen || cropJpg != null;
            var me = new ChatItem { kind = "user", text = text.Length > 0 ? text : screen ? "📷 Read my screen" : cropJpg != null ? "✂ Read this part of my screen" : "", images = urls.Count > 0 ? urls : null };
            Add(me);
            var answer = new ChatItem { kind = "ai", pending = true };
            Add(answer);
            var t0 = Environment.TickCount64;
            var (a, engine) = await ai.Ask(shot && text.Length == 0 ? "" : text, settings.MeetNotes ?? "", captions.ToList(), images);
            answer.pending = false; answer.text = a; answer.engine = engine.Length > 0 ? $"{engine} · {(Environment.TickCount64 - t0) / 100 / 10.0:0.0} s" : "";
            answer.t = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            if (current == log) Update(answer); else log.Add(answer);
        }

        /// <summary>The screen as a JPEG at most 1600 px wide (our own boxes and this panel are left out by Windows).</summary>
        static byte[] Screenshot(Screen scr)
        {
            var b = scr.Bounds;
            using var bmp = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
            return Jpeg(bmp);
        }

        // ------------------------------------------------------------------ ✂ crop: drag a rectangle, that part goes to the AI
        CropOverlay crop;

        /// <summary>✂ (owner 2026-11-21): a dimmed selection layer over the meeting's screen — hidden from screen sharing —
        /// the owner drags a rectangle; the real pixels under it are captured and sent to the AI like "Read screen".</summary>
        void StartCrop(string text)
        {
            if (viewing != null) return;
            if (crop != null) { try { crop.Close(); } catch { } crop = null; }
            var scr = meetingScreen() ?? Screen.FromControl(this);
            var ov = crop = new CropOverlay(scr);
            ov.Done += async r =>
            {
                if (crop == ov) crop = null;
                try { ov.Close(); ov.Dispose(); } catch { }
                Protect("crop done");                                 // our own windows stay excluded after the new window
                if (r == null) { Send(new { type = "flash", text = "Crop cancelled" }); return; }
                await Task.Delay(80);                                 // the layer is gone (it's excluded anyway): real pixels only
                byte[] jpg;
                try { jpg = await Task.Run(() => CropShot(r.Value)); }
                catch (Exception e) { Send(new { type = "flash", text = "Couldn't capture that area: " + e.Message }); Log.Write("assistant crop: " + e.Message); return; }
                Log.Write($"assistant crop: {r.Value.Width}x{r.Value.Height} px sent to the AI");
                try { await Ask(text, new List<string>(), false, jpg); } catch (Exception e) { Log.Write("assistant crop ask: " + e.Message); }
            };
            ov.Pop();
        }

        /// <summary>The screen pixels in r (screen coordinates) as a JPEG, at most 1600 px on its longer side.</summary>
        static byte[] CropShot(Rectangle r)
        {
            using var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
            return Jpeg(bmp);
        }

        /// <summary>Test (meetingtranslate.croptest): the selection layer shown with a sample rectangle, for a capture check.</summary>
        public CropOverlay CropTest(Screen scr, Rectangle sel) { var ov = new CropOverlay(scr) { NoAutoCancel = true }; ov.Pop(); ov.SetSelection(sel); return ov; }

        static byte[] Shrink(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var img = Image.FromStream(ms);
            return Jpeg(img);
        }

        static byte[] Jpeg(Image img)
        {
            int w = img.Width, h = img.Height;
            if (w > 1600) { h = h * 1600 / w; w = 1600; }
            if (h > 1600) { w = Math.Max(1, w * 1600 / h); h = 1600; }
            using var outBmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(outBmp))
            {
                g.Clear(Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, w, h);
            }
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
            using var outMs = new MemoryStream();
            outBmp.Save(outMs, codec, ep);
            return outMs.ToArray();
        }
    }

    /// <summary>
    /// ✂ selection layer (owner 2026-11-21): covers the screen, dims it, and shows the rectangle being dragged. Excluded
    /// from screen sharing (WDA_EXCLUDEFROMCAPTURE, set on creation and again when shown), so neither the dimming nor the
    /// rectangle reaches the others — and a capture of the area gets the real pixels underneath. Esc / right click cancels.
    /// Done(rect in screen coordinates) or Done(null).
    /// </summary>
    sealed class CropOverlay : Form
    {
        readonly Screen scr;
        Point down; Rectangle sel; bool dragging, finished;
        /// <summary>Test: losing focus doesn't cancel.</summary>
        public bool NoAutoCancel;
        public event Action<Rectangle?> Done;

        public CropOverlay(Screen scr)
        {
            this.scr = scr ?? Screen.PrimaryScreen;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = this.scr.Bounds;
            BackColor = Color.Black;
            Opacity = 0.35;
            DoubleBuffered = true;
            KeyPreview = true;
            Cursor = Cursors.Default;                              // plain arrow: the shared screen shows the pointer, never a crosshair
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x20) { Cursor.Current = Cursors.Default; m.Result = (IntPtr)1; return; }   // WM_SETCURSOR: always the normal arrow
            base.WndProc(ref m);
        }

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8; return cp; } }   // TOOLWINDOW | TOPMOST

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Exclude("created"); }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) Exclude("shown"); }

        public string Hidden { get; private set; } = "";
        void Exclude(string why)
        {
            if (!IsHandleCreated) return;
            if (OverlayForm.Affinity(Handle) == "excluded") { Hidden = "excluded"; return; }
            Hidden = OverlayForm.ExcludeFromCapture(Handle);
            Log.Write($"crop layer capture protection ({why}): {Hidden}");
        }

        public void Pop()
        {
            if (!IsHandleCreated) CreateHandle();
            Exclude("pop");                                        // before it's ever drawn on screen
            Show();
            Bounds = scr.Bounds;
            try { Activate(); } catch { }
        }

        /// <summary>Test: show a selection without a mouse.</summary>
        public void SetSelection(Rectangle screenRect) { sel = new Rectangle(screenRect.X - Left, screenRect.Y - Top, screenRect.Width, screenRect.Height); ApplyHole(); Invalidate(); }

        void Finish(Rectangle? r)
        {
            if (finished) return;
            finished = true;
            Hide();
            try { Done?.Invoke(r); } catch (Exception e) { Log.Write("crop: " + e.Message); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Finish(null); return; }
            if (e.Button != MouseButtons.Left) return;
            down = e.Location; sel = Rectangle.Empty; dragging = true; Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            sel = Rectangle.FromLTRB(Math.Min(down.X, e.X), Math.Min(down.Y, e.Y), Math.Max(down.X, e.X), Math.Max(down.Y, e.Y));
            sel.Intersect(ClientRectangle);
            ApplyHole();
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!dragging || e.Button != MouseButtons.Left) return;
            dragging = false; Capture = false;
            if (sel.Width < 8 || sel.Height < 8) { Finish(null); return; }
            Finish(new Rectangle(Left + sel.X, Top + sel.Y, sel.Width, sel.Height));
        }

        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Finish(null); else base.OnKeyDown(e); }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!NoAutoCancel && !dragging && !finished && Visible) Finish(null); }

        /// <summary>The selected area is a hole: the owner sees it undimmed.</summary>
        void ApplyHole()
        {
            var rg = new Region(new Rectangle(0, 0, Width, Height));
            if (sel.Width > 0 && sel.Height > 0) rg.Exclude(sel);
            var old = Region; Region = rg; old?.Dispose();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            using var f = new Font("Segoe UI", 15f * DeviceDpi / 96f, GraphicsUnit.Pixel);
            using var wb = new SolidBrush(Color.White);
            g.DrawString("Drag over the part of the screen to send to the AI · Esc cancels · hidden from screen sharing", f, wb, 24, 20);
            if (sel.Width > 0 && sel.Height > 0)
                using (var pen = new Pen(Color.FromArgb(100, 200, 255), 3f))
                    g.DrawRectangle(pen, sel.X - 2, sel.Y - 2, sel.Width + 3, sel.Height + 3);       // just outside the hole
        }
    }
}
