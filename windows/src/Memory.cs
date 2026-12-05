using System.Text;

namespace Jarvis
{
    /// <summary>
    /// Listening memory for Windows (owner's wish, 2026-11-18), like Android's Ambient.kt: while on, speech heard by the
    /// microphone (people in the room) AND speech in what the laptop plays (WASAPI loopback: YouTube, videos, calls) is
    /// transcribed ON the laptop (Transcriber, whisper.cpp) and only the text goes to the owner's Jarvis server
    /// (POST /api/ambient, device "laptop"). No audio is stored or sent.
    ///  - a voice check per stream (noise floor = 10th percentile of the last 20 s, x2.2), so continuous media
    ///    isn't learned as the room's noise and vice versa
    ///  - one stretch of speech ends after 4 s without speech or 30 s (whisper's window)
    ///  - src = which stream carried the speech: room / media / both; the mic hearing the laptop's own speakers counts as media
    ///  - paused while Jarvis itself listens or talks; text is uploaded every 30 s (or at 8 lines), kept in memory on failure
    /// </summary>
    sealed class Memory
    {
        const int Pre = 9, QuietEnd = 50, MaxFrames = 375;   // 80 ms frames: 0.7 s before speech, 4 s quiet, 30 s max

        sealed class Vad
        {
            readonly double min;
            readonly double[] hist = new double[250];          // 20 s
            int pos, n, frames;
            public double Noise;
            public Vad(double min, double start) { this.min = min; Noise = start; }
            public bool Push(double rms)
            {
                hist[pos] = rms; pos = (pos + 1) % hist.Length; if (n < hist.Length) n++;
                if (++frames % 25 == 0 && n >= 25)
                {
                    var c = new double[n];
                    Array.Copy(hist, c, n);
                    Array.Sort(c);
                    Noise = c[n / 10];
                }
                return rms > Math.Max(min, Noise * 2.2);
            }
        }

        sealed class Item
        {
            public long at { get; set; }
            public string text { get; set; }
            public string lang { get; set; }
            public string src { get; set; }
        }

        readonly Func<Task<string>> cookie;
        readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(20) };
        readonly object gate = new object();
        readonly Transcriber tr;
        readonly System.Threading.Timer uploadTimer;
        readonly List<Item> queue = new List<Item>();
        int uploading;

        Mic mic;
        readonly Loopback loopback;                           // shared with the wake word; TrayApp starts / stops it
        readonly Loopback.Reader loopReader;
        Thread clock;
        volatile bool on, media, stopClock;
        long holdUntil;                                       // Environment.TickCount64; Jarvis is listening / talking
        long lastMicFrame;

        Vad roomVad = new Vad(180, 150), mediaVad = new Vad(30, 0);     // loopback is digital: true silence is 0
        readonly Queue<(short[] m, short[] l)> pre = new Queue<(short[], short[])>();
        bool active;
        List<short> segMic, segLoop;
        int segFrames, quiet, roomFrames, mediaFrames;
        long segAt;
        double roomPeak, mediaPeak;
        readonly short[] loopFrame = new short[Mic.Frame];

        public int Sessions { get; private set; }
        public int Uploaded { get; private set; }
        public string LastUpload { get; private set; } = "";
        public string MicState { get; private set; } = "off";
        public event Action Changed;

