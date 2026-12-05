using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Jarvis
{
    /// <summary>
    /// NATIVE.md section 2: one Server-Sent Events link to the brain, so the brain can run actions on this laptop while the
    /// user talks to another device. Uses the WebView2 login cookie; reconnects 3 s after a drop.
    /// </summary>
    sealed class Link
    {
        readonly Func<Task<string>> cookie;                         // jarvis_session value, read on the UI thread
        readonly Func<string, JsonElement, Task<object>> run;       // the bridge's action runner, on the UI thread
        readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseCookies = false, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1) }) { Timeout = Timeout.InfiniteTimeSpan };
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        public string State { get; private set; } = "starting";
        public event Action StateChanged;

        public Link(Func<Task<string>> cookie, Func<string, JsonElement, Task<object>> run)
        {
            this.cookie = cookie; this.run = run;
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"JarvisApp/windows/{Const.Version}");   // ParseAdd rejected this format and crashed the app at start
        }

        public void Start() => _ = Task.Run(Loop);
        public void Stop() { try { stop.Cancel(); } catch { } }

        void SetState(string s) { if (s == State) return; State = s; try { StateChanged?.Invoke(); } catch { } }

        static string Caps => string.Join(",", Const.Caps.Where(c => c != "info" && !c.StartsWith("listen.")));

        async Task Loop()
        {
            while (!stop.IsCancellationRequested)
            {
                int wait = 3000;
                try
                {
                    var tok = await cookie();
                    if (string.IsNullOrEmpty(tok)) { SetState("not signed in"); wait = 10000; }
                    else wait = await Connect(tok);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception e) { Log.Write("link: " + e.Message); SetState("offline"); }
                try { await Task.Delay(wait, stop.Token); } catch { return; }
            }
        }

        /// <summary>One connection; returns how long to wait before the next one.</summary>
        async Task<int> Connect(string tok)
        {
            var url = $"{Const.Site}/api/device/events?id={Uri.EscapeDataString(Device.Id)}&kind=laptop&name={Uri.EscapeDataString(Device.Name)}&caps={Uri.EscapeDataString(Caps)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("Cookie", $"{Const.Cookie}={tok}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            if (!res.IsSuccessStatusCode)
            {
                var code = (int)res.StatusCode;
                SetState(code == 401 || code == 403 ? "not signed in" : $"server said {code}");
                return code >= 400 && code < 500 ? 30000 : 5000;
            }
            SetState("connected");
            Log.Write("link connected");
            using var stream = await res.Content.ReadAsStreamAsync(idle.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string ev = null;
            var data = new StringBuilder();
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60));          // the server pings every 20 s
                string line;
                try { line = await reader.ReadLineAsync(idle.Token); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { Log.Write("link idle, reconnecting"); break; }
                if (line == null) break;
                if (line.Length == 0)
                {
                    if (data.Length > 0 && (ev == null || ev == "action")) Handle(data.ToString());
                    ev = null; data.Clear();
                    continue;
                }
                if (line.StartsWith(":")) continue;
                int colon = line.IndexOf(':');
                string field = colon < 0 ? line : line.Substring(0, colon);
                string value = colon < 0 ? "" : line.Substring(colon + 1).TrimStart(' ');
                if (field == "event") ev = value;
                else if (field == "data") { if (data.Length > 0) data.Append('\n'); data.Append(value); }
            }
            SetState("offline");
            return 3000;
        }

        void Handle(string json)
        {
            _ = Task.Run(async () =>
            {
                string rid = null;
                object result;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    rid = root.Str("rid");
                    var action = root.Str("action");
                    Log.Write($"link action {action}");
                    if (action == null || action == "info" || action.StartsWith("listen.")) throw new ActionError("unsupported over the background link: " + action);
                    var args = root.Prop("args").Clone();
                    var data = await run(action, args);
                    result = new { rid, ok = true, data };
                }
                catch (ActionError e) { result = new { rid, ok = false, error = e.Message }; }
                catch (Exception e) { Log.Write("link action: " + e); result = new { rid, ok = false, error = e.Message }; }
                if (rid == null) return;
                try
                {
                    var tok = await cookie();
                    using var req = new HttpRequestMessage(HttpMethod.Post, Const.Site + "/api/device/result")
                    {
                        Content = new StringContent(J.S(result), Encoding.UTF8, "application/json"),
                    };
                    if (!string.IsNullOrEmpty(tok)) req.Headers.Add("Cookie", $"{Const.Cookie}={tok}");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var res = await http.SendAsync(req, cts.Token);
                    if (!res.IsSuccessStatusCode) Log.Write("link result: " + (int)res.StatusCode);
                }
                catch (Exception e) { Log.Write("link result: " + e.Message); }
            });
        }
    }
}
