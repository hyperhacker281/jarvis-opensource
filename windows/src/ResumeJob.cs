using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jarvis
{
    /// <summary>
    ///   "Make resume for this job" (Ctrl+Alt+R by default, or the tray menu): reads the window you are looking at (browser
    ///   address + page text via UI Automation, your selected text, a picture of the window), sends it to the brain
    ///   (POST /api/resume/job), follows the job (GET /api/resume/job/&lt;id&gt;) with a notification that updates in place,
    ///   saves the PDFs to Downloads\Jarvis and ends with a notification: click = the resume in the resume app,
    ///   buttons = the PDFs. dry = test run (brain finds the job description only; no resume is made).
    /// </summary>
    sealed class ResumeJob
    {
        readonly Func<Task<string>> cookie;
        readonly DeviceActions device;
        readonly HttpClient http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };
        int running;

        public ResumeJob(Func<Task<string>> cookie, DeviceActions device) { this.cookie = cookie; this.device = device; }

        /// <summary>Call on the UI thread (reads the foreground window right away, before anything else gets focus).</summary>
        public async void Start(bool dry = false)
        {
            if (Interlocked.Exchange(ref running, 1) == 1) { device.Rich("Jarvis", "Still sending the last job, one moment.", null, true, null, null); return; }
            string tag = "r" + DateTime.Now.ToString("HHmmss");
            try
            {
                var page = await Task.Run(ScreenRead.Read);
                var body = JsonSerializer.SerializeToNode(page).AsObject();
                // the brain's field names: image = the window picture; selected text wins when there is enough of it
                if (body["screenshot"] is { } shot) { body.Remove("screenshot"); if (shot.GetValue<string>().Length > 100) body["image"] = shot.GetValue<string>(); }
                body["device"] = "laptop";
                if (dry) body["dry"] = true;
                var tok = await cookie();
                if (string.IsNullOrEmpty(tok)) { device.Rich("Jarvis: sign in first", "Open Jarvis and log in once, then try again.", tag, true, null, null); return; }
                string sel = body["selected"]?.GetValue<string>() ?? "", url = body["url"]?.GetValue<string>() ?? "", app = body["app"]?.GetValue<string>() ?? "";
                device.Rich("Making your resume…", sel.Length > 300 ? "Using the text you selected" : url.Length > 0 ? "Reading " + Short(url) : "Reading " + app, tag, true, null, null);
                Log.Write($"resume job: from {app} url={(url.Length > 0)} selected={sel.Length} dry={dry}");
                var j = await Call(HttpMethod.Post, "/api/resume/job", tok, body.ToJsonString());
                Interlocked.Exchange(ref running, 0);
                await Follow(j, tok, tag);
            }
            catch (Exception e)
            {
                Log.Write("resume job: " + e.Message);
                device.Rich("Jarvis: resume failed", e is ActionError ? e.Message : "Couldn't reach Jarvis (" + e.Message + ")", tag, true, null, null);
            }
            finally { Interlocked.Exchange(ref running, 0); }
        }

        static string Short(string url) { try { return new Uri(url.StartsWith("http") ? url : "https://" + url).Host; } catch { return url; } }

        async Task Follow(JsonElement j, string tok, string tag)
        {
            var id = j.Str("id");
            string last = "";
            var t0 = DateTime.UtcNow;
            while (j.Str("state") == "working" && DateTime.UtcNow - t0 < TimeSpan.FromMinutes(10))
            {
                var step = j.Str("step") ?? "";
                if (step != last) { last = step; device.Rich(string.IsNullOrEmpty(j.Str("title")) ? "Making your resume…" : j.Str("title"), step, tag, false, null, null); }
                await Task.Delay(4000);
                try { j = await Call(HttpMethod.Get, "/api/resume/job/" + id, tok, null); } catch (HttpRequestException) { }
            }
            var state = j.Str("state");
            Log.Write($"resume job {id}: {state} {j.Str("title")} {j.Str("error")}");
            if (state == "queued")
            {
                device.Rich("Jarvis: résumé queued", "Check the Resume Matcher dashboard for the result.", tag, true, j.Str("link"), null);
                return;
            }
            if (state == "failed") { device.Rich("Jarvis: resume failed", j.Str("error") ?? "Something went wrong.", tag, true, null, null); return; }
            if (state != "done") { device.Rich("Jarvis: still working", "The resume is taking long; Jarvis will tell you when it's ready.", tag, true, null, null); return; }
            if (j.Bool("dry"))
            {
                var desc = j.Str("description") ?? "";
                Log.Write($"resume job {id} (test run): via {(j.Prop("how").ValueKind == JsonValueKind.Array ? string.Join("+", j.Prop("how").EnumerateArray().Select(x => x.GetString())) : "?")}, {desc.Length} chars");
                device.Rich("Jarvis: test run OK", $"Found the job description for {j.Str("title")} ({desc.Length} characters). No resume was made.", tag, true, null, null);
                return;
            }
            var title = j.Str("title") ?? "the job";
            var buttons = new List<(string, string)>();
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Jarvis");
            foreach (var (label, key, stem) in new[] { ("Resume PDF", "pdf", "Resume"), ("Cover letter PDF", "cover_pdf", "Cover_letter") })
            {
                var path = j.Str(key);
                if (string.IsNullOrEmpty(path)) continue;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, Const.Site + path);
                    req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
                    using var res = await http.SendAsync(req);
                    if (!res.IsSuccessStatusCode) continue;
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, $"{stem}_{Safe(title)}.pdf");
                    await File.WriteAllBytesAsync(file, await res.Content.ReadAsByteArrayAsync());
                    buttons.Add((label, new Uri(file).AbsoluteUri));
                    Last.Add(file);
                }
                catch (Exception e) { Log.Write("resume job: pdf " + e.Message); }
            }
            LastLink = j.Str("link");
            device.Rich("Jarvis: resume ready", $"Resume{(j.Str("cover_pdf") != null ? " and cover letter" : "")} for {title}." +
                (buttons.Count > 0 ? " PDFs saved in Downloads\\Jarvis." : ""), tag, true, LastLink, buttons);
        }

        /// <summary>The last finished job (tray menu: open it again).</summary>
        public static string LastLink;
        public static readonly List<string> Last = new List<string>();

        static string Safe(string s)
        {
            var t = string.Concat(s.Select(c => char.IsLetterOrDigit(c) ? c : '_')).Trim('_');
            return t.Length > 60 ? t.Substring(0, 60) : t;
        }

        async Task<JsonElement> Call(HttpMethod m, string path, string tok, string json)
        {
            using var req = new HttpRequestMessage(m, Const.Site + path);
            req.Headers.TryAddWithoutValidation("Cookie", $"{Const.Cookie}={tok}");
            if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            if ((int)res.StatusCode == 401) throw new ActionError("Not signed in: open Jarvis and log in once.");
            if (!res.IsSuccessStatusCode)
            {
                string detail = null;
                try { detail = JsonDocument.Parse(text).RootElement.Str("detail"); } catch { }
                throw new ActionError(detail ?? $"Jarvis answered {(int)res.StatusCode}");
            }
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }
}
