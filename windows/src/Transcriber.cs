using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Jarvis
{
    /// <summary>
    /// Listening memory's speech-to-text, ON the laptop: whisper.cpp (Whisper.net, CPU) with the multilingual ggml-base
    /// model (downloaded once to %LOCALAPPDATA%\Jarvis\models, sha256 checked). Language is picked per stretch of speech
    /// among English / Hindi / German. Runs on one low-priority thread; audio never leaves the laptop.
    /// </summary>
    sealed class Transcriber
    {
        public sealed class Job
        {
            public long At;            // unix ms, start of speech
            public short[] Pcm;        // 16 kHz mono
            public string Src;         // room | media | both
            public string Note;        // levels, for the log
        }

        const string ModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";
        const string ModelSha = "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe";
        const long ModelSize = 147951465;
        static readonly string[] Langs = { "en", "hi", "de" };
        const int MaxBacklog = 12;

        static readonly string ModelDir = Path.Combine(Paths.Dir, "models");
        internal static readonly string ModelFile = Path.Combine(ModelDir, "ggml-base.bin");
        internal static bool ModelThere => File.Exists(ModelFile) && new FileInfo(ModelFile).Length == ModelSize;
        static readonly object nativesGate = new object();

        readonly BlockingCollection<Job> work = new BlockingCollection<Job>(new ConcurrentQueue<Job>());
        readonly Action<Job, string, string> done;     // job, text, lang (worker thread)
        Thread worker;
        WhisperFactory factory;
        WhisperProcessor proc;
        readonly List<(string text, float p)> segs = new List<(string, float)>();

        public string State { get; private set; } = "idle";
        public int Dropped { get; private set; }
        public int Backlog => work.Count;
        public event Action Changed;

        public Transcriber(Action<Job, string, string> done) { this.done = done; }

        void SetState(string s) { State = s; try { Changed?.Invoke(); } catch { } }

        /// <summary>Starts the worker (model download / load) if it isn't running yet.</summary>
        public void Warm()
        {
            lock (work)
            {
                if (worker != null) return;
                worker = new Thread(Run) { IsBackground = true, Name = "jarvis-whisper", Priority = ThreadPriority.Lowest };
                worker.Start();
            }
        }

        public void Add(Job j)
        {
            while (work.Count >= MaxBacklog && work.TryTake(out _)) Dropped++;   // continuous media faster than the CPU: keep the newest
            work.Add(j);
            Warm();
        }

        void Run()
        {
            while (true)
            {
                try
                {
                    Ready();
                    foreach (var j in work.GetConsumingEnumerable())
                    {
                        try { Transcribe(j); }
                        catch (Exception e) { Log.Write("whisper transcribe: " + e.Message); }
                    }
                }
                catch (Exception e)
                {
                    Log.Write("whisper: " + e);
                    SetState("error: " + e.Message);
                    try { proc?.Dispose(); } catch { }
                    try { factory?.Dispose(); } catch { }
                    proc = null; factory = null;
                    Thread.Sleep(TimeSpan.FromMinutes(2));
                }
            }
        }

        void Ready()
        {
            if (proc != null) return;
            Download();
            SetState("loading model");
            Natives();
            var t0 = Environment.TickCount64;
            WhisperRt.BeforeLoad();
            try { factory = WhisperFactory.FromPath(ModelFile, new WhisperFactoryOptions { UseGpu = false }); }     // the GPU is for meetings
            finally { WhisperRt.AfterLoad(); }
            int threads = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);
            proc = factory.CreateBuilder()
                .WithLanguage("en")
                .WithThreads(threads)
                .WithNoContext()
                .WithNoSpeechThreshold(0.6f)
                .WithTemperatureInc(0.5f)          // at most 2 retries (default 5): noise made one 28 s stretch take 32 s
                .WithProbabilities()
                .WithSegmentEventHandler(s => segs.Add(((s.Text ?? "").Trim(), s.Probability)))
                .Build();
            Log.Write($"whisper ready: ggml-base, {threads} threads, runtime {RuntimeOptions.LoadedLibrary}, {Environment.TickCount64 - t0} ms");
            SetState("ready");
        }

        /// <summary>The whisper.cpp runtimes (CPU from the exe, Vulkan GPU downloaded once): see WhisperRt.</summary>
        internal static void Natives() => WhisperRt.Natives();

        void Download()
        {
            if (File.Exists(ModelFile) && new FileInfo(ModelFile).Length == ModelSize) return;
            Directory.CreateDirectory(ModelDir);
            var part = ModelFile + ".part";
            Log.Write("whisper model: downloading ggml-base (148 MB)");
            var t0 = Environment.TickCount64;
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
            {
                http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"JarvisApp/windows/{Const.Version}");
                using var res = http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                res.EnsureSuccessStatusCode();
                using var src = res.Content.ReadAsStream();
                using var dst = File.Create(part);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[1 << 16];
                long got = 0; int lastPct = -1;
                int r;
                while ((r = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, r);
                    sha.AppendData(buf, 0, r);
                    got += r;
                    int pct = (int)(got * 100 / ModelSize);
                    if (pct != lastPct && pct % 5 == 0) { lastPct = pct; SetState($"downloading model {pct}%"); }
                }
                dst.Flush();
                var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (got != ModelSize || hash != ModelSha) { dst.Close(); File.Delete(part); throw new Exception($"model download damaged ({got} bytes)"); }
            }
            File.Move(part, ModelFile, true);
            Log.Write($"whisper model: downloaded in {(Environment.TickCount64 - t0) / 1000} s");
        }

        void Transcribe(Job j)
        {
            if (j.Pcm.Length < Mic.Rate / 2) return;
            var t0 = Environment.TickCount64;
            var f = new float[j.Pcm.Length];
            for (int i = 0; i < f.Length; i++) f[i] = j.Pcm[i] / 32768f;
            string lang = "en";
            try
            {
                var (l, _) = proc.DetectLanguageWithProbability(f.AsSpan(), Langs);
                if (!string.IsNullOrEmpty(l)) lang = l;
            }
            catch (Exception e) { Log.Write("whisper language: " + e.Message); }
            proc.ChangeLanguage(lang);
            segs.Clear();
            proc.Process(f);
            var kept = new List<string>();
            foreach (var (text, p) in segs)
            {
                if (p > 0 && p < 0.25f) continue;
                var c = Clean(text);
                if (c != null) kept.Add(c);
            }
            var all = string.Join(" ", kept).Trim();
            if (Repetitive(all)) all = "";
            // dropped lines are shown briefly (whisper's noise words) so the filters can be tuned; kept text is never logged
            string why = "";
            if (segs.Count > 0 && all.Length == 0)
            {
                var raw = string.Join(" ", segs.Select(x => x.text)).Trim();
                var avg = segs.Average(x => x.p);
                why = $" dropped: \"{(raw.Length > 50 ? raw.Substring(0, 50) + "…" : raw)}\" p={avg:0.00}";
            }
            Log.Write($"ambient heard: {j.Src}, {lang}, {all.Length} chars from {j.Pcm.Length / Mic.Rate} s audio in {(Environment.TickCount64 - t0) / 1000.0:0.0} s ({j.Note}){why}");
            if (all.Length >= 2) done(j, all, lang);
        }

        // ------------------------------------------------------------------ whisper's habits on silence / music
        static readonly Regex Brackets = new Regex(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|<[^>]*>|[♪♫♬🎵🎶]+", RegexOptions.Compiled);
        static readonly Regex Junk = new Regex(
            @"^(thank you|thanks|thank you (so|very) much|thanks for watching|thank you for watching|thank you for listening|please subscribe|subscribe|like and subscribe|" +
            @"don'?t forget to (like|subscribe).*|see you (in the )?next (time|video)|i'?ll see you (in the )?next (time|video)|bye|bye bye|goodbye|you|so|okay|ok|oh|uh|um|hmm|mm|ah|" +
            @"the end|music|silence|applause|laughter|vielen dank|danke|danke schön|vielen dank fürs zuschauen|bis zum nächsten mal|tschüss|" +
            @"धन्यवाद|शुक्रिया|सब्सक्राइब करें|.*sous-titr.*|.*amara\.org.*|.*untertitel.*|.*subtitles? (by|from|made|provided).*|.*captions? (by|from).*|" +
            @".*transcri(bed|ption) by.*|.*translated by.*|.*copyright.*|.*all rights reserved.*|.*www\.\S+.*|swr \d{4}|wdr \d{4}|zdf \d{4})$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>The words of one whisper segment, or null when it's a typical hallucination / just noise.</summary>
        public static string Clean(string t)
        {
            if (string.IsNullOrWhiteSpace(t)) return null;
            t = Brackets.Replace(t, " ");
            t = Regex.Replace(t, @"\s+", " ").Trim().Trim('-', '–', '—', '"', '\'', ' ');
            if (t.Length < 2 || !t.Any(char.IsLetter)) return null;
            var bare = Regex.Replace(t.ToLowerInvariant(), @"[\p{P}\p{S}]+", " ");
            bare = Regex.Replace(bare, @"\s+", " ").Trim();
            if (bare.Length < 2 || Junk.IsMatch(bare) || Junk.IsMatch(t.ToLowerInvariant().TrimEnd('.', '!', '?'))) return null;
            return t;
        }

        /// <summary>Whisper's loops on music: one word making up most of a long line.</summary>
        static bool Repetitive(string t)
        {
            var w = Regex.Split(t.ToLowerInvariant(), @"[^\p{L}\p{N}']+").Where(x => x.Length > 0).ToArray();
            if (w.Length < 8) return false;
            var top = w.GroupBy(x => x).Max(g => g.Count());
            return top > w.Length * 0.6;
        }
    }


    /// <summary>
    /// The whisper.cpp runtimes. CPU: inside the exe (Whisper.net.Runtime). GPU (owner 2026-11-21: "faster"): Whisper.net's
    /// Vulkan runtime 1.9.1 (works with the normal NVIDIA / AMD / Intel driver, no CUDA toolkit), downloaded once from
    /// nuget.org (37 MB, sha256 checked) into %LOCALAPPDATA%\Jarvis\whisper\...\runtimes\vulkan\win-x64. Order Vulkan -> CPU;
    /// whisper.cpp is loaded once per process. If a start ever crashed while loading or first using the GPU runtime
    /// (marker files), the GPU is left off from then on (CPU only) and logged.
    /// </summary>
    static class WhisperRt
    {
        const string VkUrl = "https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.vulkan/1.9.1/whisper.net.runtime.vulkan.1.9.1.nupkg";
        const string VkSha = "25fbea771d8aaffc4588a1d6aa1345a7bbc74912a8ada895d1695bbacfc1135a";
        const long VkSize = 36867136;
        static readonly object gate = new object();
        static bool done;
        static string root;
        static int logLines;
        /// <summary>"vulkan ready", "cpu only: why", ...</summary>
        public static string State { get; private set; } = "not loaded";
        /// <summary>Vulkan devices whisper.cpp found (from its own log): index, name, shares system memory (integrated).</summary>
        public static readonly List<(int index, string name, bool uma)> Devices = new List<(int, string, bool)>();
        /// <summary>Settings MeetGpuDevice: -1 = the first dedicated card (not the integrated one).</summary>
        public static int Choice = -1;
        /// <summary>The device to use: the setting, else the first dedicated GPU, else 0.</summary>
        public static int Preferred { get { lock (Devices) { if (Choice >= 0) return Choice; var d = Devices.OrderBy(x => x.index).FirstOrDefault(x => !x.uma); return d.name != null ? d.index : 0; } } }
        public static string Device { get { lock (Devices) { int p = Preferred; return Devices.FirstOrDefault(x => x.index == p).name; } } }
        public static bool DevicesKnown { get { lock (Devices) return Devices.Count > 0; } }
        public static bool VulkanOrder { get; private set; }
        /// <summary>Settings: GPU allowed (MeetGpu).</summary>
        public static volatile bool Allowed = true;
        /// <summary>One GPU job at a time (live words and final lines share the card).</summary>
        public static readonly object GpuLock = new object();
        static string Marker(string what) => Path.Combine(Paths.Dir, "whisper", "gpu-" + what + ".pending");

        public static bool GpuLoaded => RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan;

        public static void Natives()
        {
            lock (gate)
            {
                if (done) return;
                var ver = typeof(WhisperFactory).Assembly.GetName().Version?.ToString() ?? "0";
                root = Path.Combine(Paths.Dir, "whisper", ver);
                var dir = Path.Combine(root, "runtimes", "win-x64");
                Directory.CreateDirectory(dir);
                var asm = Assembly.GetExecutingAssembly();
                int n = 0;
                foreach (var name in asm.GetManifestResourceNames().Where(r => r.StartsWith("whisper/")))
                {
                    n++;
                    var file = Path.Combine(dir, name.Substring(8));
                    using var s = asm.GetManifestResourceStream(name);
                    if (File.Exists(file) && new FileInfo(file).Length == s.Length) continue;
                    using var f = File.Create(file);
                    s.CopyTo(f);
                }
                if (n == 0) throw new Exception("whisper runtime missing from the app");
                RuntimeOptions.LibraryPath = Path.Combine(root, "whisper.dll");
                bool vk = false;
                try { vk = Vulkan(); } catch (Exception e) { State = "cpu only: " + e.Message; Log.Write("whisper gpu runtime: " + e.Message); }
                VulkanOrder = vk;
                RuntimeOptions.RuntimeLibraryOrder = vk ? new List<RuntimeLibrary> { RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu } : new List<RuntimeLibrary> { RuntimeLibrary.Cpu };
                try
                {
                    Whisper.net.Logger.LogProvider.AddLogger((lvl, msg) =>
                    {
                        if (string.IsNullOrWhiteSpace(msg)) return;
                        var m = msg.Trim();
                        // "ggml_vulkan: 1 = NVIDIA GeForce GTX 1650 (NVIDIA) | uma: 0 | ..." (the laptop has Intel UHD as 0)
                        var dm = Regex.Match(m, @"ggml_vulkan: (\d+) = (.+?) \(.*?\| uma: (\d)");
                        if (dm.Success) lock (Devices) { int i = int.Parse(dm.Groups[1].Value); Devices.RemoveAll(d => d.index == i); Devices.Add((i, dm.Groups[2].Value.Trim(), dm.Groups[3].Value == "1")); }
                        if (logLines < 120 && Regex.IsMatch(m, "vulkan|gpu|backend|fail|error|out of memory", RegexOptions.IgnoreCase)) { logLines++; Log.Write("whisper.cpp: " + m); }
                    });
                }
                catch (Exception e) { Log.Write("whisper log hook: " + e.Message); }
                done = true;
            }
        }

        /// <summary>The Vulkan runtime is there (downloaded now if needed) and allowed: true.</summary>
        static bool Vulkan()
        {
            if (!Allowed) { State = "cpu only (GPU turned off in the settings)"; return false; }
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"))) { State = "cpu only (no Vulkan driver)"; return false; }
            foreach (var w in new[] { "load", "run" })
                if (File.Exists(Marker(w)))
                {
                    State = $"cpu only (an earlier start crashed while {(w == "load" ? "loading" : "first using")} the GPU runtime)";
                    Log.Write("whisper: " + State + " — delete " + Marker(w) + " to try again");
                    return false;
                }
            var dir = Path.Combine(root, "runtimes", "vulkan", "win-x64");
            string[] dlls = { "ggml-base-whisper.dll", "ggml-cpu-whisper.dll", "ggml-vulkan-whisper.dll", "ggml-whisper.dll", "whisper.dll" };
            if (!dlls.All(d => File.Exists(Path.Combine(dir, d))))
            {
                var t0 = Environment.TickCount64;
                Log.Write("whisper gpu runtime: downloading Whisper.net Vulkan runtime (37 MB)");
                var tmp = Path.Combine(Path.GetTempPath(), "jarvis-vk-" + Environment.ProcessId + ".nupkg");
                try
                {
                    using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
                    using (var res = http.GetAsync(VkUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                    {
                        res.EnsureSuccessStatusCode();
                        using var src = res.Content.ReadAsStream();
                        using var dst = File.Create(tmp);
                        src.CopyTo(dst);
                    }
                    var fi = new FileInfo(tmp);
                    string hash;
                    using (var fs = File.OpenRead(tmp)) hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                    if (fi.Length != VkSize || hash != VkSha) throw new Exception($"Vulkan runtime download damaged ({fi.Length} bytes)");
                    var part = dir + ".part";
                    if (Directory.Exists(part)) Directory.Delete(part, true);
                    Directory.CreateDirectory(part);
                    using (var zip = System.IO.Compression.ZipFile.OpenRead(tmp))
                        foreach (var d in dlls)
                        {
                            var e = zip.GetEntry("build/win-x64/" + d) ?? throw new Exception("Vulkan runtime: " + d + " missing");
                            System.IO.Compression.ZipFileExtensions.ExtractToFile(e, Path.Combine(part, d), true);
                        }
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.CreateDirectory(Path.GetDirectoryName(dir));
                    Directory.Move(part, dir);
                    Log.Write($"whisper gpu runtime: ready in {(Environment.TickCount64 - t0) / 1000.0:0.0} s");
                }
                finally { try { File.Delete(tmp); } catch { } }
            }
            State = "vulkan runtime present";
            return true;
        }

        /// <summary>Around the first whisper.cpp load of the process (when the Vulkan runtime is in the order).</summary>
        public static void BeforeLoad() { if (VulkanOrder && RuntimeOptions.LoadedLibrary == null) try { File.WriteAllText(Marker("load"), DateTime.Now.ToString("s")); } catch { } }
        public static void AfterLoad()
        {
            try { File.Delete(Marker("load")); } catch { }
            if (VulkanOrder && State == "vulkan runtime present") State = GpuLoaded ? "vulkan loaded" : "cpu (Vulkan runtime didn't load)";
        }

        static bool firstRunDone;
        /// <summary>Around the first GPU inference of the process.</summary>
        public static void BeforeGpuRun() { if (!firstRunDone) try { File.WriteAllText(Marker("run"), DateTime.Now.ToString("s")); } catch { } }
        public static void AfterGpuRun() { if (!firstRunDone) { firstRunDone = true; try { File.Delete(Marker("run")); } catch { } } }

        public static object Info() { lock (Devices) return new { state = State, loaded = RuntimeOptions.LoadedLibrary?.ToString(), device = Device, preferred = Preferred, devices = Devices.Select(d => $"{d.index}: {d.name}{(d.uma ? " (integrated)" : "")}").ToList(), allowed = Allowed }; }
    }

    /// <summary>whisper.cpp models in %LOCALAPPDATA%\Jarvis\models, downloaded on first use (sha256 checked, progress logged).</summary>
    static class ModelStore
    {
        public sealed record M(string Name, string File, long Size, string Sha);
        public static readonly M[] All =
        {
            new M("base", "ggml-base.bin", 147951465, "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
            new M("base-q8", "ggml-base-q8_0.bin", 81768585, "c577b9a86e7e048a0b7eada054f4dd79a56bbfa911fbdacf900ac5b567cbb7d9"),
            new M("small-q8", "ggml-small-q8_0.bin", 264464607, "49c8fb02b65e6049d5fa6c04f81f53b867b5ec9540406812c643f177317f779f"),
            new M("small", "ggml-small.bin", 487601967, "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
            new M("medium-q5", "ggml-medium-q5_0.bin", 539212467, "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f"),
            new M("turbo-q5", "ggml-large-v3-turbo-q5_0.bin", 574041195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"),
            new M("turbo-q8", "ggml-large-v3-turbo-q8_0.bin", 874188075, "317eb69c11673c9de1e1f0d459b253999804ec71ac4c23c17ecf5fbe24e259a1"),
            new M("turbo", "ggml-large-v3-turbo.bin", 1624555275, "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69"),
        };
        static readonly string Dir = Path.Combine(Paths.Dir, "models");
        static readonly Dictionary<string, Task<bool>> running = new Dictionary<string, Task<bool>>();
        /// <summary>"downloading turbo-q5 45%" while a download runs, else "".</summary>
        public static string Progress { get; private set; } = "";
        public static event Action Changed;

        public static M Find(string name) => All.FirstOrDefault(m => m.Name == name);
        public static string PathOf(string name) => Path.Combine(Dir, Find(name)?.File ?? "none.bin");
        public static bool There(string name) { var m = Find(name); return m != null && File.Exists(PathOf(name)) && new FileInfo(PathOf(name)).Length == m.Size; }

        public static Task<bool> Ensure(string name)
        {
            if (There(name)) return Task.FromResult(true);
            if (Find(name) == null) return Task.FromResult(false);
            lock (running)
            {
                if (running.TryGetValue(name, out var t) && !t.IsCompleted) return t;
                return running[name] = Task.Run(() => Download(Find(name)));
            }
        }

        static async Task<bool> Download(M m)
        {
            var file = PathOf(m.Name);
            var part = file + ".part";
            var t0 = Environment.TickCount64;
            try
            {
                Directory.CreateDirectory(Dir);
                Log.Write($"whisper model: downloading {m.Name} ({m.Size >> 20} MB)");
                using var http = new HttpClient { Timeout = TimeSpan.FromHours(1) };
                http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"JarvisApp/windows/{Const.Version}");
                using var res = await http.GetAsync("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + m.File, HttpCompletionOption.ResponseHeadersRead);
                res.EnsureSuccessStatusCode();
                using (var src = await res.Content.ReadAsStreamAsync())
                using (var dst = File.Create(part))
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buf = new byte[1 << 17];
                    long got = 0; int lastPct = -1, r;
                    while ((r = await src.ReadAsync(buf)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, r));
                        sha.AppendData(buf, 0, r);
                        got += r;
                        int pct = (int)(got * 100 / m.Size);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            Progress = $"downloading speech model {m.Name} {pct}%";
                            if (pct % 10 == 0) { Log.Write("whisper model: " + Progress); try { Changed?.Invoke(); } catch { } }
                        }
                    }
                    var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    if (got != m.Size || hash != m.Sha) throw new Exception($"download damaged ({got} bytes)");
                }
                File.Move(part, file, true);
                Log.Write($"whisper model: {m.Name} downloaded in {(Environment.TickCount64 - t0) / 1000} s");
                return true;
            }
            catch (Exception e)
            {
                Log.Write($"whisper model {m.Name}: {e.Message}");
                try { File.Delete(part); } catch { }
                return false;
            }
            finally { Progress = ""; try { Changed?.Invoke(); } catch { } }
        }

        public static object Info() => All.Select(m => new { m.Name, mb = m.Size >> 20, there = There(m.Name) }).ToList();
    }

    /// <summary>
    /// Meeting translate's speech-to-text on the laptop: one whisper.cpp model, on the GPU (Vulkan) when there is one, else
    /// the CPU. Several processors with different audio windows (audio_ctx: 192 = 3.8 s, 384 = 7.7 s, 0 = the full 30 s);
    /// each pass uses the smallest window that holds the audio (the encoder's work grows with it). Greedy, no fallback
    /// retries. Own instance per use (live words / final lines), so neither waits behind listening memory.
    /// </summary>
    sealed class QuickStt : IDisposable
    {
        public const double MaxSeconds = 7.5;
        WhisperFactory factory;
        readonly List<(int ctx, WhisperProcessor p)> procs = new List<(int, WhisperProcessor)>();
        readonly List<(string text, string lang)> segs = new List<(string, string)>();
        readonly object gate = new object();
        public string Model { get; private set; } = "";
        public string Lang { get; private set; }
        /// <summary>The language whisper heard in the last pass (useful with "auto").</summary>
        public string LastLang { get; private set; }
        public bool Gpu { get; private set; }
        /// <summary>"Any" mode (owner 2026-11-21): detect the language only among {de, en, hi}, never a 4th one.</summary>
        public bool Restrict;
        public bool Ready => procs.Count > 0;
        public string Error { get; private set; } = "";
        public long LoadMs { get; private set; }
        public long LastMs { get; private set; }
        public int Threads { get; private set; }
        public int Device { get; private set; } = -1;
        public string Ctxs => string.Join("/", procs.Select(x => x.ctx));

        /// <summary>Old call: ggml-base on the CPU (or GPU if asked), windows 192 + ctx.</summary>
        public bool Load(string lang, int ctx = 384, int threads = 0) => Load("base", lang, false, ctx > 192 ? new[] { 192, ctx } : new[] { ctx }, threads);

        /// <summary>Loads model (call off the UI thread; downloads it first if needed). lang = de/en/... or auto.</summary>
        public bool Load(string model, string lang, bool gpu, int[] ctxs, int threads = 0, int device = -1)
        {
            lock (gate)
            {
                try
                {
                    if (!ModelStore.There(model) && !ModelStore.Ensure(model).GetAwaiter().GetResult()) { Error = "model " + model + " couldn't be downloaded"; return false; }
                    var t0 = Environment.TickCount64;
                    WhisperRt.Natives();
                    gpu = gpu && WhisperRt.VulkanOrder && WhisperRt.Allowed;
                    WhisperRt.BeforeLoad();
                    bool known = WhisperRt.DevicesKnown;
                    int dev = device >= 0 ? device : WhisperRt.Preferred;
                    try { factory = WhisperFactory.FromPath(ModelStore.PathOf(model), new WhisperFactoryOptions { UseGpu = gpu, GpuDevice = dev }); }
                    finally { WhisperRt.AfterLoad(); }
                    if (gpu && !known && device < 0 && WhisperRt.DevicesKnown && WhisperRt.Preferred != dev)
                    {   // the first load of the process found the devices only now: again on the dedicated card
                        factory.Dispose();
                        dev = WhisperRt.Preferred;
                        factory = WhisperFactory.FromPath(ModelStore.PathOf(model), new WhisperFactoryOptions { UseGpu = gpu, GpuDevice = dev });
                    }
                    Device = gpu ? dev : -1;
                    Gpu = gpu && WhisperRt.GpuLoaded;
                    if (threads <= 0) threads = Gpu ? 4 : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
                    Threads = threads;
                    foreach (var c in ctxs.Distinct().OrderBy(c => c == 0 ? int.MaxValue : c))
                    {
                        var b = factory.CreateBuilder()
                            .WithLanguage(string.IsNullOrEmpty(lang) || lang == "auto" ? "auto" : lang)
                            .WithThreads(threads)
                            .WithNoContext()
                            .WithTemperatureInc(0f)
                            .WithNoSpeechThreshold(0.6f)
                            .WithSegmentEventHandler(x => segs.Add(((x.Text ?? "").Trim(), x.Language)));
                        if (c > 0) b = b.WithAudioContextSize(c);
                        procs.Add((c, b.Build()));
                    }
                    Model = model; Lang = lang;
                    // first use allocates whisper.cpp's buffers (and compiles GPU pipelines): now, not on the first line.
                    // Not with "auto" on the CPU: detection costs 3-4 s a pass there (measured 2026-11-21)
                    if (lang != "auto" || Gpu)
                    {
                        var tw = Environment.TickCount64;
                        var quiet = new float[Mic.Rate];
                        foreach (var (_, p) in procs)
                            try { if (Gpu) { lock (WhisperRt.GpuLock) { WhisperRt.BeforeGpuRun(); p.Process(quiet); WhisperRt.AfterGpuRun(); } } else p.Process(quiet); }
                            catch (Exception e) { Log.Write("meeting whisper warm-up: " + e.Message); }
                        segs.Clear();
                        Log.Write($"meeting whisper {model} warm-up {Environment.TickCount64 - tw} ms");
                    }
                    LoadMs = Environment.TickCount64 - t0;
                    Log.Write($"meeting whisper ready: {model} on {(Gpu ? $"GPU {Device} " + (WhisperRt.Devices.FirstOrDefault(d => d.index == Device).name ?? "(vulkan)") : "CPU")}, {lang}, ctx {Ctxs}, {threads} threads, {LoadMs} ms");
                    return true;
                }
                catch (Exception e) { Error = e.Message; Log.Write($"meeting whisper {model}: {e.Message}"); DisposeLocked(); return false; }
            }
        }

        /// <summary>The meeting's language became known ("Any" mode): no detection pass any more.</summary>
        public void SetLanguage(string lang)
        {
            lock (gate)
            {
                if (procs.Count == 0 || lang == Lang) return;
                try { foreach (var (_, p) in procs) p.ChangeLanguage(lang); Lang = lang; } catch (Exception e) { Log.Write("meeting whisper language: " + e.Message); }
            }
        }

        /// <summary>Text of 16 kHz mono audio, cleaned of whisper's noise words; "" if nothing. maxSeconds: only the newest part.</summary>
        public string Run(short[] pcm, double maxSeconds = MaxSeconds)
        {
            lock (gate)
            {
                if (procs.Count == 0) return "";
                int max = (int)(maxSeconds * Mic.Rate), off = Math.Max(0, pcm.Length - max), n = pcm.Length - off;
                var f = new float[Math.Max(n, Mic.Rate)];                 // at least 1 s (whisper.cpp skips shorter input)
                for (int i = 0; i < n; i++) f[i] = pcm[off + i] / 32768f;
                double secs = f.Length / (double)Mic.Rate + 0.3;
                var p = procs.FirstOrDefault(x => x.ctx == 0 || x.ctx * 0.02 >= secs).p ?? procs[^1].p;
                segs.Clear();
                // "Any" mode: restrict Whisper's language detection to de / en / hi (the highest-probability of the three),
                // then transcribe in that language. No 4th language is ever chosen. Skipped once the language is fixed.
                if (Restrict && (Lang == null || Lang == "auto"))
                {
                    try
                    {
                        string dl; float dp;
                        if (Gpu) lock (WhisperRt.GpuLock) { WhisperRt.BeforeGpuRun(); (dl, dp) = p.DetectLanguageWithProbability(f.AsSpan(), MeetingTranslate.Three); WhisperRt.AfterGpuRun(); }
                        else (dl, dp) = p.DetectLanguageWithProbability(f.AsSpan(), MeetingTranslate.Three);
                        if (!string.IsNullOrEmpty(dl)) { p.ChangeLanguage(dl); LastLang = dl; }
                    }
                    catch (Exception e) { Log.Write("meeting whisper detect (de/en/hi): " + e.Message); }
                }
                var t0 = Environment.TickCount64;
                if (Gpu) lock (WhisperRt.GpuLock) { WhisperRt.BeforeGpuRun(); p.Process(f); WhisperRt.AfterGpuRun(); }
                else p.Process(f);
                LastMs = Environment.TickCount64 - t0;
                var l = segs.Select(x => x.lang).FirstOrDefault(x => !string.IsNullOrEmpty(x));
                if (l != null) LastLang = l;
                var kept = segs.Select(x => Transcriber.Clean(x.text)).Where(x => x != null);
                return MeetingTranslate.Unloop(string.Join(" ", kept).Trim());
            }
        }

        void DisposeLocked()
        {
            foreach (var (_, p) in procs) try { p.Dispose(); } catch { }
            procs.Clear();
            try { factory?.Dispose(); } catch { }
            factory = null;
        }

        public void Dispose() { lock (gate) DisposeLocked(); }
    }
}
