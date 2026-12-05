using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Jarvis
{
    /// <summary>
    /// Meeting translate (owner, 2026-11-21): the laptop twin of the phone's "Call translate". Live captions of what the
    /// OTHER people say in Teams, Zoom, Google Meet and other call apps, translated (default German -> English).
    ///  - a meeting = a call app using the microphone (MeetingDetect, every 2 s); mode ask (card) | auto | off
    ///  - audio = only that app's own sound (AppAudio, process loopback), never the owner's mic
    ///  - energy VAD cuts speech into phrases (pause ~480 ms, max 6 s). While they talk, every ~800 ms the phrase so far
    ///    gets a quick pass (whisper base on the laptop or the VM, whichever is measured faster) + Google translation: the
    ///    live line. At the phrase end: one more quick pass, then the final line (VM small model, POST /api/meeting/caption)
    ///  - captions box and suggested-replies box (Boxes.cs, invisible to screen sharing, movable); replies from Claude Code
    ///    on the laptop or the server (Suggest.cs); stops ~5 s after the meeting ends
    ///  - 2026-11-21 v3: with a GPU (Vulkan) the live words run every ~300 ms on the laptop's GPU and the final line is made
    ///    there too (MeetFinalModel, e.g. large-v3-turbo) instead of the VM; suggestions stream in reply by reply; ⏸ per box
    /// </summary>
    sealed class MeetingTranslate
    {
        // owner 2026-11-21: only German, English, Hindi (speeds things up, avoids wrong detection). "Any" auto-detects AMONG these three.
        public static readonly (string code, string name)[] Languages =
        {
            ("de", "German"), ("en", "English"), ("hi", "Hindi"), ("auto", "Any (de/en/hi)"),
        };
        /// <summary>The only languages meeting translate uses (speech + translation). "Any" picks among these.</summary>
        public static readonly string[] Three = { "de", "en", "hi" };
        public static string LangName(string code) => Languages.FirstOrDefault(l => l.code == Short(code)).name ?? code;
        static string Short(string c) { c = (c ?? "").Trim().ToLowerInvariant(); return c.StartsWith("auto") ? "auto" : c.Length > 2 ? c[..2] : c; }
        /// <summary>Keep a language within {de, en, hi}: anything else becomes null (ignored / falls back).</summary>
        static string Clamp3(string c) { c = Short(c); return Array.IndexOf(Three, c) >= 0 ? c : null; }

        readonly Settings settings;
        readonly Func<Task<string>> cookieRaw;
        string tokCache; long tokAt;
        readonly Loopback.Reader reader;
        readonly Action<Action> onUi;
        readonly Action syncLoopback;
        public readonly CaptionOverlay Overlay;
        public readonly SuggestBox SugBox;
        public readonly ChatPanel Panel;
        public readonly MeetingAssistant Assistant;
        public readonly ReplySuggester Suggester;
        bool panelAuto;
        // one client, kept-alive connections (no TLS handshake per partial)
        readonly HttpClient http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5), PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            ConnectTimeout = TimeSpan.FromSeconds(6), MaxConnectionsPerServer = 6,
        }) { Timeout = TimeSpan.FromSeconds(45) };
        readonly Thread poll;
        volatile bool quit;
        int scanning;

        AppAudio audio;
        MeetingApp app;                    // null while running = all the laptop's sound (manual start without a call app)
        bool manual;
        int session;
        long aliveAt, startedAt;
        /// <summary>Owner 2026-11-21: a meeting ends only after this long with no sign of it (was 5 s: normal pauses ended it).</summary>
        const int MeetEndGraceMs = 22000;
        // the same meeting coming back within 60 s keeps its chat / suggestions (same saved log)
        MeetingLog curLog, resumeLog; string resumeName; long resumeAt;
        string dismissedKey; long dismissedSeen;
        AskCard ask; long askSeen;
        List<MeetingApp> detected = new List<MeetingApp>();
        public bool Running { get; private set; }
        public bool NeedsSystemLoopback { get; private set; }
        public string LastError { get; private set; } = "";
        int lineId, finals, fails, sessionFinals;
        long lastMs;
        readonly List<(string src, string dst)> context = new List<(string, string)>();
        public event Action Changed;

        public MeetingTranslate(Settings settings, Func<Task<string>> cookie, Loopback.Reader reader, Action<Action> onUi, Action syncLoopback)
        {
            this.settings = settings;
            this.cookieRaw = cookie;
            this.reader = reader;
            this.onUi = onUi;
            this.syncLoopback = syncLoopback;
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"JarvisApp/windows/{Const.Version}");
            Overlay = new CaptionOverlay(settings);
            Overlay.HideAsked += () => { SugBox.BoxShown = false; SugBox.Touch(); Changed?.Invoke(); };
            Overlay.PauseClicked += () => SetCaptionsPaused(!CaptionsPaused);
            // ✕ on the caption box (owner 2026-11-21): stop translating entirely — audio capture, speech models (GPU) and
            // suggestions all end; ⏸ is the pause. Ctrl+Alt+T / the tray start it again.
            Overlay.CloseClicked += () =>
            {
                if (!Running || simLog != null) return;
                if (app != null) { dismissedKey = app.Key; dismissedSeen = Environment.TickCount64; }
                Stop("caption box closed (✕)");
            };
            Overlay.OpenChat += () => Panel.Open(true);
            Overlay.MenuChanged += Changed2;
            SugBox = new SuggestBox(settings);
            SugBox.PauseClicked += () => SetSuggestPaused(!SuggestPaused);
            SugBox.OpenChat += () => Panel.Open(true);
            SugBox.TurnOff += () => { settings.MeetSuggest = false; Changed2(); };
            SugBox.MenuChanged += Changed2;
            WhisperRt.Allowed = settings.MeetGpu;
            WhisperRt.Choice = settings.MeetGpuDevice;
            Assistant = new MeetingAssistant(settings, this.cookie, http);
            Panel = new ChatPanel(settings, Assistant, () => Overlay.Target);
            Panel.MenuChanged += Changed2;
            Panel.PauseSuggestClicked += () => SetSuggestPaused(!SuggestPaused);
            Suggester = new ReplySuggester(settings, this.cookie, http, () => settings.MeetNotes);
            Suggester.Got += (r, engine, s) => onUi(() =>
            {
                if (s != session || r == null) return;
                Sim($"replies ({engine}, {Suggester.LastMs} ms): " + string.Join(" | ", r.Select(x => x.say + " = " + x.meaning)));
                // the suggestions stream into the chat panel (Begin/Reply/End below); nothing more to add here.
            });
            // owner 2026-11-21: the suggested replies live in the chat panel again (not a separate box), streamed in like before.
            Suggester.Begin += (s, id, line) => onUi(() => { if (s == session && simLog == null) Panel.BeginSuggest(id, line); });
            Suggester.Reply += (s, id, say, meaning, engine, ms) =>
            {
                Sim($"reply {id} ({engine}, {ms} ms after the final line): {say} = {meaning}");
                onUi(() => { if (s == session && simLog == null) Panel.AddSuggest(id, say, meaning, engine, ms); });
            };
            Suggester.End += (s, id, engine, ms) => onUi(() => { if (s == session && simLog == null) Panel.EndSuggest(id, engine, ms); });
            ModelStore.Changed += () => onUi(() => { if (Running && ModelStore.Progress.Length > 0) Overlay.Status(ModelStore.Progress + " (once)", 3000); });
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPower;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplay;
            // the GPU runtime + the final-line model before the first meeting (downloads once, in the background)
            new Thread(() =>
            {
                Thread.Sleep(60000);
                try
                {
                    if (Mode == "off" || !settings.MeetGpu) return;
                    WhisperRt.Natives();
                    if (WhisperRt.VulkanOrder) { ModelStore.Ensure(settings.MeetLiveModel).Wait(); ModelStore.Ensure(settings.MeetFinalModel).Wait(); }
                }
                catch (Exception e) { Log.Write("meeting models: " + e.Message); }
            }) { IsBackground = true, Name = "jarvis-meeting-models", Priority = ThreadPriority.BelowNormal }.Start();
            // a dedicated thread (Core Audio session COM objects): scan every 2 s
            poll = new Thread(() => { Thread.Sleep(4000); while (!quit) { Poll(); Thread.Sleep(2000); } }) { IsBackground = true, Name = "jarvis-meeting-detect" };
            poll.SetApartmentState(ApartmentState.STA);         // like Audio.cs on the UI thread (MTA casts failed on the laptop)
            poll.Start();
            // one-off probe: does the same scan work on an MTA thread too (process loopback runs on one)
            var probe = new Thread(() => { Thread.Sleep(9000); MeetingDetect.LastError = ""; MeetingDetect.Scan(); Log.Write("meeting detect MTA probe: " + (MeetingDetect.LastError.Length == 0 ? "ok" : MeetingDetect.LastError)); }) { IsBackground = true };
            probe.SetApartmentState(ApartmentState.MTA);
            probe.Start();
        }

        /// <summary>The login cookie, read from WebView2 at most once a minute (reading it costs a UI-thread round trip).</summary>
        async Task<string> cookie()
        {
            long now = Environment.TickCount64;
            if (tokCache != null && now - tokAt < 60000) return tokCache;
            var t = await cookieRaw();
            if (!string.IsNullOrEmpty(t)) { tokCache = t; tokAt = now; }
            return t;
        }

        // "Any (detect)": Whisper's language detection costs ~1 s per pass on the VM (measured 2026-11-21: 2.5 s instead of 1.4 s),
        // so once two final lines agree, that language is used for every pass; every 8th final line detects again
        string sticky;
        readonly List<string> seenLangs = new List<string>();
        /// <summary>The language passes are sent with: the setting, or the language detected in "Any" mode.</summary>
        string Lang => From != "auto" ? From : sticky ?? "auto";

        void NoteLang(string lang, int s)
        {
            if (From != "auto") return;
            lang = Clamp3(lang);                            // only de / en / hi count: a 4th language never becomes the meeting's language
            if (lang == null) return;
            seenLangs.Add(lang);
            while (seenLangs.Count > 3) seenLangs.RemoveAt(0);
            string now = seenLangs.Count >= 2 && seenLangs[^1] == seenLangs[^2] ? seenLangs[^1] : sticky;
            if (now == sticky) return;
            sticky = now;
            if (now != null && settings.MeetHeard != now) { settings.MeetHeard = now; settings.Save(); }
            Log.Write("meeting translate: they speak " + (now ?? "?") + " (detected)");
            quick?.SetLanguage(now ?? "auto");
            fin?.SetLanguage(now ?? "auto");
        }

        // owner 2026-11-21: source is de / en / hi or "auto" (among the three); target is de / en / hi (default en).
        public string From { get { var f = Short(settings.MeetFrom); return f == "auto" ? "auto" : Clamp3(f) ?? "de"; } }
        public string To => Clamp3(settings.MeetTo) ?? "en";
        public string Mode => settings.MeetMode is "ask" or "auto" or "off" ? settings.MeetMode : "ask";
        public string AppName => Running ? app?.Name ?? "laptop audio" : "";

        // ------------------------------------------------------------------ detection
        void Poll()
        {
            if (Mode == "off" && !Running) return;
            if (Interlocked.Exchange(ref scanning, 1) == 1) return;
            try
            {
                var list = MeetingDetect.Scan();
                onUi(() => OnScan(list));
            }
            catch (Exception e) { Log.Write("meeting poll: " + e.Message); }
            finally { Interlocked.Exchange(ref scanning, 0); }
        }

        void OnScan(List<MeetingApp> list)
        {
            var before = string.Join(",", detected.Select(d => d.ToString()));
            detected = list;
            var now = string.Join(",", list.Select(d => d.ToString()));
            if (now != before) Log.Write("meeting detect: " + (now.Length == 0 ? "nothing" : now));
            long t = Environment.TickCount64;

            if (dismissedKey != null)
            {
                if (list.Any(x => x.Key == dismissedKey && (x.Mic || x.Audio))) dismissedSeen = t;
                else if (t - dismissedSeen > 5000) dismissedKey = null;
            }

            if (Running)
            {
                if (app == null) return;                                  // manual, all laptop sound: until stopped
                // match by pid, else by app key / name: a browser's audio-service or tab process can change mid-call
                var same = list.FirstOrDefault(x => x.Pid == app.Pid)
                        ?? list.FirstOrDefault(x => x.Key == app.Key)
                        ?? list.FirstOrDefault(x => x.Name == app.Name && x.Browser == app.Browser);
                bool alive = same != null && (same.Mic || same.Audio || same.Browser);
                // a Meet / Teams / Zoom tab stays alive while its meeting window is open, even when nobody talks (no audio session)
                if (!alive && app.Browser && MeetingDetect.MeetingWindowOpen(app)) alive = true;
                if (alive)
                {
                    aliveAt = t;
                    if (same != null) { app.Pid = same.Pid; if (same.Window != IntPtr.Zero) app.Window = same.Window; }
                }
                else if (t - aliveAt > MeetEndGraceMs && t - startedAt > 8000)
                    Stop($"meeting ended: no mic, sound{(app.Browser ? " or meeting window" : "")} from {app.Name} for {(t - aliveAt) / 1000} s");
                return;
            }

            // a call app using the mic, or a meeting tab (Meet / Teams web / Zoom web title) playing sound: Edge/Chrome often don't show up
            // in Windows' microphone list (2026-11-21: Google Meet in Edge was seen with sound only and never asked)
            var m = list.FirstOrDefault(x => (x.Mic || x.Browser && x.Audio) && x.Key != dismissedKey);
            if (m == null)
            {
                if (ask != null && t - askSeen > 5000) { var a = ask; ask = null; a.Answer(false); }
                return;
            }
            switch (Mode)
            {
                case "auto":
                    Start(m, false);
                    break;
                case "ask":
                    if (ask != null) { askSeen = t; return; }
                    askSeen = t;
                    var key = m.Key;
                    var screen = m.Window != IntPtr.Zero ? Screen.FromHandle(m.Window) : Screen.PrimaryScreen;
                    ask = new AskCard("Translate this meeting?", $"{m.Name} · {LangName(From)} → {LangName(To)}  (captions hidden from screen sharing)", screen, ok =>
                    {
                        ask = null;
                        if (ok) Start(detected.FirstOrDefault(x => x.Key == key) ?? m, false);
                        else { dismissedKey = key; dismissedSeen = Environment.TickCount64; }
                        Changed?.Invoke();
                    });
                    ask.Pop();
                    Log.Write("meeting translate: asking for " + m);
                    break;
            }
        }

        // ------------------------------------------------------------------ start / stop
        /// <summary>Tray / hotkey / remote: the call app in a meeting now (mic first, then sound), else all laptop sound.</summary>
        public void StartNow()
        {
            if (Running) return;
            List<MeetingApp> list = null;
            var th = new Thread(() => list = MeetingDetect.Scan()) { IsBackground = true };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            th.Join(4000);
            list ??= detected;
            detected = list;
            var m = list.FirstOrDefault(x => x.Mic) ?? list.FirstOrDefault(x => x.Audio);
            Start(m, true);
        }

        public void StopNow()
        {
            if (!Running) return;
            if (app != null) { dismissedKey = app.Key; dismissedSeen = Environment.TickCount64; }
            Stop("stopped by you");
        }

        void Start(MeetingApp m, bool byHand)
        {
            if (Running) Stop("restart");
            if (ask != null) { var a = ask; ask = null; a.Close(); }
            app = m; manual = byHand; Running = true;
            int s = ++session;
            aliveAt = startedAt = Environment.TickCount64;
            lock (queue) queue.Clear();
            ResetVad();
            context.Clear(); fails = 0; ewLocal = ewVm = -1; partialCount = 0; seenLangs.Clear(); sessionFinals = 0;
            sticky = From == "auto" ? Clamp3(settings.MeetHeard) : null;          // the language of the last meeting, checked by the first final lines
            var scr = m != null && m.Window != IntPtr.Zero ? Screen.FromHandle(m.Window) : Screen.FromPoint(Cursor.Position);
            Overlay.Target = scr;
            Overlay.Placeholder = $"Listening to {(m?.Name ?? "laptop audio")} · {LangName(From)} → {LangName(To)}";
            CaptionsPaused = SuggestPaused = false;                         // pause is per meeting
            Overlay.IsPaused = false; SugBox.IsPaused = false;
            Overlay.Running = true;
            Overlay.CaptionsOn = true;
            Overlay.Clear();
            SugBox.Target = scr;
            SugBox.Running = false; SugBox.BoxShown = false;                // owner 2026-11-21: suggestions are back in the chat panel, no separate box
            SugBox.Clear();
            // the same meeting back within 60 s (it ended by mistake / was restarted): keep its chat + suggestions
            bool resume = m != null && resumeLog != null && resumeName == m.Name && Environment.TickCount64 - resumeAt < 60000;
            curLog = resume ? resumeLog : MeetingLog.Create(m?.Name ?? "laptop audio");
            resumeLog = null;
            if (resume) Log.Write("meeting translate: same meeting resumed within 60 s, chat and suggestions kept");
            Panel.StartMeeting(curLog);
            Panel.SetPaused(false);
            // the chat panel is the suggestions window again: auto-open it at meeting start (when suggestions are on)
            if (settings.MeetSuggest) { Panel.Open(false); panelAuto = true; } else panelAuto = false;
            Suggester.Start(s, From, To);
            _ = Task.Run(() => LoadQuick(s));
            _ = Task.Run(Warm);
            var a2 = new AppAudio(m?.Pid ?? 0, reader, need => onUi(() => { NeedsSystemLoopback = need && Running; syncLoopback(); }));
            a2.Frame += f => OnFrame(f, s);
            audio = a2;
            a2.Start();
            _ = Task.Run(() => Worker(s));
            _ = Task.Run(() => PartialLoop(s));
            Overlay.Status($"Translating {(m?.Name ?? "laptop audio")} · drag to move · ⚙ settings · ⏸ pause · ✕ stop · Ctrl+Alt+T hides", 7000);
            // tell which capture won once it's known
            Task.Delay(1500).ContinueWith(_ => onUi(() => { if (session == s && audio?.Mode == "system" && m != null) Overlay.Status($"Hearing all laptop sound ({m.Name}'s own sound couldn't be captured)", 6000); }));
            Log.Write($"meeting translate: start {(m?.ToString() ?? "all laptop sound")}{(byHand ? " (by hand)" : "")}, {From} -> {To}");
            Changed?.Invoke();
        }

        public void Stop(string why)
        {
            if (!Running) return;
            Running = false;
            session++;
            var a = audio; audio = null;
            if (a != null) Task.Run(a.Dispose);
            NeedsSystemLoopback = false;
            syncLoopback();
            Overlay.Running = false; Overlay.Touch();
            SugBox.Running = false; SugBox.Touch();
            Suggester.Stop();
            Assistant.Stop();
            if (simLog == null)
            {
                Panel.EndMeeting();
                if (panelAuto && !Panel.ContainsFocus) Panel.Hide();
            }
            var q = quick; quick = null;
            if (q != null) Task.Run(q.Dispose);
            var fq = fin; fin = null;
            if (fq != null) Task.Run(fq.Dispose);
            lock (queue) queue.Clear();
            Log.Write($"meeting translate: stop ({why}), {finals} line(s)");
            if (curLog != null && app != null) { resumeLog = curLog; resumeName = app.Name; resumeAt = Environment.TickCount64; }
            curLog = null;
            app = null;
            Changed?.Invoke();
        }

        // ------------------------------------------------------------------ pause (owner 2026-11-21: ⏸ on each box; boxes and text stay)
        public bool CaptionsPaused { get; private set; }
        public bool SuggestPaused { get; private set; }

        /// <summary>⏸ captions: no transcribing / translating (no CPU / GPU work), the box keeps its lines. ▶ resumes.</summary>
        public void SetCaptionsPaused(bool on)
        {
            if (CaptionsPaused == on) return;
            CaptionsPaused = on;
            ResetVad();
            lock (queue) queue.Clear();
            Overlay.IsPaused = on; Overlay.Touch();
            Log.Write("meeting translate: captions " + (on ? "paused" : "resumed"));
            Changed?.Invoke();
        }

        /// <summary>⏸ suggestions: the AI isn't asked any more, the box keeps its suggestions. ▶ resumes.</summary>
        public void SetSuggestPaused(bool on)
        {
            if (SuggestPaused == on) return;
            SuggestPaused = on;
            SugBox.IsPaused = on; SugBox.Touch();
            Panel.SetPaused(on);
            Log.Write("meeting translate: suggestions " + (on ? "paused" : "resumed"));
            Changed?.Invoke();
        }

        void OnPower(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
            Log.Write("meeting translate: resumed from sleep");
            onUi(() => { Overlay.Recheck(); SugBox.Recheck(); Panel.Protect("resume"); });
        }

        void OnDisplay(object sender, EventArgs e) => onUi(() => { Overlay.Recheck(); SugBox.Recheck(); Panel.Protect("display change"); });

        // ------------------------------------------------------------------ voice activity -> phrases (capture thread)
        // 80 ms frames: 240 ms kept before speech; a phrase ends after ~480 ms quiet (after 5 s: 240 ms), at most 6 s, >= 400 ms speech.
        // While a phrase goes on, PartialLoop sends what's been said so far every ~800 ms (live line); at its end one more
        // quick pass (the whole phrase) and the final pass (VM small model) replace it.
        const int PreFrames = 3, EndQuiet = 6, SoftQuiet = 3, SoftAfter = 62, MaxFrames = 75, MinSpeech = 5;
        // live passes: CPU base ~0.3 s a pass -> every 750 ms from 0.6 s of audio; on the GPU (base ~0.1 s a pass, measured
        // 2026-11-21 on the GTX 1650) every 250 ms from 0.36 s (incl. the 0.24 s kept from before the speech started)
        int PartialEveryMs => quick?.Gpu == true ? 250 : 750;
        int PartialMinMs => quick?.Gpu == true ? 360 : 600;
        int PartialGrowMs => quick?.Gpu == true ? 160 : 300;
        bool LocalFinal => settings.MeetFinalWhere != "server" && fin?.Ready == true;
        readonly object vadGate = new object();
        readonly double[] hist = new double[125];          // 10 s for the noise floor
        int histN, histPos, histTick;
        double noise;
        readonly Queue<short[]> pre = new Queue<short[]>();
        bool active;
        List<short> seg;
        Seg cur;
        int segFrames, quiet, speechFrames;
        long lastPartialAt; int lastPartialLen;
        PartialJob endJob;

        /// <summary>One phrase (= one caption line).</summary>
        sealed class Seg
        {
            public int Id;
            public long Start, End;                     // TickCount64 of speech start / end
            public volatile bool FinalShown;
            public int Seq;                             // partials sent for it
            public int ShownSeq;
            public long FirstMs = -1, EndPartialMs = -1;
        }
        sealed class PartialJob { public short[] Pcm; public Seg Seg; public int Seq; public bool End; }

        void ResetVad()
        {
            lock (vadGate) { histN = 0; histPos = 0; noise = 0; pre.Clear(); active = false; seg = null; cur = null; endJob = null; }
        }

        void OnFrame(short[] f, int s)
        {
            if (s != session || !Running || CaptionsPaused) return;
            lock (vadGate)
            {
                double rms = Mic.Rms(f);
                hist[histPos] = rms; histPos = (histPos + 1) % hist.Length; if (histN < hist.Length) histN++;
                if (++histTick % 12 == 0 && histN >= 12)
                {
                    var c = new double[histN]; Array.Copy(hist, c, histN); Array.Sort(c);
                    noise = c[histN / 10];
                }
                bool speech = rms > Math.Max(110, noise * 2.5);
                if (!active)
                {
                    pre.Enqueue(f); while (pre.Count > PreFrames) pre.Dequeue();
                    if (!speech) return;
                    active = true; segFrames = 0; quiet = 0; speechFrames = 0;
                    seg = new List<short>(Mic.Rate * 7);
                    long now = Environment.TickCount64;
                    cur = new Seg { Id = Interlocked.Increment(ref lineId), Start = now - pre.Count * 80 };
                    lastPartialAt = now - PartialEveryMs; lastPartialLen = 0;     // the first live pass as soon as there's 0.6 s
                    foreach (var p in pre) seg.AddRange(p);
                    pre.Clear();
                }
                else seg.AddRange(f);
                segFrames++;
                if (speech) { speechFrames++; quiet = 0; } else quiet++;
                if (quiet >= EndQuiet || (segFrames >= SoftAfter && quiet >= SoftQuiet) || segFrames >= MaxFrames) Cut(s);
            }
        }

        void Cut(int s)
        {
            active = false;
            var pcm = seg; seg = null;
            var sg = cur; cur = null;
            if (pcm == null || sg == null || speechFrames < MinSpeech) return;
            sg.End = Environment.TickCount64 - quiet * 80L;
            int trim = Math.Max(0, quiet - 3) * Mic.Frame;                  // keep ~240 ms of the pause
            if (trim > 0 && pcm.Count - trim > Mic.Rate / 2) pcm.RemoveRange(pcm.Count - trim, trim);
            var arr = pcm.ToArray();
            // one more quick pass on the whole phrase unless the last live one already covered nearly all of it
            if (!LocalFinal && (arr.Length - lastPartialLen > Mic.Rate * 3 / 10 || sg.Seq == 0))     // the laptop's final line comes as fast
                endJob = new PartialJob { Pcm = arr, Seg = sg, Seq = ++sg.Seq, End = true };
            lock (queue) { queue.Enqueue(new Chunk { Pcm = arr, Seg = sg, Session = s }); while (queue.Count > 12) queue.Dequeue(); }
            signal.Release();
        }

        // ------------------------------------------------------------------ live partials (one at a time, newest audio)
        double ewLocal = -1, ewVm = -1;
        int partialCount;
        string lastEngine = "";
        QuickStt quick;
        readonly Stats stFirst = new Stats(), stEnd = new Stats(), stFinal = new Stats(), stLocal = new Stats(), stVm = new Stats(), stFinalStt = new Stats();

        sealed class Stats
        {
            readonly Queue<long> q = new Queue<long>();
            public void Add(long v) { lock (q) { q.Enqueue(v); while (q.Count > 30) q.Dequeue(); } }
            public void Clear() { lock (q) q.Clear(); }
            public object Get() { lock (q) return q.Count == 0 ? null : new { n = q.Count, avg = (long)q.Average(), min = q.Min(), max = q.Max(), last = q.Last() }; }
        }

        QuickStt fin;                                // final lines on the laptop (GPU)
        readonly object loadGate = new object();

        /// <summary>Loads the live-words model (GPU: settings.MeetLiveModel, CPU: base) and, with a GPU, the final-line model.</summary>
        void LoadQuick(int s)
        {
            lock (loadGate)
            {
                try { WhisperRt.Natives(); } catch (Exception e) { Log.Write("meeting whisper runtime: " + e.Message); }
                bool gpu = settings.MeetGpu && WhisperRt.VulkanOrder;
                if (settings.MeetQuick != "server")
                {
                    var q = new QuickStt { Restrict = From == "auto" };
                    bool ok = gpu ? q.Load(settings.MeetLiveModel, Lang, true, new[] { 192, 384 }) : q.Load(Lang);
                    if (gpu && ok && !q.Gpu) Log.Write("meeting whisper: the GPU couldn't be used, live words on the CPU");
                    if (!ok && gpu) { q.Dispose(); q = new QuickStt { Restrict = From == "auto" }; ok = q.Load(Lang); }
                    if (!ok || s != session || !Running) q.Dispose();
                    else { var old = quick; quick = q; old?.Dispose(); }
                }
                if (gpu && settings.MeetFinalWhere != "server" && s == session && Running && (fin == null || fin.Model != settings.MeetFinalModel))
                {
                    var ctxs = (settings.MeetFinalCtx ?? "384,0").Split(',').Select(x => int.TryParse(x.Trim(), out var n) ? n : -1).Where(n => n == 0 || n >= 64 && n <= 1500).ToArray();
                    if (ctxs.Length == 0) ctxs = new[] { 384, 0 };
                    var f = new QuickStt { Restrict = From == "auto" };
                    bool ok = f.Load(settings.MeetFinalModel, Lang, true, ctxs);
                    if (!ok || !f.Gpu || s != session || !Running) { if (ok && !f.Gpu) Log.Write("meeting whisper: final model not on the GPU, final lines stay on the server"); f.Dispose(); }
                    else { var old = fin; fin = f; old?.Dispose(); }
                }
            }
        }

        string PickEngine()
        {
            bool localOk = quick?.Ready == true && (quick.Lang != "auto" || quick.Gpu);      // CPU language detection is 3-4 s here
            if (settings.MeetQuick == "server" || !localOk) return "vm";
            if (settings.MeetQuick == "local") return "local";
            partialCount++;
            if (ewLocal < 0) return "local";
            if (ewVm < 0) return ewLocal > 1300 && partialCount % 4 == 0 ? "vm" : "local";      // try the VM only when the laptop is slow
            // re-check the other one now and then (the VM only when the laptop is slow: a VM pass costs ~1.5-2.5 s)
            if (partialCount % 12 == 0 && (ewLocal > ewVm || ewLocal > 1300)) return ewLocal <= ewVm ? "vm" : "local";
            return ewLocal <= ewVm ? "local" : "vm";
        }

        async Task PartialLoop(int s)
        {
            while (Running && s == session)
            {
                await Task.Delay(quick?.Gpu == true ? 20 : 50);
                PartialJob job = null;
                lock (vadGate)
                {
                    if (endJob != null) { job = endJob; endJob = null; }
                    else if (LocalFinal && (pendingFinal > 0 || queueCount() > 0)) { }       // the final line has the GPU first
                    // not while it's going quiet (>= 160 ms): the phrase probably ends now and its end pass shouldn't wait behind this one
                    else if (active && seg != null && cur != null && speechFrames >= MinSpeech && quiet < 2)
                    {
                        long now = Environment.TickCount64;
                        int n = seg.Count;
                        if (n >= Mic.Rate * PartialMinMs / 1000 && now - lastPartialAt >= PartialEveryMs && n - lastPartialLen >= Mic.Rate * PartialGrowMs / 1000)
                        {
                            int max = (int)(QuickStt.MaxSeconds * Mic.Rate), off = Math.Max(0, n - max);
                            var pcm = new short[n - off];
                            seg.CopyTo(off, pcm, 0, pcm.Length);
                            job = new PartialJob { Pcm = pcm, Seg = cur, Seq = ++cur.Seq };
                            lastPartialAt = now; lastPartialLen = n;
                        }
                    }
                }
                if (job == null || job.Seg.FinalShown) continue;
                try { await Partial(job, s); }
                catch (Exception e) { Log.Write("meeting partial: " + e.Message); }
            }
        }

        async Task Partial(PartialJob job, int s)
        {
            var t0 = Environment.TickCount64;
            var engine = PickEngine();
            string text, tr;
            if (engine == "local")
            {
                var q = quick;
                bool detecting = q.Lang == "auto";
                text = await Task.Run(() => q.Run(job.Pcm));
                long sttMs = Environment.TickCount64 - t0;
                if (detecting && q.Gpu && From == "auto" && q.LastLang != null) NoteLang(q.LastLang, s);
                if (From == "auto" && sticky == null && q.Lang != "auto" && s == session)
                {
                    sticky = q.Lang; seenLangs.Clear(); seenLangs.Add(q.Lang);
                    Log.Write("meeting translate: they speak " + sticky + " (detected on the laptop)");
                }
                tr = text.Length == 0 ? "" : await Translate(text);
                long ms = Environment.TickCount64 - t0;
                if (!(detecting && q.Lang != "auto"))         // the one-off language detection doesn't count
                {
                    ewLocal = ewLocal < 0 ? ms : ewLocal * 0.7 + ms * 0.3;
                    stLocal.Add(ms);
                }
                if (partialCount <= 3 || partialCount % 50 == 0) Log.Write($"meeting partial local{(q.Gpu ? " gpu" : "")}: {job.Pcm.Length * 1000 / Mic.Rate} ms audio, stt {sttMs} ms, total {ms} ms");
            }
            else
            {
                var r = await Post(job.Pcm, "partial", s, 8000);
                text = r.text; tr = r.tr;
                long ms = Environment.TickCount64 - t0;
                ewVm = ewVm < 0 ? ms : ewVm * 0.7 + ms * 0.3;
                stVm.Add(ms);
            }
            lastEngine = engine;
            if (s != session || job.Seg.FinalShown || string.IsNullOrWhiteSpace(text)) return;
            var sg = job.Seg;
            if (job.Seq < sg.ShownSeq) return;                  // an older partial came back late
            sg.ShownSeq = job.Seq;
            var shown = string.IsNullOrWhiteSpace(tr) ? text : tr;
            long at = Environment.TickCount64;
            if (sg.FirstMs < 0) { sg.FirstMs = at - sg.Start; stFirst.Add(sg.FirstMs); }
            if (job.End) { sg.EndPartialMs = at - sg.End; stEnd.Add(sg.EndPartialMs); }
            Sim($"line {sg.Id} live ({engine}{(job.End ? ", phrase end" : "")}): {shown}");
            onUi(() => { if (s == session && !sg.FinalShown) Overlay.Set(sg.Id, shown, shown != text ? text : "", true); });
        }

        // ------------------------------------------------------------------ translation of a partial (laptop -> Google, ~0.2-0.4 s)
        async Task<string> Translate(string text)
        {
            // 1) through the Jarvis server: ~16 ms away, Google from the VM ~50 ms (measured 2026-11-21: Google straight from
            //    the laptop's .NET client took 300-550 ms per call)
            try
            {
                var tok = await cookie();
                if (!string.IsNullOrEmpty(tok))
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/meeting/translate")
                    { Content = new StringContent(J.S(new { text, from = Lang, to = To }), Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                    using var cts = new CancellationTokenSource(2500);
                    using var res = await http.SendAsync(req, cts.Token);
                    if (res.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
                        var o = Unloop((doc.RootElement.Str("translation") ?? "").Trim());
                        if (o.Length > 0) return o;
                    }
                }
            }
            catch (Exception e) { if (gtxFails++ % 20 == 0) Log.Write("meeting translate (server): " + e.Message); }
            // 2) Google straight from the laptop
            try
            {
                using var cts = new CancellationTokenSource(2500);
                var url = "https://translate.googleapis.com/translate_a/single?client=gtx&dt=t&sl=" + Lang + "&tl=" + To + "&q=" + Uri.EscapeDataString(text);
                using var res = await http.GetAsync(url, cts.Token);
                if (res.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
                    var sb = new StringBuilder();
                    foreach (var x in doc.RootElement[0].EnumerateArray())
                        if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() > 0 && x[0].ValueKind == JsonValueKind.String) sb.Append(x[0].GetString());
                    return Unloop(sb.ToString().Trim());
                }
            }
            catch (Exception e) { if (gtxFails++ % 20 == 0) Log.Write("meeting translate (direct): " + e.Message); }
            return "";
        }
        int gtxFails;
        long lastServerMs;

        // ------------------------------------------------------------------ phrases -> final line (VM small model)
        sealed class Chunk { public short[] Pcm; public Seg Seg; public int Session; }
        readonly Queue<Chunk> queue = new Queue<Chunk>();
        readonly SemaphoreSlim signal = new SemaphoreSlim(0);

        async Task Worker(int s)
        {
            while (Running && s == session)
            {
                await signal.WaitAsync(1000);
                Chunk c; int backlog;
                lock (queue)
                {
                    while (queue.Count > 0 && queue.Peek().Session != s) queue.Dequeue();
                    if (queue.Count == 0) continue;
                    c = queue.Dequeue();
                    backlog = queue.Count;
                }
                // the small model needs 3.5-6 s per phrase on the VM: when the next phrase is already waiting, the base
                // model (~1.4 s) keeps the corrected lines from falling behind (2026-11-21 simulation: 11 s behind otherwise)
                try
                {
                    bool done = false;
                    if (LocalFinal)
                    {
                        try { await FinalLocal(c, s); done = true; }
                        catch (Exception e) { Log.Write("meeting final on the laptop: " + e.Message + " (server instead)"); }
                    }
                    if (!done) await Final(c, s, fast: backlog > 0);
                    fails = 0;
                }
                catch (Exception e)
                {
                    fails++;
                    LastError = e.Message;
                    Log.Write("meeting caption: " + e.Message);
                    // the live line stays as it is
                    c.Seg.FinalShown = true;
                    var id = c.Seg.Id;
                    onUi(() => Overlay.Settle(id));
                    if (fails == 2 || fails % 10 == 0) onUi(() => Overlay.Status(e.Message.Contains("sign in") ? "Open Jarvis and sign in to translate" : "Can't reach the Jarvis server — retrying", 6000));
                }
            }
        }

        async Task Final(Chunk c, int s, bool fast)
        {
            Interlocked.Increment(ref pendingFinal);
            (string text, string tr, long ms) r;
            try { r = await Post(c.Pcm, fast ? "draft" : "final", s, 30000); }
            finally { Interlocked.Decrement(ref pendingFinal); }
            if (s != session) return;
            var sg = c.Seg;
            sg.FinalShown = true;
            string text = r.text, tr = r.tr;
            var shown = string.IsNullOrWhiteSpace(tr) ? text : tr;
            long finalMs = Environment.TickCount64 - sg.End;
            stFinal.Add(finalMs);
            lastMs = r.ms;
            Sim($"line {sg.Id} final ({finalMs} ms after its end): {shown}");
            onUi(() => { if (s == session) Overlay.Set(sg.Id, shown, tr.Length > 0 && tr != text ? text : "", false); });
            if (!string.IsNullOrWhiteSpace(text) && simLog == null) onUi(() => { if (s == session) Panel.AddCaption(text, shown); });
            if (finals < 5 || finals % 25 == 0)
                Log.Write($"meeting line {sg.Id}: {c.Pcm.Length * 1000 / Mic.Rate} ms speech, first partial {sg.FirstMs} ms after start, end partial {sg.EndPartialMs} ms / final {finalMs} ms after end");
            if (!string.IsNullOrWhiteSpace(text))
            {
                finals++; sessionFinals++;
                lock (context) { context.Add((text, shown)); while (context.Count > 8) context.RemoveAt(0); }
                if (settings.MeetSuggest && !SuggestPaused) Suggester.Add(text, shown, s);
            }
        }

        /// <summary>The final line on the laptop's GPU (owner 2026-11-21: much faster than the VM's small model) + translation.</summary>
        async Task FinalLocal(Chunk c, int s)
        {
            var f = fin ?? throw new Exception("no model");
            Interlocked.Increment(ref pendingFinal);
            string text, tr;
            long sttMs;
            try
            {
                var t0 = Environment.TickCount64;
                text = await Task.Run(() => f.Run(c.Pcm, 30));
                sttMs = Environment.TickCount64 - t0;
                if (From == "auto" && f.LastLang != null) NoteLang(f.LastLang, s);
                tr = text.Length == 0 ? "" : Lang.Length >= 2 && Lang[..2] == To ? text : await Translate(text);
            }
            finally { Interlocked.Decrement(ref pendingFinal); }
            if (s != session) return;
            var sg = c.Seg;
            sg.FinalShown = true;
            var shown = string.IsNullOrWhiteSpace(tr) ? text : tr;
            long finalMs = Environment.TickCount64 - sg.End;
            stFinal.Add(finalMs); stFinalStt.Add(sttMs);
            lastMs = finalMs;
            Sim($"line {sg.Id} final (laptop {f.Model}, stt {sttMs} ms, {finalMs} ms after its end): {shown}");
            onUi(() => { if (s == session) Overlay.Set(sg.Id, shown, tr.Length > 0 && tr != text ? text : "", false); });
            if (!string.IsNullOrWhiteSpace(text) && simLog == null) onUi(() => { if (s == session) Panel.AddCaption(text, shown); });
            if (finals < 5 || finals % 25 == 0)
                Log.Write($"meeting line {sg.Id}: {c.Pcm.Length * 1000 / Mic.Rate} ms speech, first partial {sg.FirstMs} ms after start, final (laptop {f.Model}, stt {sttMs} ms) {finalMs} ms after end");
            if (!string.IsNullOrWhiteSpace(text))
            {
                finals++; sessionFinals++;
                lock (context) { context.Add((text, shown)); while (context.Count > 8) context.RemoveAt(0); }
                if (settings.MeetSuggest && !SuggestPaused) Suggester.Add(text, shown, s);
            }
        }

        /// <summary>POST /api/meeting/caption (16 kHz mono WAV) -> text + translation.</summary>
        async Task<(string text, string tr, long ms)> Post(short[] pcm, string quality, int s, int timeoutMs)
        {
            var tok = await cookie();
            if (string.IsNullOrEmpty(tok)) throw new Exception("not signed in (sign in)");
            string ctx = "[]";
            if (quality != "partial") lock (context) ctx = JsonSerializer.Serialize(context.Skip(Math.Max(0, context.Count - 3)).Select(x => x.src).ToList());
            using var form = new MultipartFormDataContent();
            var wav = new ByteArrayContent(Mic.Wav(pcm));
            wav.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(wav, "audio", "chunk.wav");
            form.Add(new StringContent(quality != "partial" && From == "auto" && (sessionFinals < 2 || finals % 8 == 7) ? "auto" : Lang), "from");
            form.Add(new StringContent(To), "to");
            form.Add(new StringContent(ctx), "context");
            form.Add(new StringContent("0"), "draft");
            form.Add(new StringContent(quality), "quality");
            using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/meeting/caption") { Content = form };
            req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
            using var cts = new CancellationTokenSource(timeoutMs);
            var t0 = Environment.TickCount64;
            using var res = await http.SendAsync(req, cts.Token);
            if ((int)res.StatusCode == 401) { tokCache = null; throw new Exception("not signed in (sign in)"); }
            if (!res.IsSuccessStatusCode) throw new Exception("HTTP " + (int)res.StatusCode);
            var body = await res.Content.ReadAsStringAsync(cts.Token);
            // one JSON object (or NDJSON from an older server: the last line is the final one)
            var last = body.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "{}";
            using var doc = JsonDocument.Parse(last);
            var d = doc.RootElement;
            lastServerMs = (long)(d.Num("ms") ?? -1);
            if (quality is "final" or "draft") NoteLang(d.Str("lang"), s);
            return (Unloop((d.Str("text") ?? "").Trim()), Unloop((d.Str("translation") ?? "").Trim()), Environment.TickCount64 - t0);
        }

        /// <summary>Whisper / recogniser loops ("Hallo! Hallo! Hallo! Hallo!"): a run of 3+ repeats of 1-8 words keeps one copy (ambient._unloop).</summary>
        public static string Unloop(string t)
        {
            if (string.IsNullOrEmpty(t)) return t ?? "";
            var w = t.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (w.Length < 3) return t;
            var key = w.Select(x => { var k = new string(x.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant(); return k.Length > 0 ? k : x; }).ToArray();
            var o = new List<string>(w.Length);
            int i = 0;
            while (i < w.Length)
            {
                bool cut = false;
                for (int n = 1; n <= 8 && !cut; n++)
                {
                    int reps = 1;
                    while (i + (reps + 1) * n <= w.Length && Same(key, i, i + reps * n, n)) reps++;
                    if (reps >= 3) { for (int j = 0; j < n; j++) o.Add(w[i + j]); i += reps * n; cut = true; }
                }
                if (!cut) { o.Add(w[i]); i++; }
            }
            return string.Join(" ", o);
        }

        static bool Same(string[] k, int a, int b, int n)
        {
            for (int j = 0; j < n; j++) if (k[a + j] != k[b + j]) return false;
            return true;
        }

        // ------------------------------------------------------------------ controls
        /// <summary>Warm the connection to the server (TLS) so the first partial doesn't pay for it.</summary>
        async Task Warm()
        {
            try
            {
                var tok = await cookie();
                using var req = new HttpRequestMessage(HttpMethod.Get, Const.Site + "/api/ears");
                req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                using var res = await http.SendAsync(req);
                using var r2 = await http.GetAsync("https://translate.googleapis.com/translate_a/single?client=gtx&dt=t&sl=de&tl=en&q=ja");
                using var req3 = new HttpRequestMessage(HttpMethod.Get, Const.Site + "/api/call/suggest/warm");      // the brain -> free models connection
                req3.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                using var r3 = await http.SendAsync(req3);
            }
            catch { }
        }

        /// <summary>Ctrl+Alt+T: running -> show / hide both boxes (translation goes on); not running -> start.</summary>
        public void HotkeyShow()
        {
            if (!Running) { StartNow(); return; }
            bool on = !Overlay.CaptionsOn;
            Overlay.CaptionsOn = on;
            SugBox.BoxShown = on; SugBox.Touch();
            if (!on) Panel.Hide();
            else if (settings.MeetSuggest) { Panel.Open(false); panelAuto = true; }   // the chat panel is the suggestions window
            if (on) Overlay.Status("Captions on · Ctrl+Alt+T hides them", 3000);
            Changed?.Invoke();
        }

        /// <summary>Tray: the meeting assistant panel (also without a meeting: context for the next one, earlier meetings).</summary>
        public void OpenAssistant() => Panel.Open(true);

        /// <summary>Ctrl+Alt+M: both boxes back to their default place (if one ended up somewhere awkward).</summary>
        public void ResetPlaces()
        {
            if (Overlay.Target == null) Overlay.Target = Screen.FromPoint(Cursor.Position);
            if (SugBox.Target == null) SugBox.Target = Overlay.Target;
            Overlay.ResetPlace(); SugBox.ResetPlace(); Panel.ResetPlace();
            if (Running) Overlay.Status("Boxes back in their default place", 3000);
        }

        public object Status() => new
        {
            enabled = Mode != "off", mode = Mode, from = From, heardLang = sticky, to = To, opacity = settings.MeetOpacity, original = settings.MeetOriginal,
            suggest = settings.MeetSuggest, running = Running, app = AppName, manual, capture = audio?.Mode ?? "off",
            shown = Overlay.CaptionsOn, hiddenFromSharing = OverlayForm.Hidden, lines = finals, lastMs, lastError = LastError,
            detected = detected.Select(d => d.ToString()).ToList(), detectError = MeetingDetect.LastError,
            quick = new { mode = settings.MeetQuick, engine = lastEngine, localReady = quick?.Ready == true, localModel = quick?.Model, localGpu = quick?.Gpu, localError = quick?.Error, ewLocal = (long)ewLocal, ewVm = (long)ewVm, local = stLocal.Get(), vm = stVm.Get() },
            final = new { where = settings.MeetFinalWhere, laptop = LocalFinal, model = fin?.Model, gpu = fin?.Gpu, ctx = fin?.Ctxs, error = fin?.Error, stt = stFinalStt.Get() },
            gpu = new { on = settings.MeetGpu, runtime = WhisperRt.Info(), liveModel = settings.MeetLiveModel, finalModel = settings.MeetFinalModel, download = ModelStore.Progress, models = ModelStore.Info() },
            paused = new { captions = CaptionsPaused, suggestions = SuggestPaused },
            gui = OverlayForm.GuiObjects(),
            boxes = new { caption = Overlay.ScreenRect.ToString(), captionAffinity = Overlay.IsHandleCreated ? OverlayForm.Affinity(Overlay.Handle) : "-", suggest = SugBox.ScreenRect.ToString(), suggestAffinity = SugBox.IsHandleCreated ? OverlayForm.Affinity(SugBox.Handle) : "-", suggestShown = SugBox.Visible },
            latency = new { firstPartialAfterStart = stFirst.Get(), partialAfterEnd = stEnd.Get(), finalAfterEnd = stFinal.Get() },
            suggestions = Suggester.Info(), assistant = Assistant.Info(), panel = new { shown = Panel.Visible, hiddenFromSharing = Panel.Hidden },
            look = new { text = settings.MeetColor.ToString("X8"), bg = settings.MeetBg.ToString("X6"), font = settings.MeetFont, sugText = settings.SugColor.ToString("X8"), sugBg = settings.SugBg.ToString("X6"), sugOpacity = settings.SugOpacity, sugFont = settings.SugFont },
            hotkeys = "Ctrl+Alt+T show/hide (starts when off), Ctrl+Alt+M boxes back to the default place",
        };

        /// <summary>meetingtranslate.set: ... captionsPaused, suggestionsPaused, gpu, liveModel, finalModel (base|base-q8|small-q8|small|medium-q5|
        /// turbo-q5|turbo-q8|turbo), finalWhere (auto|laptop|server), finalCtx ("384,0"), claudeDelay (ms), panelOpacity (40-100);
        /// on, mode, from, to, opacity, original, suggest, show, quick (auto|local|server),
        /// suggestAi (auto|claude|server), color / bg (#RRGGBB), font, sugColor, sugBg, sugOpacity, sugFont, resetPlaces</summary>
        public object Set(JsonElement a)
        {
            var on = a.Prop("on");
            if (on.ValueKind == JsonValueKind.False) settings.MeetMode = "off";
            else if (on.ValueKind == JsonValueKind.True && Mode == "off") settings.MeetMode = "ask";
            var m = a.Str("mode");
            if (m is "ask" or "auto" or "off") settings.MeetMode = m;
            var f = a.Str("from"); if (!string.IsNullOrWhiteSpace(f)) settings.MeetFrom = Short(f);
            var t = a.Str("to"); if (!string.IsNullOrWhiteSpace(t) && Short(t) != "auto") settings.MeetTo = Short(t);
            var o = a.Num("opacity"); if (o != null) settings.MeetOpacity = (int)Math.Clamp(o.Value, 0, 90);
            o = a.Num("sugOpacity"); if (o != null) settings.SugOpacity = (int)Math.Clamp(o.Value, 0, 90);
            o = a.Num("font"); if (o != null) settings.MeetFont = (int)Math.Clamp(o.Value, Look.MinFont, Look.MaxFont);
            o = a.Num("sugFont"); if (o != null) settings.SugFont = (int)Math.Clamp(o.Value, Look.MinFont, Look.MaxFont);
            var c = Hex(a.Str("color")); if (c != null) settings.MeetColor = c.Value | unchecked((int)0xFF000000);
            c = Hex(a.Str("bg")); if (c != null) settings.MeetBg = c.Value & 0xFFFFFF;
            c = Hex(a.Str("sugColor")); if (c != null) settings.SugColor = c.Value | unchecked((int)0xFF000000);
            c = Hex(a.Str("sugBg")); if (c != null) settings.SugBg = c.Value & 0xFFFFFF;
            var q = a.Str("quick"); if (q is "auto" or "local" or "server") settings.MeetQuick = q;
            var sa = a.Str("suggestAi"); if (sa is "auto" or "claude" or "server") settings.MeetSuggestAi = sa;
            var v = a.Prop("original"); if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) settings.MeetOriginal = v.GetBoolean();
            v = a.Prop("suggest"); if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) settings.MeetSuggest = v.GetBoolean();
            v = a.Prop("show"); if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) { Overlay.CaptionsOn = v.GetBoolean(); if (!v.GetBoolean()) Panel.Hide(); else if (Running && settings.MeetSuggest) Panel.Open(false); }
            if (a.Bool("resetPlaces")) ResetPlaces();
            v = a.Prop("captionsPaused"); if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) SetCaptionsPaused(v.GetBoolean());
            v = a.Prop("suggestionsPaused"); if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) SetSuggestPaused(v.GetBoolean());
            v = a.Prop("gpu"); if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) { settings.MeetGpu = v.GetBoolean(); WhisperRt.Allowed = settings.MeetGpu; }
            o = a.Num("gpuDevice"); if (o != null) { settings.MeetGpuDevice = (int)o.Value; WhisperRt.Choice = settings.MeetGpuDevice; }
            var lm = a.Str("liveModel"); if (ModelStore.Find(lm) != null) settings.MeetLiveModel = lm;
            var fm = a.Str("finalModel"); if (ModelStore.Find(fm) != null) settings.MeetFinalModel = fm;
            var fw = a.Str("finalWhere"); if (fw is "auto" or "laptop" or "server") settings.MeetFinalWhere = fw;
            var fc = a.Str("finalCtx"); if (!string.IsNullOrWhiteSpace(fc)) settings.MeetFinalCtx = fc;
            o = a.Num("claudeDelay"); if (o != null) settings.MeetClaudeDelay = (int)Math.Clamp(o.Value, 0, 10000);
            o = a.Num("panelOpacity"); if (o != null) { settings.PanelOpacity = (int)Math.Clamp(o.Value, 40, 100); }
            Changed2();
            return Status();
        }

        static int? Hex(string s)
        {
            s = (s ?? "").Trim().TrimStart('#');
            return s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var n) ? n : null;
        }

        /// <summary>meetingtranslate.bench {path, ctx}: the quick + final passes on a 16 kHz mono WAV file (prefixes of 1.5-7.5 s),
        /// nothing shown: laptop whisper vs the VM, Google translation, the VM's final pass, and Claude for a suggestion.</summary>
        /// <summary>meetingtranslate.rendertest {dir}: draws both boxes with sample text (hovered) into PNG files, nothing shown.</summary>
        public object RenderTest(JsonElement a)
        {
            var dir = a.Str("dir") ?? Path.GetTempPath();
            var files = new List<string>();
            using (var c = new CaptionOverlay(settings) { Running = false, Target = Screen.PrimaryScreen })
            {
                c.Set(1, "Good morning everyone! I wanted to briefly discuss the current status of the project.", "Guten Morgen zusammen! Ich wollte kurz den aktuellen Stand des Projekts besprechen.", false);
                c.Set(2, "Can you please send me the documents by Friday? Then I'll take a", "Können Sie mir bitte die Unterlagen bis Freitag schicken? Dann schaue ich", true);
                using var b = c.RenderTest();
                var f = Path.Combine(dir, "jv-captions.png"); b.Save(f, System.Drawing.Imaging.ImageFormat.Png); files.Add(f);
            }
            using (var sb = new SuggestBox(settings) { Target = Screen.PrimaryScreen })
            {
                sb.Begin(1, "Können Sie mir bitte die Unterlagen bis Freitag schicken?");
                sb.Add(1, "Ja, ich schicke sie Ihnen bis Freitag.", "Yes, I'll send them to you by Friday.", "FreeLLM", 640);
                sb.Add(1, "Reicht es auch am Montag?", "Is Monday also fine?", "FreeLLM", 690);
                sb.End(1, "FreeLLM", 690);
                using var b = sb.RenderTest();
                var f = Path.Combine(dir, "jv-suggest.png"); b.Save(f, System.Drawing.Imaging.ImageFormat.Png); files.Add(f);
            }
            return new { files, dpi = Overlay.DeviceDpi };
        }

        /// <summary>meetingtranslate.sttbench {paths:[16 kHz WAV], models:["base","small-q8","turbo-q5",...], gpu:true, ctx:"192,384,0",
        /// lang:"de", runs:2}: per model load time, GPU or not, and per file the whole-phrase pass and live-word prefixes (0.6/1/1.5/3 s),
        /// with text. Downloads missing models first. Nothing shown, no sound.</summary>
        public async Task<object> SttBench(JsonElement a)
        {
            if (Running && simLog == null) throw new ActionError("a meeting is being translated right now");
            var files = new List<(string name, short[] pcm)>();
            var p = a.Prop("paths");
            if (p.ValueKind == JsonValueKind.Array) foreach (var x in p.EnumerateArray()) files.Add((Path.GetFileName(x.GetString()), ReadWav(x.GetString())));
            var models = new List<string>();
            var m = a.Prop("models");
            if (m.ValueKind == JsonValueKind.Array) foreach (var x in m.EnumerateArray()) models.Add(x.GetString());
            if (models.Count == 0) models.Add("base");
            bool gpu = a.Prop("gpu").ValueKind != JsonValueKind.False;
            var ctxs = (a.Str("ctx") ?? "192,384,0").Split(',').Select(x => int.Parse(x.Trim())).ToArray();
            var lang = a.Str("lang") ?? "de";
            int runs = (int)(a.Num("runs") ?? 2);
            int device = (int)(a.Num("device") ?? -1);
            var outp = new List<object>();
            foreach (var model in models)
            {
                using var q = new QuickStt();
                var t0 = Environment.TickCount64;
                bool ok = await Task.Run(() => q.Load(model, lang, gpu, ctxs, 0, device));
                long loadMs = Environment.TickCount64 - t0;
                if (!ok) { outp.Add(new { model, ok, error = q.Error }); continue; }
                var res = new List<object>();
                foreach (var (name, pcm) in files)
                {
                    var whole = new List<long>(); string text = "";
                    for (int i = 0; i < runs; i++) { text = await Task.Run(() => q.Run(pcm, 30)); whole.Add(q.LastMs); }
                    var pre = new List<object>();
                    foreach (var secs in new[] { 0.6, 1.0, 1.5, 3.0 })
                    {
                        int n = Math.Min(pcm.Length, (int)(secs * Mic.Rate));
                        var t = await Task.Run(() => q.Run(pcm[..n]));
                        pre.Add(new { secs, ms = q.LastMs, text = t });
                    }
                    res.Add(new { file = name, secs = Math.Round(pcm.Length / (double)Mic.Rate, 2), wholeMs = whole, text, lang = q.LastLang, prefixes = pre });
                }
                outp.Add(new { model, ok, gpu = q.Gpu, device = q.Device, threads = q.Threads, ctx = q.Ctxs, loadMs, results = res });
            }
            return new { runtime = WhisperRt.Info(), models = outp, gui = OverlayForm.GuiObjects() };
        }

        /// <summary>
        /// meetingtranslate.capturetest {show:false, dir}: puts both boxes (and the chat panel) on the primary screen with test text,
        /// grabs the screen the way screen-share / recording apps do (desktop BitBlt = Graphics.CopyFromScreen) before and while
        /// they are shown, and reports how many pixels inside each box differ (0 % = invisible to capture). Also drags the caption
        /// box 40,30 px by code and checks it moved, and samples 12 frames while live text changes (box missing in a frame = flicker).
        /// show:true = test mode: capture exclusion OFF for the test, so the PNGs show how the boxes look (transparency, text).
        /// Everything is put back afterwards. PNGs in dir (default %TEMP%).
        /// </summary>
        public async Task<object> CaptureTest(JsonElement a)
        {
            if (Running) throw new ActionError("a meeting is being translated right now");
            bool show = a.Bool("show");
            var dir = a.Str("dir") ?? Path.GetTempPath();
            var scr = Screen.PrimaryScreen;
            var places = new Dictionary<string, string>(settings.Places);
            var files = new List<string>();
            Bitmap Grab()
            {
                var b = scr.Bounds;
                var bmp = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                return bmp;
            }
            static double Diff(Bitmap x, Bitmap y, Rectangle r, Point origin)
            {
                r.Offset(-origin.X, -origin.Y);
                r.Intersect(new Rectangle(0, 0, x.Width, x.Height));
                if (r.Width <= 0 || r.Height <= 0) return -1;
                int n = 0, d = 0;
                for (int yy = r.Top; yy < r.Bottom; yy += 2)
                    for (int xx = r.Left; xx < r.Right; xx += 2)
                    {
                        var c1 = x.GetPixel(xx, yy); var c2 = y.GetPixel(xx, yy);
                        n++;
                        if (Math.Abs(c1.R - c2.R) + Math.Abs(c1.G - c2.G) + Math.Abs(c1.B - c2.B) > 40) d++;
                    }
                return n == 0 ? -1 : Math.Round(d * 100.0 / n, 2);
            }
            void Save(Bitmap full, Rectangle r, string name)
            {
                var o = scr.Bounds.Location;
                r.Inflate(24, 24); r.Offset(-o.X, -o.Y); r.Intersect(new Rectangle(0, 0, full.Width, full.Height));
                if (r.Width <= 0 || r.Height <= 0) return;
                using var crop = full.Clone(r, full.PixelFormat);
                var f = Path.Combine(dir, name); crop.Save(f, System.Drawing.Imaging.ImageFormat.Png); files.Add(f);
            }
            var gui0 = OverlayForm.GuiObjects();
            Bitmap before = null, during = null;
            var frames = new List<object>();
            object drag = null;
            bool panelWas = Panel.Visible;
            try
            {
                before = Grab();
                if (show) { OverlayForm.TestVisible = true; }
                Overlay.Target = scr; SugBox.Target = scr;
                Overlay.Running = true; Overlay.CaptionsOn = true; Overlay.Clear();
                Overlay.Set(900001, "Good morning everyone! I wanted to briefly discuss the current status of the project.", "Guten Morgen zusammen! Ich wollte kurz den aktuellen Stand des Projekts besprechen.", false);
                Overlay.Set(900002, "Can you please send me the documents by Friday?", "", true);
                SugBox.Running = true; SugBox.BoxShown = true; SugBox.Clear();
                SugBox.Begin(1, "Können Sie mir bitte die Unterlagen bis Freitag schicken?");
                SugBox.Add(1, "Ja, ich schicke sie Ihnen bis Freitag.", "Yes, I'll send them to you by Friday.", "FreeLLM", 640);
                SugBox.Add(1, "Reicht es auch am Montag?", "Is Monday also fine?", "FreeLLM", 690);
                SugBox.End(1, "FreeLLM", 690);
                Panel.Open(false);
                if (show) { Overlay.Protect("test"); SugBox.Protect("test"); Panel.TestVisible(true); }
                for (int i = 0; i < 40 && !Panel.Ready; i++) await Task.Delay(100);        // WebView2 start
                Panel.DemoContent();                                                        // sample caption + streamed suggestions + Q&A in the chat window
                await Task.Delay(800);
                during = Grab();
                var o = scr.Bounds.Location;
                Rectangle cap = Overlay.ScreenRect, sug = SugBox.ScreenRect, pan = Panel.Bounds;
                Save(during, cap, show ? "jv-cap-shown.png" : "jv-cap-hidden.png");
                Save(during, sug, show ? "jv-sug-shown.png" : "jv-sug-hidden.png");
                Save(during, pan, show ? "jv-panel-shown.png" : "jv-panel-hidden.png");
                Save(before, cap, "jv-cap-before.png");
                var diff = new { caption = Diff(before, during, cap, o), suggest = Diff(before, during, sug, o), panel = Diff(before, during, pan, o) };
                // flicker: live text changing every 100 ms while frames are grabbed 60 ms apart
                if (show)
                {
                    for (int i = 0; i < 12; i++)
                    {
                        Overlay.Set(900002, "Can you please send me the documents by Friday? " + string.Join(" ", Enumerable.Repeat("then", i % 4)), "", true);
                        await Task.Delay(60);
                        using var fr = Grab();
                        frames.Add(Diff(before, fr, Overlay.ScreenRect, o));
                    }
                }
                // own drag (no system move loop): 40,30 px and back
                var r0 = Overlay.ScreenRect;
                var c0 = new Point(r0.X + r0.Width / 3, r0.Y + r0.Height / 2);
                Overlay.BeginDrag(c0, 1); Overlay.DragTo(new Point(c0.X + 20, c0.Y + 15)); Overlay.DragTo(new Point(c0.X + 40, c0.Y + 30)); bool movedOk = Overlay.EndDrag();
                await Task.Delay(100);
                var r1 = Overlay.ScreenRect;
                var s0 = SugBox.ScreenRect;
                SugBox.BeginDrag(new Point(s0.X + 10, s0.Bottom - 10), 2); SugBox.DragTo(new Point(s0.X + 10 + 30, s0.Bottom - 10 + 20)); SugBox.EndDrag();
                await Task.Delay(100);
                var s1 = SugBox.ScreenRect;
                drag = new { moved = movedOk, before = r0.ToString(), after = r1.ToString(), dx = r1.X - r0.X, dy = r1.Y - r0.Y, resizeBefore = s0.Size.ToString(), resizeAfter = s1.Size.ToString() };
                // ⚙ menu: opens, is hidden from capture, closes, and a ⚙ click right after the close does NOT reopen it (toggle)
                object menu = null;
                try
                {
                    var cr = Overlay.ScreenRect;
                    Overlay.GearClickTest(new Point(cr.X + 20, Math.Max(scr.Bounds.Top + 10, cr.Y - 300)));
                    await Task.Delay(400);
                    var mm = Overlay.OpenMenu;
                    bool opened = mm != null && mm.Visible;
                    string menuAff = opened ? OverlayForm.Affinity(mm.Handle) : "-";
                    if (show && opened) OverlayForm.TestAffinity(mm.Handle, true);
                    await Task.Delay(150);
                    double menuDiff = -1;
                    using (var g2 = Grab()) { if (opened) { Save(g2, mm.Bounds, show ? "jv-menu-shown.png" : "jv-menu-hidden.png"); menuDiff = Diff(before, g2, mm.Bounds, o); } }
                    mm?.Close(ToolStripDropDownCloseReason.AppClicked);       // what the outside-click hook does on mouse-down
                    await Task.Delay(30);
                    Overlay.GearClickTest(new Point(cr.X + 20, Math.Max(scr.Bounds.Top + 10, cr.Y - 300)));   // the ⚙ mouse-up that follows
                    await Task.Delay(200);
                    bool reopened = Overlay.OpenMenu != null;
                    Overlay.OpenMenu?.Close();
                    await Task.Delay(450);
                    Overlay.GearClickTest(new Point(cr.X + 20, Math.Max(scr.Bounds.Top + 10, cr.Y - 300)));   // a later click opens it again
                    await Task.Delay(300);
                    bool openedAgain = Overlay.OpenMenu?.Visible == true;
                    Overlay.OpenMenu?.Close();
                    menu = new { opened, affinity = menuAff, diffPercent = menuDiff, reopenedOnToggleClick = reopened, openedAgainLater = openedAgain };
                }
                catch (Exception e) { menu = new { error = e.Message }; }
                // ✂ crop layer: dimming + rectangle over the whole screen, must not show in a capture
                object cropRes = null;
                try
                {
                    using var g1 = Grab();
                    var sb = scr.Bounds;
                    var selR = new Rectangle(sb.X + sb.Width / 4, sb.Y + sb.Height / 4, sb.Width / 3, sb.Height / 3);
                    var ov = Panel.CropTest(scr, selR);
                    await Task.Delay(500);
                    string cropAff = OverlayForm.Affinity(ov.Handle);
                    if (show) OverlayForm.TestAffinity(ov.Handle, true);
                    await Task.Delay(200);
                    using var g3 = Grab();
                    var full = new Rectangle(sb.X, sb.Y, sb.Width, sb.Height);
                    double cropDiff = Diff(g1, g3, full, o);
                    Save(g3, new Rectangle(sb.X + 24, sb.Y + 24, sb.Width - 48, sb.Height - 48), show ? "jv-crop-shown.png" : "jv-crop-hidden.png");
                    ov.Close(); ov.Dispose();
                    cropRes = new { affinity = cropAff, hiddenResult = ov.Hidden, diffPercentWholeScreen = cropDiff };
                }
                catch (Exception e) { cropRes = new { error = e.Message }; }
                return new
                {
                    show, screen = scr.Bounds.ToString(), dpi = Overlay.DeviceDpi, diffPercent = diff, flickerFrames = frames, drag, menu, crop = cropRes, files,
                    affinity = new { caption = OverlayForm.Affinity(Overlay.Handle), suggest = OverlayForm.Affinity(SugBox.Handle), panel = OverlayForm.Affinity(Panel.Handle) },
                    gui0, gui1 = OverlayForm.GuiObjects(),
                };
            }
            finally
            {
                before?.Dispose(); during?.Dispose();
                OverlayForm.TestVisible = false;
                Overlay.Running = false; Overlay.Clear(); Overlay.Touch();
                SugBox.Running = false; SugBox.Clear(); SugBox.Touch();
                Panel.TestVisible(false);
                if (!panelWas) Panel.Hide();
                Overlay.Protect("test end"); SugBox.Protect("test end");
                settings.Places = places; settings.Save();
            }
        }

        static short[] ReadWav(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new ActionError("no such file");
            var bytes = File.ReadAllBytes(path);
            int at = 12;
            while (at + 8 <= bytes.Length && System.Text.Encoding.ASCII.GetString(bytes, at, 4) != "data") at += 8 + BitConverter.ToInt32(bytes, at + 4);
            if (at + 8 > bytes.Length) throw new ActionError("not a WAV file");
            int len = Math.Min(BitConverter.ToInt32(bytes, at + 4), bytes.Length - at - 8) / 2;
            var pcm = new short[len];
            Buffer.BlockCopy(bytes, at + 8, pcm, 0, len * 2);
            return pcm;
        }

        /// <summary>meetingtranslate.simulate {paths:[16 kHz mono WAV...]}: plays the files through the whole pipeline in real time
        /// (VAD, live partials, final lines, suggested replies) as if a meeting app played them, with the boxes kept hidden and
        /// no sound; returns what would have been shown and when.</summary>
        public async Task<object> Simulate(JsonElement a)
        {
            if (Running) throw new ActionError("a meeting is being translated right now");
            var files = new List<short[]>();
            var p = a.Prop("paths");
            if (p.ValueKind == JsonValueKind.Array) foreach (var x in p.EnumerateArray()) files.Add(ReadWav(x.GetString()));
            if (files.Count == 0) throw new ActionError("no files");
            app = null; manual = true; Running = true;
            int s = ++session;
            lock (queue) queue.Clear();
            ResetVad();
            context.Clear(); fails = 0; ewLocal = ewVm = -1; partialCount = 0; seenLangs.Clear(); sessionFinals = 0;
            sticky = From == "auto" ? Clamp3(settings.MeetHeard) : null;
            foreach (var st in new[] { stFirst, stEnd, stFinal, stLocal, stVm, stFinalStt }) st.Clear();
            CaptionsPaused = SuggestPaused = false;
            Overlay.Running = false;           // nothing on screen
            SugBox.Running = false;
            var events = simLog = new List<string>();
            simAt = Environment.TickCount64;
            Log.Write("meeting translate: simulation start (" + files.Count + " file(s), nothing shown)");
            try
            {
                Suggester.Start(s, From, To);
                await Task.Run(() => LoadQuick(s));
                _ = Task.Run(() => Worker(s));
                _ = Task.Run(() => PartialLoop(s));
                var rnd = new Random(1);
                short[] Quiet() { var q = new short[Mic.Frame]; for (int i = 0; i < q.Length; i++) q[i] = (short)rnd.Next(-20, 21); return q; }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long frame = 0;
                async Task Feed(short[] f) { OnFrame(f, s); frame++; long due = frame * 80 - sw.ElapsedMilliseconds; if (due > 0) await Task.Delay((int)due); }
                for (int i = 0; i < 15; i++) await Feed(Quiet());               // 1.2 s room tone for the noise floor
                foreach (var pcm in files)
                {
                    Sim("audio starts");
                    for (int off = 0; off + Mic.Frame <= pcm.Length; off += Mic.Frame) await Feed(pcm[off..(off + Mic.Frame)]);
                    Sim("audio ends");
                    for (int i = 0; i < 25; i++) await Feed(Quiet());           // 2 s pause between speakers
                }
                // let the last final line and its suggestions come in
                for (int i = 0; i < 100 && (queueCount() > 0 || Suggester.Busy || pendingFinal > 0); i++) await Task.Delay(100);
                await Task.Delay(500);
                return new
                {
                    events, latency = new { firstPartialAfterStart = stFirst.Get(), partialAfterEnd = stEnd.Get(), finalAfterEnd = stFinal.Get(), finalStt = stFinalStt.Get() },
                    quick = new { engine = lastEngine, model = quick?.Model, gpu = quick?.Gpu, ewLocal = (long)ewLocal, ewVm = (long)ewVm, local = stLocal.Get(), vm = stVm.Get() },
                    final = new { laptop = LocalFinal, model = fin?.Model, ctx = fin?.Ctxs }, runtime = WhisperRt.Info(), gui = OverlayForm.GuiObjects(),
                    suggestions = Suggester.Info(), detected = sticky,
                };
            }
            finally
            {
                simLog = null;
                Stop("simulation done");
            }
        }

        List<string> simLog;
        long simAt;
        int pendingFinal;
        int queueCount() { lock (queue) return queue.Count; }
        void Sim(string what) { var l = simLog; if (l != null) lock (l) l.Add($"{Environment.TickCount64 - simAt,6} ms  {what}"); }

        public async Task<object> Bench(JsonElement a)
        {
            var pcm = ReadWav(a.Str("path"));
            int ctx = (int)(a.Num("ctx") ?? 384);
            var from = a.Str("from") ?? Lang;
            var keepSticky = sticky;
            if (From == "auto" && from != "auto") sticky = from;
            try { return await BenchRun(pcm, from, ctx, a); }
            finally { sticky = keepSticky; }
        }

        async Task<object> BenchRun(short[] pcm, string from, int ctx, JsonElement a)
        {
            var res = new List<object>();
            using var q = new QuickStt();
            var loaded = await Task.Run(() => q.Load(from, ctx, (int)(a.Num("threads") ?? 0)));
            int s = session;
            foreach (var secs in new[] { 1.5, 3.0, 4.5, 6.0, 7.5 })
            {
                int n = Math.Min(pcm.Length, (int)(secs * Mic.Rate));
                var part = pcm[..n];
                long t0 = Environment.TickCount64; string lt = "", ltr = ""; long lSt = -1, lTot = -1;
                if (loaded)
                {
                    lt = await Task.Run(() => q.Run(part)); lSt = Environment.TickCount64 - t0;
                    ltr = lt.Length > 0 ? await Translate(lt) : ""; lTot = Environment.TickCount64 - t0;
                }
                t0 = Environment.TickCount64;
                await cookie();
                long ckMs = Environment.TickCount64 - t0;
                t0 = Environment.TickCount64;
                (string text, string tr, long ms) vm = ("", "", -1);
                try { vm = await Post(part, "partial", s, 15000); } catch (Exception e) { vm = ("error: " + e.Message, "", -1); }
                long vTot = Environment.TickCount64 - t0;
                res.Add(new { secs = Math.Round(n / (double)Mic.Rate, 2), local = new { sttMs = lSt, totalMs = lTot, text = lt, tr = ltr },
                              vm = new { totalMs = vTot, serverMs = lastServerMs, cookieMs = ckMs, vm.text, vm.tr } });
                if (n >= pcm.Length) break;
            }
            long f0 = Environment.TickCount64;
            (string text, string tr, long ms) fin = ("", "", -1);
            try { fin = await Post(pcm.Length > 8 * Mic.Rate ? pcm[..(8 * Mic.Rate)] : pcm, "final", s, 30000); } catch (Exception e) { fin = ("error: " + e.Message, "", -1); }
            long finMs = Environment.TickCount64 - f0, finSrv = lastServerMs;
            // plain round trips with the same client: Google and the Jarvis server
            var pings = new List<long>();
            for (int i = 0; i < 3; i++) { var p0 = Environment.TickCount64; await Translate("Guten Morgen"); pings.Add(Environment.TickCount64 - p0); }
            for (int i = 0; i < 3; i++)
            {
                var p0 = Environment.TickCount64;
                try { using var r0 = await http.GetAsync(Const.Site + "/healthz"); } catch { }
                pings.Add(Environment.TickCount64 - p0);
            }
            return new { loaded, loadMs = q.LoadMs, error = q.Error, ctx, threads = a.Num("threads") ?? 0, cpus = Environment.ProcessorCount, results = res, final = new { ms = finMs, serverMs = finSrv, fin.text, fin.tr }, pingsGtx3Site3 = pings, claude = ClaudeProc.Find() };
        }

        /// <summary>meetingtranslate.probe {exe}: capture that app's sound for 3 s, nothing shown (checks process loopback works).</summary>
        public async Task<object> Probe(string exe, int ms = 3000)
        {
            exe = string.IsNullOrWhiteSpace(exe) ? "explorer" : exe.ToLowerInvariant().Replace(".exe", "");
            var procs = MeetingDetect.Processes();
            int pid = procs.Where(kv => kv.Value.exe == exe && !(procs.TryGetValue(kv.Value.ppid, out var par) && par.exe == exe)).Select(kv => kv.Key).FirstOrDefault();
            if (pid == 0) throw new ActionError("no process " + exe);
            var a = new AppAudio(pid, reader, _ => { });
            int frames = 0; double peak = 0;
            a.Frame += f => { Interlocked.Increment(ref frames); var r = Mic.Rms(f); if (r > peak) peak = r; };
            a.Start();
            await Task.Delay(ms);
            var mode = a.Mode; var ls = a.LastSound;
            await Task.Run(a.Dispose);
            return new { exe, pid, mode, frames, peakRms = (int)peak, soundMsAgo = ls > 0 ? Environment.TickCount64 - ls : -1 };
        }

        public void Changed2()
        {
            settings.Save(); Overlay.Restyle(); SugBox.Restyle(); Panel.Restyle();
            if (Running)
            {
                int s = session;
                if (settings.MeetSuggest) Suggester.Ensure(s, From, To);
                var q = quick; var f = fin;
                bool gpu = settings.MeetGpu && WhisperRt.VulkanOrder;
                bool langChanged = q != null && q.Lang != Lang && From != "auto";
                bool modelChanged = gpu && (q != null && q.Model != settings.MeetLiveModel || settings.MeetFinalWhere != "server" && (f == null || f.Model != settings.MeetFinalModel));
                if (settings.MeetFinalWhere == "server" && f != null) { fin = null; Task.Run(f.Dispose); }
                if (settings.MeetQuick != "server" && (q == null || langChanged || modelChanged))
                {
                    if (langChanged) { sticky = null; seenLangs.Clear(); if (f != null) { fin = null; Task.Run(f.Dispose); } }
                    _ = Task.Run(() => LoadQuick(s));
                }
            }
            Changed?.Invoke();
        }

        public void Dispose()
        {
            quit = true;
            try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPower; Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplay; } catch { }
            Stop("quit");
        }
    }
}
