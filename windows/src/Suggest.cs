using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Jarvis
{
    /// <summary>
    /// One Claude Code CLI process on this laptop, kept running (stream-json in/out, no tools, no saved session): a turn
    /// costs one model call and no start-up (~0.9-1.1 s for Haiku, measured 2026-11-21 with the same CLI on the server).
    /// Hidden (CreateNoWindow). Content may be text or Claude content blocks (text + images).
    /// </summary>
    sealed class ClaudeProc
    {
        readonly string model, name;
        readonly Func<string> system;
        readonly object gate = new object();
        Process proc;
        int turnsSent, turnsDone, slow;
        readonly Dictionary<int, TaskCompletionSource<string>> waiting = new Dictionary<int, TaskCompletionSource<string>>();
        readonly StringBuilder reply = new StringBuilder();
        string errTail = "";
        public bool Dead { get; private set; }
        public string State { get; private set; } = "not started";
        public string Path { get; private set; } = "";
        public long LastMs { get; private set; } = -1;
        public int Turns => turnsSent;

        public ClaudeProc(string model, Func<string> system, string name) { this.model = model; this.system = system; this.name = name; }

        public bool Running { get { lock (gate) return proc != null; } }

        /// <summary>Starts the process if it isn't running (and wasn't found unusable).</summary>
        public void Start()
        {
            lock (gate) if (proc != null || Dead) return;
            Task.Run(Spawn);
        }

        /// <summary>Stops it; it may be started again (Dead is cleared).</summary>
        public void Stop(string why)
        {
            Process p;
            lock (gate)
            {
                p = proc; proc = null; Dead = false; slow = 0;
                foreach (var t in waiting.Values) t.TrySetResult(null);
                waiting.Clear();
            }
            if (p != null) Task.Run(() => Kill(p, why));
        }

        void Kill(Process p, string why)
        {
            try { p.StandardInput.Close(); } catch { }
            try { if (!p.WaitForExit(800)) p.Kill(true); } catch { }
            try { p.Dispose(); } catch { }
            Log.Write($"claude {name}: stopped ({why})");
        }

        /// <summary>The Claude Code CLI on this laptop (standalone install, WinGet, PATH, or the copy the Claude desktop app keeps).</summary>
        public static string Find()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                   local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var list = new List<string>
            {
                System.IO.Path.Combine(home, ".local", "bin", "claude.exe"),
                System.IO.Path.Combine(local, "Microsoft", "WinGet", "Links", "claude.exe"),
                System.IO.Path.Combine(local, "Programs", "claude", "claude.exe"),
                System.IO.Path.Combine(local, "Programs", "Claude Code", "claude.exe"),
            };
            foreach (var p in list) if (File.Exists(p)) return p;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { var p = System.IO.Path.Combine(dir.Trim().Trim('"'), "claude.exe"); if (dir.Length > 0 && File.Exists(p) && !p.Contains("WindowsApps")) return p; } catch { }
            }
            // the Claude desktop app's copy: %LOCALAPPDATA%\Claude-Data\<app>\claude-code\<version>\<build>\claude.exe (newest)
            try
            {
                var root = System.IO.Path.Combine(local, "Claude-Data");
                if (Directory.Exists(root))
                {
                    var best = Directory.GetDirectories(root)
                        .Select(a => System.IO.Path.Combine(a, "claude-code")).Where(Directory.Exists)
                        .SelectMany(cc => Directory.GetDirectories(cc)).SelectMany(v => Directory.GetDirectories(v))
                        .Select(b => new FileInfo(System.IO.Path.Combine(b, "claude.exe"))).Where(f => f.Exists)
                        .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                    if (best != null) return best.FullName;
                }
            }
            catch (Exception e) { Log.Write("find claude: " + e.Message); }
            return null;
        }

        void Spawn()
        {
            try
            {
                var exe = Find();
                if (exe == null) { Dead = true; State = "Claude Code not found on this laptop"; Log.Write($"claude {name}: {State}"); return; }
                Path = exe;
                var cwd = System.IO.Path.Combine(Paths.Dir, "assistant");          // empty folder: no project files / CLAUDE.md
                Directory.CreateDirectory(cwd);
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
                    WorkingDirectory = cwd,
                };
                foreach (var a in new[] { "-p", "--model", model, "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
                                          "--tools", "", "--no-session-persistence", "--strict-mcp-config", "--system-prompt", system() })
                    psi.ArgumentList.Add(a);
                psi.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
                var p = Process.Start(psi);
                lock (gate)
                {
                    if (proc != null) { Task.Run(() => Kill(p, "duplicate")); return; }
                    proc = p; turnsSent = 0; turnsDone = 0; reply.Clear(); waiting.Clear();
                }
                State = "starting";
                new Thread(() => ReadOut(p)) { IsBackground = true, Name = "jarvis-claude-" + name }.Start();
                new Thread(() =>
                {
                    try { string l; while ((l = p.StandardError.ReadLine()) != null) errTail = (errTail + " " + l).Length > 400 ? l : errTail + " " + l; } catch { }
                }) { IsBackground = true }.Start();
                Log.Write($"claude {name}: started {model} ({exe})");
            }
            catch (Exception e)
            {
                Dead = true; State = "couldn't start: " + e.Message;
                Log.Write($"claude {name}: {State}");
            }
        }

        void ReadOut(Process p)
        {
            try
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] != '{') continue;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); } catch { continue; }
                    using (doc)
                    {
                        var d = doc.RootElement;
                        var type = d.Str("type");
                        if (type == "system") { if (State == "starting") State = "ready (" + (d.Str("model") ?? "?") + ")"; }
                        else if (type == "stream_event")
                        {
                            // token by token (--include-partial-messages): the caller can show a reply before the turn ends
                            var ev = d.Prop("event");
                            if (ev.Str("type") == "content_block_delta" && ev.Prop("delta").Str("type") == "text_delta")
                            {
                                Action<string> cb; string so;
                                lock (gate) { partial.Append(ev.Prop("delta").Str("text")); so = partial.ToString(); waitingPartial.TryGetValue(turnsDone + 1, out cb); }
                                try { cb?.Invoke(so); } catch { }
                            }
                        }
                        else if (type == "assistant")
                        {
                            var c = d.Prop("message").Prop("content");
                            if (c.ValueKind == JsonValueKind.Array)
                                foreach (var x in c.EnumerateArray()) if (x.Str("type") == "text") lock (gate) reply.Append(x.Str("text"));
                        }
                        else if (type == "result")
                        {
                            bool err = d.Prop("is_error").ValueKind == JsonValueKind.True;
                            string text;
                            TaskCompletionSource<string> t;
                            lock (gate)
                            {
                                text = reply.ToString(); reply.Clear();
                                if (string.IsNullOrWhiteSpace(text)) text = d.Str("result") ?? "";
                                turnsDone++;
                                partial.Clear();
                                waitingPartial.Remove(turnsDone);
                                waiting.Remove(turnsDone, out t);
                            }
                            if (err)
                            {
                                var why = (text.Length > 0 ? text : d.Str("subtype") ?? "error").Trim();
                                State = "error: " + why;
                                if (why.Contains("log", StringComparison.OrdinalIgnoreCase) || why.Contains("auth", StringComparison.OrdinalIgnoreCase) || why.Contains("credit", StringComparison.OrdinalIgnoreCase))
                                {
                                    Dead = true;
                                    Log.Write($"claude {name}: can't be used: {why}");
                                }
                                t?.TrySetResult(null);
                            }
                            else t?.TrySetResult(text);
                        }
                    }
                }
            }
            catch (Exception e) { Log.Write($"claude {name}: read: {e.Message}"); }
            lock (gate)
            {
                if (proc == p) { proc = null; if (!Dead) State = "exited" + (errTail.Length > 0 ? ": " + errTail.Trim() : ""); }
                foreach (var t in waiting.Values) t.TrySetResult(null);
                waiting.Clear();
            }
        }

        /// <summary>One turn: content = string or a list of content blocks. null when not usable / error / slower than timeoutMs.</summary>
        readonly StringBuilder partial = new StringBuilder();
        readonly Dictionary<int, Action<string>> waitingPartial = new Dictionary<int, Action<string>>();

        public async Task<string> Ask(object content, int timeoutMs, Action<string> onPartial = null)
        {
            Process p = null;
            for (int i = 0; i < 40; i++)                                    // just started: wait up to 2 s for the process
            {
                lock (gate) p = proc;
                if (p != null || Dead) break;
                await Task.Delay(50);
            }
            int turn;
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (p == null || Dead || proc != p) return null;
                turn = ++turnsSent;
                waiting[turn] = tcs;
                if (onPartial != null) waitingPartial[turn] = onPartial;
            }
            var json = J.S(new { type = "user", message = new { role = "user", content } });
            var t0 = Environment.TickCount64;
            try { await p.StandardInput.WriteLineAsync(json); await p.StandardInput.FlushAsync(); }
            catch (Exception e) { State = "write failed: " + e.Message; lock (gate) waiting.Remove(turn); return null; }
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (done != tcs.Task)
            {
                if (++slow >= 3) { Dead = true; State = $"too slow (3 times > {timeoutMs / 1000} s)"; Log.Write($"claude {name}: {State}"); }
                return null;
            }
            var text = tcs.Task.Result;
            if (text == null) return null;
            LastMs = Environment.TickCount64 - t0;
            slow = 0;
            return text;
        }
    }

    /// <summary>
    /// Meeting translate: 2 replies the owner could say next, after each final line. Claude Haiku on this laptop
    /// (ClaudeProc, with the owner's meeting notes), else the Jarvis server (POST /api/call/suggest, free models).
    /// </summary>
    sealed class ReplySuggester
    {
        readonly Settings settings;
        readonly Func<Task<string>> cookie;
        readonly HttpClient http;
        readonly Func<string> notes;
        readonly object gate = new object();
        readonly List<(string src, string dst)> context = new List<(string, string)>();
        int sent;
        bool busy, again;
        int session = -1;
        string from = "de", to = "en", notesSent = "";
        readonly ClaudeProc claude;

        public string Engine { get; private set; } = "";
        public long LastMs { get; private set; }
        /// <summary>replies (null = none), engine, session; on a worker thread.</summary>
        public event Action<List<(string say, string meaning)>, string, int> Got;
        public event Action<int> Thinking;

        public ReplySuggester(Settings settings, Func<Task<string>> cookie, HttpClient http, Func<string> notes)
        {
            this.settings = settings; this.cookie = cookie; this.http = http; this.notes = notes;
            claude = new ClaudeProc("claude-haiku-5-5", SystemPrompt, "suggest");
            Reply += (_, id, say, meaning, __, ___) => { lock (shownSets) { if (!shownSets.TryGetValue(id, out var l)) { shownSets[id] = l = new List<(string, string)>(); while (shownSets.Count > 50) shownSets.Remove(shownSets.Keys.Min()); } l.Add((say, meaning)); } };
        }

        bool WantClaude => settings.MeetSuggestAi is "auto" or "claude" or null or "";

        public void Start(int s, string from, string to)
        {
            Stop();
            lock (gate)
            {
                session = s; this.from = from; this.to = to;
                context.Clear(); sent = 0; busy = false; again = false; notesSent = "";
            }
            if (settings.MeetSuggest && WantClaude) claude.Start();
        }

        /// <summary>Suggestions turned on or languages changed during a meeting.</summary>
        public void Ensure(int s, string from, string to)
        {
            bool restart;
            lock (gate) restart = session != s || this.from != from || this.to != to;
            if (restart) Start(s, from, to);
            else if (WantClaude) claude.Start();
        }

        public void Stop()
        {
            lock (gate) session = -1;
            claude.Stop("meeting stopped");
        }

        string SystemPrompt()
        {
            string s = from == "auto" ? "the same language they speak" : MeetingTranslate.LangName(from);
            string d = MeetingTranslate.LangName(to);
            return $"You help the owner during a live online meeting. The other people speak {s}; the owner reads your suggestions and says one of them. " +
                   $"Each message gives the newest thing they said (with its {d} translation), sometimes with the owner's notes about the meeting " +
                   $"(who, topic, his goals) - use them. Suggest 2 short, natural, polite replies he could say next, in simple {s} " +
                   $"(easy to pronounce, max ~12 words), each with its {d} meaning. Make the two different (e.g. one answer or agreement, one question, " +
                   "or asking to repeat / slow down when it was unclear). Reply ONLY with JSON, no other text: " +
                   "{\"replies\":[{\"say\":\"...\",\"meaning\":\"...\"},{\"say\":\"...\",\"meaning\":\"...\"}]}";
        }

        public static List<(string, string)> Parse(string text)
        {
            var list = new List<(string, string)>();
            if (string.IsNullOrEmpty(text)) return list;
            int a = text.IndexOf('{'), b = text.LastIndexOf('}');
            if (a < 0 || b <= a) return list;
            try
            {
                using var doc = JsonDocument.Parse(text.Substring(a, b - a + 1));
                var r = doc.RootElement.Prop("replies");
                if (r.ValueKind == JsonValueKind.Array)
                    foreach (var x in r.EnumerateArray())
                    {
                        var say = x.Str("say");
                        if (!string.IsNullOrWhiteSpace(say)) list.Add((say.Trim(), (x.Str("meaning") ?? "").Trim()));
                    }
            }
            catch { }
            return list.Take(2).ToList();
        }

        static readonly System.Text.RegularExpressions.Regex ReplyRe = new System.Text.RegularExpressions.Regex(@"\{\s*""say""\s*:\s*""((?:[^""\\]|\\.)*)""\s*,\s*""meaning""\s*:\s*""((?:[^""\\]|\\.)*)""\s*\}");

        static string Unesc(string s) { try { return JsonSerializer.Deserialize<string>("\"" + s + "\""); } catch { return s; } }

        async Task<List<(string, string)>> AskClaude(List<(string src, string dst)> lines, Action<string, string, string> emit = null)
        {
            var sb = new StringBuilder();
            var n = notes() ?? "";
            if (n != notesSent) { sb.Append("Owner's notes about this meeting:\n").Append(n.Length > 3000 ? n[..3000] : n).Append("\n\n"); notesSent = n; }
            sb.Append(string.Join("\n", lines.Select(l => $"Them: {l.src}" + (l.dst.Length > 0 && l.dst != l.src ? $"  ({l.dst})" : ""))));
            int sentEarly = 0;
            Action<string> early = emit == null ? null : so =>
            {
                var ms = ReplyRe.Matches(so);
                while (sentEarly < Math.Min(2, ms.Count)) { emit("Claude", Unesc(ms[sentEarly].Groups[1].Value).Trim(), Unesc(ms[sentEarly].Groups[2].Value).Trim()); sentEarly++; }
            };
            var text = await claude.Ask(sb.ToString(), 6000, early);
            if (text == null) { notesSent = ""; return null; }
            var r = Parse(text);
            if (r.Count == 0) Log.Write("meeting suggest: claude reply not JSON (" + Math.Min(text.Length, 80) + " chars)");
            if (claude.Turns >= 150) { claude.Stop("150 turns"); claude.Start(); notesSent = ""; }
            return r.Count > 0 ? r : null;
        }

        /// <summary>The brain's streaming racer (POST /api/call/suggest stream:true, NDJSON): emit() for every reply the moment
        /// it's complete. Also understands an older server's single {"replies":[...]} answer.</summary>
        async Task<List<(string, string)>> AskServer(List<(string src, string dst)> ctx, Action<string, string, string> emit)
        {
            var tok = await cookie();
            if (string.IsNullOrEmpty(tok)) return null;
            var body = J.S(new { context = ctx.Select(x => new { src = x.src, dst = x.dst }).ToList(), from, to, notes = notes() ?? "", stream = true });
            using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/call/suggest") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
            using var cts = new CancellationTokenSource(12000);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) { Log.Write("meeting suggest: server HTTP " + (int)res.StatusCode); return null; }
            var list = new List<(string, string)>();
            using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            using var rd = new StreamReader(stream, Encoding.UTF8);
            string line;
            while ((line = await rd.ReadLineAsync(cts.Token)) != null)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                using var doc = JsonDocument.Parse(line);
                var d = doc.RootElement;
                var one = d.Prop("reply");
                if (one.ValueKind == JsonValueKind.Object)
                {
                    var say = one.Str("say");
                    if (!string.IsNullOrWhiteSpace(say)) { list.Add((say.Trim(), (one.Str("meaning") ?? "").Trim())); LastModel = d.Str("model") ?? LastModel; emit("FreeLLM", say.Trim(), (one.Str("meaning") ?? "").Trim()); }
                }
                var arr = d.Prop("replies");
                if (arr.ValueKind == JsonValueKind.Array)
                    foreach (var x in arr.EnumerateArray()) { var say = x.Str("say"); if (!string.IsNullOrWhiteSpace(say)) { list.Add((say.Trim(), (x.Str("meaning") ?? "").Trim())); emit("FreeLLM", say.Trim(), (x.Str("meaning") ?? "").Trim()); } }
                if (d.Prop("done").ValueKind == JsonValueKind.True) break;
            }
            return list.Count > 0 ? list : null;
        }

        public string LastModel { get; private set; } = "";
        int setId;
        /// <summary>session, suggestion id, the line they said (UI: a new set in the suggestions box).</summary>
        public event Action<int, int, string> Begin;
        /// <summary>session, id, say, meaning, engine, ms since the line came in (streamed, one reply at a time).</summary>
        public event Action<int, int, string, string, string, long> Reply;
        /// <summary>session, id, engine, ms.</summary>
        public event Action<int, int, string, long> End;

        /// <summary>A new final caption line (what they said + translation): new suggestions, newest line wins.</summary>
        public void Add(string src, string dst, int s)
        {
            lock (gate)
            {
                if (s != session) return;
                context.Add((src, dst));
                while (context.Count > 12) { context.RemoveAt(0); sent = Math.Max(0, sent - 1); }
                if (busy) { again = true; return; }
                busy = true;
            }
            _ = Task.Run(() => Loop(s));
        }

        async Task Loop(int s)
        {
            while (true)
            {
                List<(string, string)> newLines, all;
                lock (gate)
                {
                    if (s != session) { busy = false; return; }
                    again = false;
                    newLines = context.Skip(Math.Min(sent, context.Count)).ToList();
                    all = context.Skip(Math.Max(0, context.Count - 8)).ToList();
                    sent = context.Count;
                }
                int id = Interlocked.Increment(ref setId);
                var last = all.LastOrDefault();
                Begin?.Invoke(s, id, last.Item2 ?? last.Item1 ?? "");
                Thinking?.Invoke(s);
                var t0 = Environment.TickCount64;
                // the first engine with a reply wins; its replies are shown one by one as they come
                string winner = null; int shown = 0;
                var said = new HashSet<string>();
                var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void emit(string engine, string say, string meaning)
                {
                    lock (first)
                    {
                        winner ??= engine;
                        if (winner != engine || shown >= 2 || !said.Add(say)) return;      // early (streamed) + final copies: once
                        shown++;
                    }
                    first.TrySetResult(true);
                    try { Reply?.Invoke(s, id, say, meaning, engine, Environment.TickCount64 - t0); } catch (Exception e) { Log.Write("meeting suggest show: " + e.Message); }
                }
                List<(string, string)> r = null; string eng = "";
                try
                {
                    if (settings.MeetSuggestAi == "claude")
                    {
                        if (newLines.Count > 0) { r = await AskClaude(newLines, emit); if (r != null) { eng = "Claude"; foreach (var x in r) emit("Claude", x.Item1, x.Item2); } }
                    }
                    else
                    {
                        // owner 2026-11-21: mostly the free models (streamed through the Jarvis server); Claude on this laptop joins only
                        // when no free model has answered within MeetClaudeDelay (1.5 s)
                        var srv = Safe(() => AskServer(all, emit));
                        var tasks = new List<Task<List<(string, string)>>> { srv };
                        bool claudeOk = WantClaude && settings.MeetSuggestAi != "server" && !claude.Dead;
                        await Task.WhenAny(first.Task, srv, Task.Delay(Math.Max(0, settings.MeetClaudeDelay)));
                        if (!first.Task.IsCompleted && claudeOk)
                            tasks.Add(Safe(async () => { var c = await AskClaude(all, emit); if (c != null) foreach (var x in c) emit("Claude", x.Item1, x.Item2); return c; }));
                        while (tasks.Count > 0)
                        {
                            var t = await Task.WhenAny(tasks);
                            tasks.Remove(t);
                            lock (first) if (winner != null && shown >= 2) break;
                        }
                        lock (first) eng = winner ?? "";
                        r = eng == "" ? null : new List<(string, string)>();
                    }
                }
                catch (Exception e) { Log.Write("meeting suggest: " + e.Message); }
                LastMs = Environment.TickCount64 - t0;
                if (!string.IsNullOrEmpty(eng)) Engine = eng;
                try { End?.Invoke(s, id, eng, LastMs); } catch { }
                Got?.Invoke(r == null ? null : CollectShown(id), eng, s);
                lock (gate)
                {
                    if (!again || s != session) { busy = false; return; }
                }
            }
        }

        // the replies of a set as shown (for the chat panel's history)
        readonly Dictionary<int, List<(string say, string meaning)>> shownSets = new Dictionary<int, List<(string, string)>>();
        List<(string say, string meaning)> CollectShown(int id) { lock (shownSets) return shownSets.TryGetValue(id, out var l) ? l : null; }

        static bool Good(List<(string, string)> r) => r != null && r.Count > 0;

        static async Task<List<(string, string)>> Safe(Func<Task<List<(string, string)>>> f)
        {
            try { return await f(); } catch (Exception e) { Log.Write("meeting suggest: " + e.Message); return null; }
        }

        public bool Busy { get { lock (gate) return busy; } }

        public object Info() => new { engine = Engine, model = LastModel, claude = claude.State, claudePath = claude.Path, claudeMs = claude.LastMs, lastMs = LastMs, mode = settings.MeetSuggestAi, claudeDelay = settings.MeetClaudeDelay };
    }

    /// <summary>
    /// The chat panel's AI: the owner's own questions and "Read screen". Claude Sonnet on this laptop (own process, sees the
    /// notes, the new caption lines since the last question and screenshots), else the Jarvis server (POST /api/meeting/chat,
    /// text only).
    /// </summary>
    sealed class MeetingAssistant
    {
        readonly Settings settings;
        readonly Func<Task<string>> cookie;
        readonly HttpClient http;
        readonly ClaudeProc claude;
        readonly List<(string q, string a)> history = new List<(string, string)>();
        string notesSent = "";
        int captionsSent;
        public string Engine { get; private set; } = "";

        public MeetingAssistant(Settings settings, Func<Task<string>> cookie, HttpClient http)
        {
            this.settings = settings; this.cookie = cookie; this.http = http;
            claude = new ClaudeProc("claude-sonnet-5-5", () =>
                "You are the owner's private assistant in a chat panel next to his live online meeting (Teams / Zoom / Google Meet). " +
                "Messages can contain his notes about the meeting (who, topic, his goals), new lines of a live transcript of what the OTHER " +
                "people said (translated; speech recognition, so expect small mistakes), screenshots of his screen (slides, shared documents, " +
                "the meeting chat) and his question. Answer briefly and practically in markdown. When he asks what to say, give the exact words " +
                "in the other people's language plus the meaning. When given only a screenshot, say briefly what on it matters for the meeting " +
                "and what he may need to answer.", "chat");
        }

        public object Info() => new { engine = Engine, claude = claude.State, claudeMs = claude.LastMs };

        /// <summary>Meeting started or the panel was opened: get Claude ready so the first question is quick.</summary>
        public void Warm() { if (settings.MeetSuggestAi != "server") claude.Start(); }   // ready for screenshots / slow free models

        public void Reset() { history.Clear(); notesSent = ""; captionsSent = 0; claude.Stop("new meeting"); }

        public void Stop() => claude.Stop("meeting stopped");

        /// <summary>question (may be empty with images), notes, all caption lines so far ("their words (translation)"), images (JPEG/PNG bytes + type).</summary>
        public async Task<(string answer, string engine)> Ask(string question, string notes, List<string> captions, List<(byte[] data, string type)> images)
        {
            notes ??= "";
            if (string.IsNullOrWhiteSpace(question))
                question = images.Count > 0 ? "This is my screen right now. What on it matters for the meeting, and is there anything I should answer or do?" : "?";
            bool claudeOk = settings.MeetSuggestAi != "server" && !claude.Dead;

            async Task<string> viaClaude()
            {
                try
                {
                    claude.Start();
                    var sb = new StringBuilder();
                    if (notes != notesSent) { sb.Append("My notes about this meeting:\n").Append(notes).Append("\n\n"); }
                    var newCaps = captions.Skip(Math.Min(captionsSent, captions.Count)).ToList();
                    if (newCaps.Count > 0) sb.Append("Transcript (new lines):\n").Append(string.Join("\n", newCaps.TakeLast(120))).Append("\n\n");
                    sb.Append("My question: ").Append(question);
                    var blocks = new List<object>();
                    foreach (var (data, type) in images)
                        blocks.Add(new { type = "image", source = new { type = "base64", media_type = type, data = Convert.ToBase64String(data) } });
                    blocks.Add(new { type = "text", text = sb.ToString() });
                    var a = await claude.Ask(blocks, images.Count > 0 ? 60000 : 45000);
                    if (string.IsNullOrWhiteSpace(a)) return null;
                    notesSent = notes; captionsSent = captions.Count;
                    return a.Trim();
                }
                catch (Exception e) { Log.Write("meeting chat claude: " + e.Message); return null; }
            }

            async Task<string> viaServer()    // the Jarvis server = the free models (FreeLLM), text only
            {
                try
                {
                    var tok = await cookie();
                    var body = J.S(new { question, notes, captions = captions.TakeLast(60).ToList(), history = history.TakeLast(6).Select(h => new[] { h.q, h.a }).ToList() });
                    using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/meeting/chat") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                    using var cts = new CancellationTokenSource(45000);
                    using var res = await http.SendAsync(req, cts.Token);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
                    var a = doc.RootElement.Str("answer") ?? "";
                    return a.Length > 0 ? a.Trim() : null;
                }
                catch (Exception e) { Log.Write("meeting chat server: " + e.Message); return null; }
            }

            (string, string) done(string a, string engine)
            {
                history.Add((question, a));
                Engine = engine;
                return (a, engine);
            }

            if (settings.MeetSuggestAi == "claude")
            {
                var a = await viaClaude();
                return a != null ? done(a, "Claude") : ("Claude on this laptop isn't available right now (" + claude.State + ").", "");
            }
            if (images.Count > 0)
            {
                // screenshots / pictures: only Claude can see them; the free models get the text if Claude can't answer
                if (claudeOk) { var a = await viaClaude(); if (a != null) return done(a, "Claude"); }
                var t = await viaServer();
                if (t != null) return done(t + "\n\n_(The picture can only be read by Claude on this laptop — " + claude.State + ".)_", "FreeLLM");
            }
            else
            {
                // owner 2026-11-21: mostly the free models; Claude joins only when they haven't answered within 4 s
                var srv = viaServer();
                if (await Task.WhenAny(srv, Task.Delay(4000)) == srv && srv.Result != null) return done(srv.Result, "FreeLLM");
                if (claudeOk)
                {
                    var cl = viaClaude();
                    var pending = new List<Task<string>> { srv, cl };
                    while (pending.Count > 0)
                    {
                        var t = await Task.WhenAny(pending);
                        pending.Remove(t);
                        if (t.Result != null) return done(t.Result, t == srv ? "FreeLLM" : "Claude");
                    }
                }
                else if (await srv is string a2) return done(a2, "FreeLLM");
            }
            return ("Sorry — no AI answered (Claude on this laptop: " + claude.State + "; the Jarvis server didn't answer either).", "");
        }
    }
}
