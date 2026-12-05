using System.Text.Json;

namespace Jarvis
{
    /// <summary>Tray icon and menu, the window, the page bridge, the wake word and the background link.</summary>
    sealed class TrayApp : ApplicationContext
    {
        readonly Control ui = new Control();
        readonly NotifyIcon tray;
        readonly Icon icon;
        readonly MainForm main;
        readonly Settings settings = Settings.Load();
        readonly DeviceActions device;
        CancellationTokenSource recording;
        readonly Wake wake;
        readonly Link link;
        readonly Memory memory;
        readonly Loopback loopback = new Loopback();   // what the laptop plays: for listening memory and to keep it from waking Jarvis
        readonly ToolStripMenuItem wakeItem, startItem, memoryItem, mediaItem, meetItem, resumeItem;
        readonly ResumeJob resume;
        Keys resumeKey = Keys.None;
        EventWaitHandle resumeEv, resumeDry;   // Jarvis.exe --resume-now [--dry]
        readonly MeetingTranslate meeting;
        readonly HotKeys hotkeys;
        readonly System.Windows.Forms.Timer wakeResume = new System.Windows.Forms.Timer();
        bool wakePaused, orbBusy;

        OrbForm orb;
        public TrayApp(EventWaitHandle show, EventWaitHandle quit, bool background)
        {
            ui.CreateControl();
            icon = AppIcon(SystemInformation.SmallIconSize);

            if (!settings.AutoStartChosen) { try { AutoStart.Enabled = true; } catch { } settings.AutoStartChosen = true; settings.Save(); }
            else try { AutoStart.Refresh(); } catch { }

            var menu = new ContextMenuStrip();
            wakeItem = new ToolStripMenuItem("\"Hey Jarvis\"", null, (_, __) => ToggleWake()) { Checked = settings.Wake };
            memoryItem = new ToolStripMenuItem("Listening memory", null, (_, __) => SetMemory(!settings.Memory, settings.MemoryMedia)) { Checked = settings.Memory };
            mediaItem = new ToolStripMenuItem("Include laptop audio", null, (_, __) => SetMemory(settings.Memory, !settings.MemoryMedia)) { Checked = settings.MemoryMedia, Enabled = settings.Memory };
            meetItem = new ToolStripMenuItem("Meeting translate");
            meetItem.DropDownItems.Add("…");
            meetItem.DropDownOpening += (_, __) => BuildMeetingMenu();
            resumeItem = new ToolStripMenuItem("📄 Make resume for this job");
            resumeItem.DropDownItems.Add("…");
            resumeItem.DropDownOpening += (_, __) => BuildResumeMenu();
                        startItem = new ToolStripMenuItem("Start with Windows", null, (_, __) => { try { AutoStart.Enabled = !AutoStart.Enabled; } catch { } startItem.Checked = AutoStart.Enabled; }) { Checked = AutoStart.Enabled };
            menu.Items.AddRange(new ToolStripItem[]
            {
                new ToolStripMenuItem("Open", null, (_, __) => ShowMain()) { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) },
                new ToolStripMenuItem("Listen now", null, (_, __) => Summon()),
                new ToolStripMenuItem("Floating orb (always on screen)", null, (_, __) => orb?.Pin(!orb.Pinned)),
                resumeItem,
                new ToolStripSeparator(),
                wakeItem,
                memoryItem,
                mediaItem,
                meetItem,
                startItem,
                new ToolStripSeparator(),
                new ToolStripMenuItem($"Version {Const.Version}") { Enabled = false },
                new ToolStripMenuItem("Quit", null, (_, __) => Quit()),
            });
            menu.Opening += (_, __) => { startItem.Checked = AutoStart.Enabled; wakeItem.Checked = settings.Wake; memoryItem.Checked = settings.Memory; mediaItem.Checked = settings.MemoryMedia; mediaItem.Enabled = settings.Memory; };
            BoxOverlay.HideMenu(menu);                    // the tray menu is left out of screen sharing too
            tray = new NotifyIcon { Icon = icon, Text = "Jarvis", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
            tray.BalloonTipClicked += (_, __) =>
            {
                var u = DeviceActions.BalloonUrl; DeviceActions.BalloonUrl = null;
                if (!string.IsNullOrEmpty(u)) { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u) { UseShellExecute = true }); } catch { } }
                else ShowMain();
            };

            device = new DeviceActions((t, b) => tray.ShowBalloonTip(8000, t, string.IsNullOrEmpty(b) ? " " : b, ToolTipIcon.None));
            main = new MainForm(AppIcon(new Size(32, 32)));
            wake = new Wake(OnUi, () => main.SessionCookie(), loopback.NewReader());
            wake.Heard += OnWake;
            wake.Changed += UpdateTip;
            main.Message += OnPageMessage;

            wakeResume.Tick += (_, __) => { wakeResume.Stop(); if (recording == null) { wakePaused = false; ApplyWake(); SyncMemory(); } };

            orb = new OrbForm(settings);
            orb.Clicked += () => Summon(viaOrb: true);
            if (settings.Orb) orb.Pop();

            link = new Link(() => Ui(() => main.SessionCookie()), (a, args) => Ui(() => Run(a, args)));
            link.StateChanged += () => OnUi(UpdateTip);
            link.Start();

            memory = new Memory(() => Ui(() => main.SessionCookie()), loopback);
            memory.Changed += () => OnUi(UpdateTip);

            meeting = new MeetingTranslate(settings, () => Ui(() => main.SessionCookie()), loopback.NewReader(), OnUi, SyncLoopback);
            meeting.Changed += () => OnUi(UpdateTip);
            hotkeys = new HotKeys();
            hotkeys.Add(Keys.T, meeting.HotkeyShow);
            hotkeys.Add(Keys.M, meeting.ResetPlaces);
            resume = new ResumeJob(() => Ui(() => main.SessionCookie()), device);
            ApplyResumeKey();
            ScreenRead.Init();

            ThreadPool.RegisterWaitForSingleObject(show, (_, __) => OnUi(ShowMain), null, -1, false);
            resumeEv = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\JarvisResume");
            resumeDry = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\JarvisResumeDry");
            ThreadPool.RegisterWaitForSingleObject(resumeEv, (_, __) => OnUi(() => resume.Start()), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(resumeDry, (_, __) => OnUi(() => resume.Start(true)), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(quit, (_, __) => OnUi(Quit), null, -1, true);

            ApplyWake();
            memory.Apply(settings.Memory, settings.MemoryMedia);
            if (!background) ShowMain();
            Log.Write($"started {Const.Version} background={background}");
        }

        // ------------------------------------------------------------------ resume for this job
        /// <summary>Also reachable from outside: Jarvis.exe --resume-now [--dry] (named events, see Program).</summary>
        public void ResumeNow(bool dry = false) => resume.Start(dry);

        void ApplyResumeKey()
        {
            if (resumeKey != Keys.None) hotkeys.Remove(resumeKey);
            resumeKey = Keys.None;
            var k = (settings.ResumeKey ?? "").Trim().ToUpperInvariant();
            if (k.Length == 1 && char.IsLetterOrDigit(k[0]) && Enum.TryParse<Keys>(char.IsDigit(k[0]) ? "D" + k : k, out var key))
            {
                if (key == Keys.T || key == Keys.M) { Log.Write("resume hotkey: Ctrl+Alt+" + k + " is used by meeting translate"); return; }
                if (hotkeys.Add(key, () => resume.Start())) resumeKey = key;
            }
        }

        void BuildResumeMenu()
        {
            var d = resumeItem.DropDownItems;
            d.Clear();
            d.Add(new ToolStripMenuItem("Make it from the window behind" + (resumeKey != Keys.None ? $"\tCtrl+Alt+{settings.ResumeKey}" : ""), null, (_, __) => resume.Start())
                { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) });
            d.Add(new ToolStripMenuItem("Tip: select the job text first to use exactly that") { Enabled = false });
            if (!string.IsNullOrEmpty(ResumeJob.LastLink))
                d.Add(new ToolStripMenuItem("Open the last resume", null, (_, __) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ResumeJob.LastLink) { UseShellExecute = true }); } catch { } }));
            if (ResumeJob.Last.Count > 0)
                d.Add(new ToolStripMenuItem("Open the PDFs folder", null, (_, __) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(ResumeJob.Last[^1])) { UseShellExecute = true }); } catch { } }));
            d.Add(new ToolStripSeparator());
            var hk = new ToolStripMenuItem("Hotkey");
            foreach (var k in new[] { "R", "J", "Y", "K", "" })
                hk.DropDownItems.Add(new ToolStripMenuItem(k == "" ? "Off" : "Ctrl+Alt+" + k, null, (_, __) =>
                {
                    settings.ResumeKey = k; settings.Save(); ApplyResumeKey();
                    if (k != "" && resumeKey == Keys.None) MessageBox.Show($"Ctrl+Alt+{k} is taken by another app. Pick another one.", "Jarvis");
                }) { Checked = (settings.ResumeKey ?? "") == k });
            d.Add(hk);
        }

        public void OnUi(Action a) { if (ui.IsHandleCreated) ui.BeginInvoke(a); }

        /// <summary>Runs f on the UI thread and returns its result to any thread.</summary>
        Task<T> Ui<T>(Func<Task<T>> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            OnUi(async () => { try { tcs.SetResult(await f()); } catch (Exception e) { tcs.SetException(e); } });
            return tcs.Task;
        }

        void ShowMain() => main.ShowDocked();

        // ------------------------------------------------------------------ page bridge
        async void OnPageMessage(string raw)
        {
            string id = null;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    using var inner = JsonDocument.Parse(root.GetString());
                    root = inner.RootElement.Clone();
                }
                id = root.Str("id");
                var action = root.Str("action");
                if (action == null) return;
                var data = await Run(action, root.Prop("args").Clone());
                main.Send(J.S(new { id, ok = true, data }));
            }
            catch (ActionError e) { main.Send(J.S(new { id, ok = false, error = e.Message })); }
            catch (Exception e)
            {
                Log.Write("bridge: " + e);
                main.Send(J.S(new { id, ok = false, error = e.Message }));
            }
        }

        async Task<object> Run(string action, JsonElement args)
        {
            switch (action)
            {
                case "info":
                    return new { platform = "windows", device = "laptop", name = Device.Name, version = Const.Version, id = Device.Id, caps = Const.Caps };
                case "listen.record":
                {
                    wakeResume.Stop();
                    wakePaused = true;
                    await wake.Set(false);                 // the detector lets go of the mic while you speak
                    recording?.Cancel();
                    var cts = recording = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    SyncMemory();
                    try
                    {
                        var wav = await Mic.RecordTurn((int)(args.Num("waitMs") ?? 9000), cts.Token);
                        return new { wav = wav == null ? null : Convert.ToBase64String(wav) };
                    }
                    finally { if (recording == cts) recording = null; ResumeWakeSoon(1500); SyncMemory(); }
                }
                case "listen.stop":
                    recording?.Cancel();
                    return null;
                case "wake.set":
                    settings.Wake = args.Bool("on");
                    settings.Save();
                    wakeItem.Checked = settings.Wake;
                    ApplyWake();
                    return new { on = settings.Wake };
                case "wake.get":
                    return new { on = settings.Wake, running = wake.Running, problem = wake.Problem, laptopAudio = loopback.State, stats = wake.Stats() };
                case "orb":
                {
                    var m = args.Str("mode");
                    orb.Update(m, args.Str("heard"), args.Str("said"));
                    bool busy = !string.IsNullOrEmpty(m) && m != "idle";
                    if (busy != orbBusy) { orbBusy = busy; SyncMemory(); wake.Speaking(busy); }
                    return null;
                }
                case "ambient.status":
                    return memory.Info(wake.Stats());
                case "ambient.set":
                {
                    bool on = settings.Memory, media = settings.MemoryMedia;
                    var v = args.Prop("on"); if (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) on = v.GetBoolean();
                    v = args.Prop("media"); if (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) media = v.GetBoolean();
                    SetMemory(on, media);
                    return memory.Info(wake.Stats());
                }
                case "meetingtranslate.status":
                    return meeting.Status();
                case "meetingtranslate.set":
                    return meeting.Set(args);
                case "meetingtranslate.start":
                    meeting.StartNow();
                    return meeting.Status();
                case "meetingtranslate.rendertest":
                    return meeting.RenderTest(args);
                case "meetingtranslate.simulate":
                    return await meeting.Simulate(args);
                case "meetingtranslate.bench":
                    return await meeting.Bench(args);
                case "meetingtranslate.sttbench":
                    return await meeting.SttBench(args);
                case "meetingtranslate.capturetest":
                    return await meeting.CaptureTest(args);
                case "meetingtranslate.probe":
                    return await meeting.Probe(args.Str("exe"));
                case "meetingtranslate.stop":
                    meeting.StopNow();
                    return meeting.Status();
                case "bubble.show": orb.Pin(true); return null;
                case "bubble.hide": orb.Pin(false); return null;
                case "screen.context":
                    return await Task.Run(ScreenRead.Read);
                default:
                    return await device.Run(action, args);
            }
        }

        // ------------------------------------------------------------------ wake word
        void OnWake()
        {
            if (recording != null) return;
            Log.Write("wake");
            Summon(true);
        }

        /// <summary>Show the window and let the page start listening; wake detection pauses until that session ends.</summary>
        void Summon() => Summon(false);

        /// <summary>"Hey Jarvis" or a click on the orb: talk through the orb (no big window) unless the window is already open.</summary>
        void Summon(bool viaOrb)
        {
            if (main.Visible) ShowMain(); else orb.Pop();
            wakePaused = true;
            ApplyWake();
            SyncMemory();
            main.Send(J.S(new { @event = "wake" }));
            ResumeWakeSoon(10000);                     // if the page never starts listening
        }

        void ResumeWakeSoon(int ms)
        {
            wakeResume.Stop();
            wakeResume.Interval = ms;
            wakeResume.Start();
        }

        void ApplyWake()
        {
            _ = wake.Set(settings.Wake && !wakePaused);
            SyncLoopback();
        }

        /// <summary>Laptop audio capture runs while "Hey Jarvis" is on (so the laptop's own sound can't wake it) or memory includes it.</summary>
        void SyncLoopback()
        {
            bool need = settings.Wake || (settings.Memory && settings.MemoryMedia) || meeting?.NeedsSystemLoopback == true;
            if (need && !loopback.Running) loopback.Start();
            else if (!need && loopback.Running) Task.Run(loopback.Stop);
        }

        // ------------------------------------------------------------------ listening memory
        void SetMemory(bool on, bool media)
        {
            settings.Memory = on;
            settings.MemoryMedia = media;
            settings.Save();
            memoryItem.Checked = on;
            mediaItem.Checked = media;
            mediaItem.Enabled = on;
            memory.Apply(on, media);
            SyncLoopback();
        }

        /// <summary>While Jarvis listens to a command or talks, listening memory holds (that's a conversation with Jarvis).</summary>
        void SyncMemory() => memory?.Hold(recording != null || wakePaused || orbBusy);

        void ToggleWake()
        {
            settings.Wake = !settings.Wake;
            settings.Save();
            wakeItem.Checked = settings.Wake;
            ApplyWake();
        }

        void UpdateTip()
        {
            string tip;
            if (wake.Problem != null && settings.Wake) tip = "Jarvis · Windows speech isn't available: " + wake.Problem;
            else if (!settings.Wake) tip = "Jarvis · \"Hey Jarvis\" off";
            else tip = wake.Running ? "Jarvis · say \"Hey Jarvis\"" : "Jarvis · listening paused";
            if (memory != null) tip += " · " + memory.Short;
            if (meeting?.Running == true) tip += " · translating " + meeting.AppName;
            if (link != null && link.State != "connected") tip += " · link " + link.State;
            tray.Text = tip.Length > 127 ? tip.Substring(0, 127) : tip;
        }

        // ------------------------------------------------------------------ meeting translate menu
        void BuildMeetingMenu()
        {
            var d = meetItem.DropDownItems;
            d.Clear();
            d.Add(new ToolStripMenuItem(meeting.Running ? $"Stop translating {meeting.AppName}" : "Start translating now", null,
                (_, __) => { if (meeting.Running) meeting.StopNow(); else meeting.StartNow(); }) { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) });
            d.Add(new ToolStripMenuItem("Show the boxes\tCtrl+Alt+T", null, (_, __) => meeting.HotkeyShow()) { Checked = meeting.Overlay.CaptionsOn, Enabled = meeting.Running });
            d.Add(new ToolStripMenuItem("Boxes back to the default place\tCtrl+Alt+M", null, (_, __) => meeting.ResetPlaces()));
            d.Add(new ToolStripMenuItem(meeting.CaptionsPaused ? "▶ Resume captions" : "⏸ Pause captions", null, (_, __) => meeting.SetCaptionsPaused(!meeting.CaptionsPaused)) { Enabled = meeting.Running, Checked = meeting.CaptionsPaused });
            d.Add(new ToolStripMenuItem(meeting.SuggestPaused ? "▶ Resume suggestions" : "⏸ Pause suggestions", null, (_, __) => meeting.SetSuggestPaused(!meeting.SuggestPaused)) { Enabled = meeting.Running, Checked = meeting.SuggestPaused });
            d.Add(new ToolStripSeparator());
            var mode = new ToolStripMenuItem("When a meeting starts");
            foreach (var (k, l) in new[] { ("ask", "Ask me"), ("auto", "Translate automatically"), ("off", "Off") })
                mode.DropDownItems.Add(new ToolStripMenuItem(l, null, (_, __) => { settings.MeetMode = k; meeting.Changed2(); }) { Checked = meeting.Mode == k });
            d.Add(mode);
            var from = new ToolStripMenuItem($"They speak: {MeetingTranslate.LangName(meeting.From)}");
            var to = new ToolStripMenuItem($"Translate to: {MeetingTranslate.LangName(meeting.To)}");
            foreach (var (k, l) in MeetingTranslate.Languages)
            {
                from.DropDownItems.Add(new ToolStripMenuItem(l, null, (_, __) => { settings.MeetFrom = k; meeting.Changed2(); }) { Checked = meeting.From == k });
                if (k != "auto") to.DropDownItems.Add(new ToolStripMenuItem(l, null, (_, __) => { settings.MeetTo = k; meeting.Changed2(); }) { Checked = meeting.To == k });
            }
            d.Add(from);
            d.Add(to);
            d.Add(new ToolStripSeparator());
            var cap = new ToolStripMenuItem("Captions box");
            meeting.Overlay.Look.AddItems(cap.DropDownItems, meeting.Changed2);
            cap.DropDownItems.Add(new ToolStripMenuItem("Show the original text too", null, (_, __) => { settings.MeetOriginal = !settings.MeetOriginal; meeting.Changed2(); }) { Checked = settings.MeetOriginal });
            var live = new ToolStripMenuItem("Live words while they talk");
            foreach (var (k, l) in new[] { ("auto", "Fastest (measured)"), ("local", "On this laptop"), ("server", "On the Jarvis server") })
                live.DropDownItems.Add(new ToolStripMenuItem(l, null, (_, __) => { settings.MeetQuick = k; meeting.Changed2(); }) { Checked = settings.MeetQuick == k });
            cap.DropDownItems.Add(live);
            cap.DropDownItems.Add(new ToolStripMenuItem("Use the graphics card (faster)" + (WhisperRt.Device != null ? " · " + WhisperRt.Device : ""), null, (_, __) =>
            {
                settings.MeetGpu = !settings.MeetGpu; WhisperRt.Allowed = settings.MeetGpu; meeting.Changed2();
                if (!settings.MeetGpu || !WhisperRt.VulkanOrder) MessageBox.Show("Takes effect after Jarvis restarts.", "Jarvis");
            }) { Checked = settings.MeetGpu });
            if (ModelStore.Progress.Length > 0) cap.DropDownItems.Add(new ToolStripMenuItem(ModelStore.Progress) { Enabled = false });
            d.Add(cap);
            var sug = new ToolStripMenuItem("Suggestions box + assistant (chat)");
            sug.DropDownItems.Add(new ToolStripMenuItem("Open the assistant", null, (_, __) => meeting.OpenAssistant()) { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) });
            sug.DropDownItems.Add(new ToolStripMenuItem("Suggest replies after each line", null, (_, __) => { settings.MeetSuggest = !settings.MeetSuggest; meeting.Changed2(); }) { Checked = settings.MeetSuggest });
            new Look(settings, true).AddItems(sug.DropDownItems, meeting.Changed2);
            var ai = new ToolStripMenuItem("AI");
            foreach (var (k, l) in new[] { ("auto", "Free models (FreeLLM), Claude on this laptop when they are slow"), ("claude", "Claude on this laptop only"), ("server", "Free models (FreeLLM) only") })
                ai.DropDownItems.Add(new ToolStripMenuItem(l, null, (_, __) => { settings.MeetSuggestAi = k; meeting.Changed2(); }) { Checked = (settings.MeetSuggestAi ?? "auto") == k });
            sug.DropDownItems.Add(ai);
            d.Add(sug);
            d.Add(new ToolStripSeparator());
            d.Add(new ToolStripMenuItem(OverlayForm.Hidden == "excluded" ? "The boxes are hidden from screen sharing" : "Hidden from sharing: " + OverlayForm.Hidden) { Enabled = false });
        }

        // ------------------------------------------------------------------ icon
        /// <summary>The arc-reactor icon from the exe (jarvis.ico) at the given size; a drawn ring if that fails.</summary>
        public static Icon AppIcon(Size size)
        {
            try
            {
                using var s = typeof(TrayApp).Assembly.GetManifestResourceStream("jarvis.ico");
                if (s != null) return new Icon(s, size);
            }
            catch { }
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var pen = new Pen(Color.FromArgb(70, 216, 255), 5);
                g.DrawEllipse(pen, 4, 4, 24, 24);
                using var core = new SolidBrush(Color.FromArgb(200, 245, 255));
                g.FillEllipse(core, 11, 11, 10, 10);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        void Quit()
        {
            try { tray.Visible = false; } catch { }
            try { link.Stop(); } catch { }
            try { recording?.Cancel(); } catch { }
            try { _ = wake.Set(false); } catch { }
            try { memory.Apply(false, settings.MemoryMedia); } catch { }
            try { meeting.Dispose(); } catch { }
            try { hotkeys.Dispose(); } catch { }
            try { loopback.Stop(); } catch { }
            main.Quitting = true;
            try { main.Close(); main.Dispose(); } catch { }
            ExitThread();
        }
    }
}