        public Memory(Func<Task<string>> cookie, Loopback loopback)
        {
            this.cookie = cookie;
            this.loopback = loopback;
            loopReader = loopback.NewReader();
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"JarvisApp/windows/{Const.Version}");
            tr = new Transcriber(OnText);
            tr.Changed += () => Changed?.Invoke();
            uploadTimer = new System.Threading.Timer(_ => _ = Upload(), null, 30000, 30000);
        }

        public bool On => on;
        public bool Paused => on && Environment.TickCount64 < Interlocked.Read(ref holdUntil);

        /// <summary>Tray tooltip words.</summary>
        public string Short
        {
            get
            {
                if (!on) return "memory off";
                var t = tr.State;
                if (t.StartsWith("downloading") || t.StartsWith("error") || t == "loading model") return "memory " + t;
                if (Paused) return "memory paused";
                return roomRole ? "memory on" : "memory: laptop audio only — phone records the room";
            }
        }

        /// <summary>On/off and whether the laptop's own audio is included. UI thread.</summary>
        public void Apply(bool on, bool media)
        {
            this.on = on;
            this.media = media;
            if (on)
            {
                tr.Warm();
                SyncMic();
                if (clock == null)
                {
                    stopClock = false;
                    clock = new Thread(Clock) { IsBackground = true, Name = "jarvis-memory-clock" };
                    clock.Start();
                }
            }
            else
            {
                sendOff = true;
                var m = mic; mic = null;
                stopClock = true; clock = null;
                MicState = "off";
                if (m != null) Task.Run(m.Dispose);
                lock (gate) { Finish(); pre.Clear(); }
                _ = Upload();
            }
            Log.Write($"memory {(on ? "on" : "off")}, laptop audio {(media ? "on" : "off")}");
            Changed?.Invoke();
        }

        // ------------------------------------------------------------------ room role (owner, 2026-11-18)
        // When the phone is with the laptop (same Wi-Fi / same room audio) only the phone records the room: the brain
        // says so in each heartbeat's answer. The laptop then lets go of its memory mic and keeps only its own audio.
        volatile bool roomRole = true;
        string roomWhy = "default";
        bool? lastAnswer;
        int sameAnswers;
        bool sendOff;

        /// <summary>Memory's own mic runs only while memory is on and this laptop records the room. UI thread or upload.</summary>
        void SyncMic()
        {
            lock (micLock)
            {
                bool want = on && roomRole;
                if (want && mic == null)
                {
                    try
                    {
                        var m = new Mic();
                        m.FrameRead += OnMic;
                        m.Failed += e => { MicState = "failed: " + e; Changed?.Invoke(); };
                        m.Start();
                        mic = m;
                        MicState = "running";
                        Log.Write("memory: microphone running");
                    }
                    catch (Exception e) { MicState = e.Message; Log.Write("memory mic: " + e.Message); }
                }
                else if (!want && mic != null)
                {
                    var m = mic; mic = null;
                    Task.Run(m.Dispose);
                    Log.Write("memory: microphone released");
                }
                if (on && !roomRole) MicState = "off (phone records the room)";
            }
        }
        readonly object micLock = new object();

        /// <summary>The brain's answer to a heartbeat (null = unreachable, which means "record the room").</summary>
        void OnRole(bool? room, string why)
        {
            bool r = room ?? true;
            sameAnswers = lastAnswer == r ? sameAnswers + 1 : 1;
            lastAnswer = r;
            if (r != roomRole && sameAnswers >= 2)        // twice in a row (~60 s), so it doesn't flap
            {
                roomRole = r;
                roomWhy = why ?? (room == null ? "brain unreachable" : "");
                Log.Write($"memory: {(r ? "recording the room again" : "laptop audio only")} ({roomWhy})");
                SyncMic();
                Changed?.Invoke();
            }
            else if (r == roomRole && why != null) roomWhy = why;
        }

        /// <summary>Jarvis is listening / talking: what's heard now is the conversation with Jarvis, not memory.</summary>
        public void Hold(bool busy)
        {
            Interlocked.Exchange(ref holdUntil, busy ? Environment.TickCount64 + 120_000 : 0);
            if (busy) lock (gate) { Finish(); pre.Clear(); }
            Changed?.Invoke();
        }

        // ------------------------------------------------------------------ audio
        void OnMic(short[] pcm)
        {
            Interlocked.Exchange(ref lastMicFrame, Environment.TickCount64);
            if (pcm.Length != Mic.Frame) return;
            Frame(pcm);
        }

        /// <summary>Without a working microphone the laptop's audio still needs an 80 ms beat.</summary>
        void Clock()
        {
            var silent = new short[Mic.Frame];
            long next = Environment.TickCount64;
            while (!stopClock)
            {
                next += 80;
                var wait = next - Environment.TickCount64;
                if (wait > 0) Thread.Sleep((int)wait); else if (wait < -1000) next = Environment.TickCount64;
                if (Environment.TickCount64 - Interlocked.Read(ref lastMicFrame) > 600) Frame(silent);
            }
        }

        void Frame(short[] micPcm)
        {
            if (!on) return;
            lock (gate)
            {
                short[] lp = null;
                if (media) { loopReader.Read(loopFrame); lp = (short[])loopFrame.Clone(); }
                if (Paused) return;

                bool room = roomVad.Push(Mic.Rms(micPcm));
                bool med = lp != null && mediaVad.Push(Mic.Rms(lp));
                bool speech = room || med;
                var mp = (short[])micPcm.Clone();

                if (!active)
                {
                    pre.Enqueue((mp, lp)); while (pre.Count > Pre) pre.Dequeue();
                    if (!speech) return;
                    active = true; segFrames = 0; quiet = 0; roomFrames = 0; mediaFrames = 0; roomPeak = 0; mediaPeak = 0;
                    segMic = new List<short>(Mic.Rate * 10); segLoop = new List<short>(Mic.Rate * 10);
                    segAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pre.Count * 80;
                    foreach (var (m, ll) in pre) { segMic.AddRange(m); segLoop.AddRange(ll ?? new short[Mic.Frame]); }
                    pre.Clear();
                    Sessions++;
                }
                else
                {
                    segMic.AddRange(mp);
                    segLoop.AddRange(lp ?? new short[Mic.Frame]);
                }
                segFrames++;
                double rr = Mic.Rms(mp); if (rr > roomPeak) roomPeak = rr;
                if (lp != null) { rr = Mic.Rms(lp); if (rr > mediaPeak) mediaPeak = rr; }
                if (med) mediaFrames++;
                else if (room) roomFrames++;                 // the mic during media speech is mostly the speakers themselves
                quiet = speech ? 0 : quiet + 1;
                if (quiet >= QuietEnd || segFrames >= MaxFrames) Finish();
            }
        }

        /// <summary>Ends the current stretch of speech and hands it to the transcriber. Under gate.</summary>
        void Finish()
        {
            if (!active) return;
            active = false;
            // the mic also hears the laptop's speakers (echo, reverb between sentences): room speech has to stand on its own
            bool med = mediaFrames >= 3;
            bool room = med ? roomFrames >= 10 && roomFrames >= mediaFrames / 3 : roomFrames >= 6;     // 0.5 s: not a single cough or bang
            var ms = segMic; var ls = segLoop;
            segMic = null; segLoop = null;
            if (!room && !med) return;                        // a click or a cough
            short[] pcm;
            string src;
            if (room && med)
            {
                src = "both";
                pcm = new short[ms.Count];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Clamp(ms[i] + ls[i], short.MinValue, short.MaxValue);
            }
            else if (med) { src = "media"; pcm = ls.ToArray(); }
            else { src = "room"; pcm = ms.ToArray(); }
            // the last ~3.5 s were silence (the end-of-speech wait): don't make whisper read them
            int cut = Math.Max(0, Math.Min(quiet - 6, QuietEnd) * Mic.Frame);
            if (cut > 0 && pcm.Length - cut > Mic.Rate) Array.Resize(ref pcm, pcm.Length - cut);
            tr.Add(new Transcriber.Job { At = segAt, Pcm = pcm, Src = src, Note = $"room {roomFrames}f floor {(int)roomVad.Noise} peak {(int)roomPeak}, media {mediaFrames}f floor {(int)mediaVad.Noise} peak {(int)mediaPeak}" });
        }

        // ------------------------------------------------------------------ text -> server
        void OnText(Transcriber.Job j, string text, string lang)
        {
            int n;
            lock (queue)
            {
                queue.Add(new Item { at = j.At, text = text, lang = lang, src = j.Src });
                while (queue.Count > 1000) queue.RemoveAt(0);
                n = queue.Count;
            }
            Changed?.Invoke();
            if (n >= 8) _ = Upload();
        }

        public async Task Upload()
        {
            if (Interlocked.Exchange(ref uploading, 1) == 1) return;
            List<Item> batch = null;
            try
            {
                // a heartbeat every 30 s while on (even without lines): the brain decides who records the room
                lock (queue) { if (queue.Count == 0 && !on && !sendOff) return; batch = new List<Item>(queue); queue.Clear(); }
                bool wasOn = on;
                sendOff = false;
                var tok = await cookie();
                if (string.IsNullOrEmpty(tok)) throw new Exception("not signed in");
                var net = await Task.Run(Net.Current);
                var body = J.S(new { device = "laptop", on = wasOn, roomOn = mic != null, net, items = batch });
                using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/ambient") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                using var res = await http.SendAsync(req);
                if (!res.IsSuccessStatusCode) throw new Exception("HTTP " + (int)res.StatusCode);
                var answer = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                var rv = answer.Prop("room");
                bool? room = rv.ValueKind == System.Text.Json.JsonValueKind.False ? false : rv.ValueKind == System.Text.Json.JsonValueKind.True ? true : null;
                var why = answer.Str("why");
                Uploaded += batch.Count;
                LastUpload = DateTime.Now.ToString("HH:mm:ss");
                if (batch.Count > 0 || room != lastAnswer || DateTime.Now.Minute % 10 == 0 && DateTime.Now.Second < 30)
                    Log.Write($"memory: heartbeat, {batch.Count} line(s), wifi '{net.ssid}' lan '{net.lan}' {net.ip} -> room {(room == null ? "?" : room.Value ? "yes" : "no")} ({why})");
                batch = null;
                if (wasOn) OnRole(room, why);
            }
            catch (Exception e)
            {
                Log.Write("memory upload: " + e.Message);
                if (on) OnRole(null, "brain unreachable");
            }
            finally
            {
                if (batch != null) lock (queue) { queue.InsertRange(0, batch); while (queue.Count > 1000) queue.RemoveAt(0); }
                Interlocked.Exchange(ref uploading, 0);
            }
        }

        /// <summary>ambient.status</summary>
        public object Info(object wake = null)
        {
            int queued; lock (queue) queued = queue.Count;
            return new
            {
                on, media, paused = Paused, transcriber = tr.State, mic = MicState, loopback = media ? loopback.State : "off",
                sessions = Sessions, backlog = tr.Backlog, dropped = tr.Dropped, queued, uploaded = Uploaded, lastUpload = LastUpload,
                roomNoise = (int)roomVad.Noise, mediaNoise = (int)mediaVad.Noise, wake,
                roomRole = roomRole ? "records the room" : "laptop audio only", roomWhy, net = Net.Current(),
            };
        }
    }
}
