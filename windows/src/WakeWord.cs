using System.Net.Http.Headers;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Jarvis
{
    /// <summary>
    /// "Hey Jarvis" as on Android: openWakeWord's hey_jarvis model on onnxruntime, fed from the microphone
    /// (80 ms frames). A hit is confirmed by Whisper on the server (the last 2.5 s) before anything happens.
    ///   last 1280 + 480 samples -> melspectrogram.onnx -> 8 x 32 (x/10 + 2)
    ///   last 76 mel frames -> embedding_model.onnx -> 96;  last 16 embeddings -> hey_jarvis_v0.1.onnx -> score
    /// Same public shape as the old Windows-speech Wake: Set(on), Problem, Running, Heard, Changed.
    /// </summary>
    sealed class Wake
    {
        const int Ctx = 480, Bins = 32, MelNew = 8, MelWin = 76, Emb = 96, EmbWin = 16;
        const float Threshold = 0.3f;
        static readonly Regex SaidJarvis = new Regex(@"(?i)\b(hey|hi|ok|okay)?\W*(j|ch|dj|g|tr)(a|e|aa|er|ar)r?(v|b|w)(i|ee|e|a)s\b|jarvis");
        static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };

        const float LoopThreshold = 0.2f;     // lower than the mic's: here it only has to say "the laptop said it"

        readonly Action<Action> ui;
        readonly Func<Task<string>> cookie;
        readonly Loopback.Reader loop;        // what the laptop itself plays (videos, music, Jarvis's own voice)
        long loopHitAt, speakingUntil, lastLoopLog;
        int accepted, ignoredMedia, ignoredSpeaking, ignoredServer;
        readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        InferenceSession mel, emb, kws;
        Mic mic;
        int gen;
        bool want;

        public string Problem { get; private set; }
        public bool Running => mic != null;
        public event Action Heard;      // UI thread
        public event Action Changed;    // UI thread

        public Wake(Action<Action> ui, Func<Task<string>> cookie, Loopback.Reader loop) { this.ui = ui; this.cookie = cookie; this.loop = loop; }

        /// <summary>Jarvis is talking (orb not idle): no wakes until 1.5 s after it stops.</summary>
        public void Speaking(bool on) => Interlocked.Exchange(ref speakingUntil, on ? long.MaxValue : Environment.TickCount64 + 1500);

        public object Stats() => new { accepted, ignoredLaptopAudio = ignoredMedia, ignoredJarvisSpeaking = ignoredSpeaking, ignoredByServer = ignoredServer };

        public async Task Set(bool on)
        {
            want = on;
            await gate.WaitAsync();
            try { if (want) StartCore(); else StopCore(); }
            finally { gate.Release(); Changed?.Invoke(); }
        }

        static InferenceSession Open(string name)
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new Exception("missing " + name);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var o = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
            return new InferenceSession(ms.ToArray(), o);
        }

        void StartCore()
        {
            if (mic != null) return;
            try
            {
                mel ??= Open("melspectrogram.onnx");
                emb ??= Open("embedding_model.onnx");
                kws ??= Open("hey_jarvis_v0.1.onnx");
                int g = ++gen;
                var m = new Mic();
                var st = new State();
                var ls = new State();
                var env = new Env();
                var lbuf = new short[Mic.Frame];
                m.FrameRead += pcm => { if (g == gen) Frame(st, ls, env, lbuf, pcm, g); };
                m.Failed += e => ui(() => { Problem = e; Changed?.Invoke(); });
                m.Start();
                mic = m;
                Problem = null;
                Log.Write("wake listening");
            }
            catch (Exception e)
            {
                Problem = e.Message;
                Log.Write("wake start: " + e);
            }
        }

        void StopCore()
        {
            var m = mic;
            mic = null;
            gen++;
            if (m != null) Task.Run(m.Dispose);
        }

        sealed class State
        {
            public readonly float[] Audio = new float[Ctx + Mic.Frame];
            public readonly float[] Mel = Enumerable.Repeat(1f, MelWin * Bins).ToArray();
            public readonly float[] Embs = new float[EmbWin * Emb];
            public readonly short[] Ring = new short[Mic.Rate * 5 / 2];
            public int RingPos, EmbCount;
            public DateTime LastHit;
        }

        /// <summary>Loudness of the last 40 frames (3.2 s) of both streams, for the "is the mic only hearing the speakers" check.</summary>
        sealed class Env
        {
            public readonly double[] Mic = new double[40], Loop = new double[40];
            public int Pos;
            public long LoopSoundAt;
        }

        void Frame(State st, State ls, Env env, short[] lbuf, short[] pcm, int g)
        {
            if (pcm.Length != Mic.Frame) return;
            loop?.Read(lbuf);
            double mr = Mic.Rms(pcm), lr = loop == null ? 0 : Mic.Rms(lbuf);
            env.Mic[env.Pos] = mr; env.Loop[env.Pos] = lr; env.Pos = (env.Pos + 1) % env.Mic.Length;
            long now = Environment.TickCount64;
            if (lr > 0) env.LoopSoundAt = now;

            // the same wake word model on the laptop's own audio, always running so it's warm when playback starts
            // (it needs ~2 s of audio before it scores; skipping silence let the first "Hey Jarvis" of a video through)
            if (loop != null)
            {
                float lsc = Run(ls, lbuf);
                if (lsc >= LoopThreshold)
                {
                    Interlocked.Exchange(ref loopHitAt, now);
                    if (now - lastLoopLog > 2000) { lastLoopLog = now; Log.Write($"wake word in laptop audio ({lsc:0.00})"); }
                }
            }

            float score = Run(st, pcm);
            if (score < Threshold || DateTime.UtcNow - st.LastHit < TimeSpan.FromSeconds(2)) return;
            st.LastHit = DateTime.UtcNow;
            var clip = new short[st.Ring.Length];
            for (int i = 0; i < clip.Length; i++) clip[i] = st.Ring[(st.RingPos + i) % st.Ring.Length];
            var m = new double[40]; var l = new double[40];
            for (int i = 0; i < 40; i++) { int k = (env.Pos + i) % 40; m[i] = env.Mic[k]; l[i] = env.Loop[k]; }
            _ = Confirm(score, clip, g, now, m, l);
        }

        /// <summary>One 80 ms frame through mel -> embedding -> hey_jarvis; -1 until enough audio was seen.</summary>
        float Run(State s, short[] pcm)
        {
            foreach (var v in pcm) { s.Ring[s.RingPos] = v; s.RingPos = (s.RingPos + 1) % s.Ring.Length; }
            Array.Copy(s.Audio, Mic.Frame, s.Audio, 0, Ctx);
            for (int i = 0; i < Mic.Frame; i++) s.Audio[Ctx + i] = pcm[i];

            float[] melOut;
            using (var r = mel.Run(new[] { NamedOnnxValue.CreateFromTensor(mel.InputMetadata.Keys.First(), new DenseTensor<float>(s.Audio, new[] { 1, Ctx + Mic.Frame })) }))
                melOut = r.First().AsEnumerable<float>().ToArray();
            if (melOut.Length < MelNew * Bins) return -1;
            Array.Copy(s.Mel, MelNew * Bins, s.Mel, 0, (MelWin - MelNew) * Bins);
            for (int i = 0; i < MelNew * Bins; i++) s.Mel[(MelWin - MelNew) * Bins + i] = melOut[i] / 10f + 2f;

            Array.Copy(s.Embs, Emb, s.Embs, 0, (EmbWin - 1) * Emb);
            using (var r = emb.Run(new[] { NamedOnnxValue.CreateFromTensor(emb.InputMetadata.Keys.First(), new DenseTensor<float>(s.Mel, new[] { 1, MelWin, Bins, 1 })) }))
            {
                var e = r.First().AsEnumerable<float>().ToArray();
                Array.Copy(e, 0, s.Embs, (EmbWin - 1) * Emb, Math.Min(Emb, e.Length));
            }
            if (++s.EmbCount < EmbWin + MelWin / MelNew) return -1;

            using (var r = kws.Run(new[] { NamedOnnxValue.CreateFromTensor(kws.InputMetadata.Keys.First(), new DenseTensor<float>(s.Embs, new[] { 1, EmbWin, Emb })) }))
                return r.First().AsEnumerable<float>().First();
        }

        /// <summary>Whisper checks the last 2.5 s really said "Jarvis" (a bare model hit woke Jarvis by itself on Android).</summary>
        async Task Confirm(float score, short[] clip, int g, long hitAt, double[] micEnv, double[] loopEnv)
        {
            var server = Check(clip);
            // a wake word in the laptop audio can show up a little after the mic's (buffering): look 1.2 s on
            var wait = hitAt + 1200 - Environment.TickCount64;
            if (wait > 0) await Task.Delay((int)wait);
            var why = WakeGate.Reason(hitAt, Interlocked.Read(ref loopHitAt), Interlocked.Read(ref speakingUntil), micEnv, loopEnv, out var corr, out var loopMean);
            if (why != null)
            {
                if (why.StartsWith("Jarvis")) ignoredSpeaking++; else ignoredMedia++;
                Log.Write($"wake ignored: {why} ({score:0.00}, echo {corr:0.00}, laptop level {loopMean:0}, mic level {micEnv.Average():0})");
                try { await server; } catch { }
                return;
            }
            var heard = await server;
            bool ok = heard != null && SaidJarvis.IsMatch(heard);
            if (ok) accepted++; else ignoredServer++;
            Log.Write($"wake {(ok ? "" : "ignored ")}({score:0.00}): '{heard}'");
            if (ok) ui(() => { if (g == gen && want) Heard?.Invoke(); });
        }

        async Task<string> Check(short[] clip)
        {
            string heard = null;
            try
            {
                var tok = await ui2(cookie);
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent("wake"), "mode");
                var audio = new ByteArrayContent(Mic.Wav(clip));
                audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(audio, "audio", "a.wav");
                using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/listen") { Content = form };
                req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                using var res = await http.SendAsync(req);
                var body = await res.Content.ReadAsStringAsync();
                if (res.IsSuccessStatusCode) heard = System.Text.Json.JsonDocument.Parse(body).RootElement.Str("text");
            }
            catch (Exception e) { Log.Write("wake check: " + e.Message); }
            return heard;
        }

        Task<string> ui2(Func<Task<string>> f)
        {
            var t = new TaskCompletionSource<string>();
            ui(async () => { try { t.SetResult(await f()); } catch (Exception e) { t.SetException(e); } });
            return t.Task;
        }
    }

    /// <summary>
    /// Owner's rule (2026-11-18): only a real person in the room wakes Jarvis, never the laptop's own sound (videos,
    /// music, Jarvis's own voice). Pure logic, checked by "Jarvis.exe --selftest-wake".
    /// </summary>
    static class WakeGate
    {
        /// <summary>
        /// Why a mic wake at hitAt must be ignored, or null. Envelopes = per-frame loudness of the last 3.2 s.
        /// Echo >= 0.7: two independent talkers stay below ~0.6 over 3.2 s, the speakers heard by the mic score ~0.75-1.
        /// </summary>
        public static string Reason(long hitAt, long loopHitAt, long speakingUntil, double[] micEnv, double[] loopEnv, out double corr, out double loopMean)
        {
            loopMean = loopEnv.Average();
            corr = Echo(micEnv, loopEnv);
            if (speakingUntil > hitAt) return "Jarvis speaking";
            if (loopHitAt != 0 && Math.Abs(loopHitAt - hitAt) <= 1500) return "laptop audio (the wake word is in what it plays)";
            // loopback is digital (silence = 0) and follows the volume slider: 39 was a loud test voice
            if (loopMean >= 8 && corr >= 0.7) return "laptop audio (the mic only hears the speakers)";
            return null;
        }

        /// <summary>How closely the mic's loudness follows the laptop audio's (best Pearson over +-3 frames of delay).</summary>
        public static double Echo(double[] mic, double[] loop)
        {
            double best = 0;
            for (int lag = -3; lag <= 3; lag++)
            {
                var a = new List<double>(); var b = new List<double>();
                for (int i = 0; i < mic.Length; i++)
                {
                    int j = i - lag;
                    if (j < 0 || j >= loop.Length) continue;
                    a.Add(Math.Log(1 + mic[i])); b.Add(Math.Log(1 + loop[j]));
                }
                if (a.Count < 10) continue;
                double ma = a.Average(), mb = b.Average(), sab = 0, saa = 0, sbb = 0;
                for (int i = 0; i < a.Count; i++) { sab += (a[i] - ma) * (b[i] - mb); saa += (a[i] - ma) * (a[i] - ma); sbb += (b[i] - mb) * (b[i] - mb); }
                if (saa < 1e-6 || sbb < 1e-6) continue;
                best = Math.Max(best, sab / Math.Sqrt(saa * sbb));
            }
            return best;
        }

        /// <summary>Synthetic cases for the gate; results go to jarvis.log. True when all pass.</summary>
        public static bool SelfTest()
        {
            var rnd = new Random(7);
            const int N = 40;
            double[] Speech(int seed)
            {
                var r = new Random(seed); bool on = false;
                return Enumerable.Range(0, N).Select(_ => { if (r.NextDouble() < 0.25) on = !on; return on ? 2000.0 + r.Next(1500) : 80.0 + r.Next(60); }).ToArray();
            }
            double[] Quiet() => Enumerable.Range(0, N).Select(_ => 30.0 + rnd.Next(20)).ToArray();
            double[] Zero() => new double[N];
            double[] Echoed(double[] src, int delay, double gain) => Enumerable.Range(0, N).Select(i => (i - delay >= 0 ? src[i - delay] * gain : 0) + 35 + rnd.Next(15)).ToArray();
            double[] Steady(double v) => Enumerable.Range(0, N).Select(_ => v + rnd.Next((int)(v / 10) + 1)).ToArray();
            long t = 100_000;
            var video = Speech(3);
            var person = Speech(11);
            var cases = new (string name, bool reject, string why)[]
            {
                ("person, laptop silent", false, Reason(t, 0, 0, person, Zero(), out _, out _)),
                ("person while music plays", false, Reason(t, 0, 0, person, Steady(900), out _, out _)),
                ("person while a different video talks", false, Reason(t, 0, 0, person, Speech(5), out _, out _)),
                ("video heard through the speakers, quiet echo", true, Reason(t, 0, 0, Echoed(video, 2, 0.1), video, out _, out _)),
                ("video heard through the speakers (echo)", true, Reason(t, 0, 0, Echoed(video, 1, 0.3), video, out _, out _)),
                ("wake word in the laptop audio 0.4 s later", true, Reason(t, t + 400, 0, person, video, out _, out _)),
                ("wake word in the laptop audio 1 s before", true, Reason(t, t - 1000, 0, person, video, out _, out _)),
                ("old laptop wake word (5 s before)", false, Reason(t, t - 5000, 0, person, Zero(), out _, out _)),
                ("Jarvis speaking", true, Reason(t, 0, long.MaxValue, person, Zero(), out _, out _)),
                ("1 s after Jarvis spoke", true, Reason(t, 0, t + 500, person, Zero(), out _, out _)),
                ("3 s after Jarvis spoke", false, Reason(t, 0, t - 1500, person, Zero(), out _, out _)),
                ("quiet room, quiet laptop", false, Reason(t, 0, 0, Quiet(), Zero(), out _, out _)),
            };
            bool all = true;
            foreach (var (name, reject, why) in cases)
            {
                bool ok = reject == (why != null);
                all &= ok;
                Log.Write($"selftest wake gate: {(ok ? "PASS" : "FAIL")} {name} -> {why ?? "wake allowed"}");
            }
            Log.Write($"selftest wake gate: {(all ? "all passed" : "FAILED")}");
            return all;
        }
    }
}
