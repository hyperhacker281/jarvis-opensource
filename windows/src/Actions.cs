using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Windows.UI.Notifications;
using WinXml = Windows.Data.Xml.Dom.XmlDocument;

namespace Jarvis
{
    /// <summary>The device actions of NATIVE.md (everything except info and listen.*). Runs on the UI thread.</summary>
    sealed class DeviceActions
    {
        readonly Action<string, string> balloon;
        readonly List<Due> pending = new List<Due>();
        readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer { Interval = 1000 };

        sealed class Due { public DateTime At; public string Title, Body; public int[] Days; public int Hour, Minute; }

        public DeviceActions(Action<string, string> balloon)
        {
            this.balloon = balloon;
            // polled against the wall clock, so timers and alarms still fire right after sleep
            clock.Tick += (_, __) => Tick();
            clock.Start();
        }

        public async Task<object> Run(string action, JsonElement a)
        {
            switch (action)
            {
                case "timer.set":
                {
                    var secs = a.Num("seconds") ?? throw new ActionError("seconds missing");
                    if (secs <= 0) throw new ActionError("seconds must be positive");
                    var label = a.Str("label");
                    pending.Add(new Due { At = DateTime.Now.AddSeconds(secs), Title = "Timer done", Body = string.IsNullOrWhiteSpace(label) ? Span(secs) + " timer" : label });
                    return null;
                }
                case "alarm.set":
                {
                    int h = (int)(a.Num("hour") ?? throw new ActionError("hour missing")), m = (int)(a.Num("minute") ?? 0);
                    if (h < 0 || h > 23 || m < 0 || m > 59) throw new ActionError("bad time");
                    var days = a.Prop("days").ValueKind == JsonValueKind.Array
                        ? a.Prop("days").EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Number).Select(d => d.GetInt32()).Where(d => d >= 1 && d <= 7).Distinct().ToArray()
                        : null;
                    var label = a.Str("label");
                    var due = new Due { Hour = h, Minute = m, Days = days?.Length > 0 ? days : null, Title = "Alarm", Body = string.IsNullOrWhiteSpace(label) ? $"{h:00}:{m:00}" : label };
                    due.At = Next(due, DateTime.Now);
                    pending.Add(due);
                    return null;
                }
                case "app.open":
                {
                    var name = a.Str("name");
                    if (string.IsNullOrWhiteSpace(name)) throw new ActionError("name missing");
                    return new { opened = await Apps.Open(name) };
                }
                case "url.open":
                {
                    var url = a.Str("url");
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !(u.Scheme == "https" || u.Scheme == "http" || u.Scheme == "mailto"))
                        throw new ActionError("only http, https and mailto links");
                    Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
                    return null;
                }
                case "volume.set":
                    Audio.Set((int)Math.Round(a.Num("level") ?? throw new ActionError("level missing")));
                    return null;
                case "volume.change":
                    return new { level = Audio.Change((int)Math.Round(a.Num("delta") ?? throw new ActionError("delta missing"))) };
                case "media":
                {
                    byte vk = (a.Str("key") ?? "").ToLowerInvariant() switch
                    {
                        "play" or "pause" or "playpause" or "toggle" => 0xB3,   // VK_MEDIA_PLAY_PAUSE
                        "next" => 0xB0,
                        "prev" or "previous" => 0xB1,
                        "stop" => 0xB2,
                        "mute" => 0xAD,
                        _ => throw new ActionError("key must be play, pause, next or prev"),
                    };
                    keybd_event(vk, 0, 1, UIntPtr.Zero);       // KEYEVENTF_EXTENDEDKEY
                    keybd_event(vk, 0, 3, UIntPtr.Zero);       // + KEYEVENTF_KEYUP
                    return null;
                }
                case "battery":
                {
                    var p = SystemInformation.PowerStatus;
                    bool none = p.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery) || p.BatteryLifePercent > 1f;
                    return new
                    {
                        level = none ? (int?)null : (int)Math.Round(p.BatteryLifePercent * 100),
                        charging = !none && (p.BatteryChargeStatus.HasFlag(BatteryChargeStatus.Charging) || (p.PowerLineStatus == PowerLineStatus.Online && p.BatteryLifePercent < 1f)),
                    };
                }
                case "lock":
                    if (!LockWorkStation()) throw new ActionError("lock failed");
                    return null;
                case "settings.set":
                    return await Apps.SetSetting(a.Str("name"), a.Str("value"));
                case "notify":
                {
                    // url (optional): clicking the notification opens it (e.g. the tailored resume)
                    var url = a.Str("url");
                    if (!string.IsNullOrEmpty(url) && (url.StartsWith("https://") || url.StartsWith("http://")))
                        Rich(a.Str("title") ?? "Jarvis", a.Str("body") ?? "", null, true, url, null);
                    else Toast(a.Str("title") ?? "Jarvis", a.Str("body") ?? "", alarm: false);
                    return null;
                }
                default:
                    throw new ActionError("unsupported on windows: " + action);
            }
        }

        // ------------------------------------------------------------------ timers and alarms
        void Tick()
        {
            var now = DateTime.Now;
            foreach (var d in pending.Where(d => d.At <= now).ToList())
            {
                // missed by more than an hour (the PC was off/asleep): drop one-shots silently
                if (now - d.At < TimeSpan.FromHours(1)) Toast(d.Title, d.Body, alarm: true);
                if (d.Days != null) d.At = Next(d, now.AddMinutes(1)); else pending.Remove(d);
            }
        }

        /// <summary>Next time at hour:minute, on one of the days (1 = Sunday … 7 = Saturday, as Android's AlarmClock), after from.</summary>
        static DateTime Next(Due d, DateTime from)
        {
            for (int i = 0; i < 8; i++)
            {
                var t = from.Date.AddDays(i).AddHours(d.Hour).AddMinutes(d.Minute);
                if (t <= from) continue;
                if (d.Days == null || d.Days.Contains((int)t.DayOfWeek + 1)) return t;
            }
            return from.Date.AddDays(1).AddHours(d.Hour).AddMinutes(d.Minute);
        }

        static string Span(double s) => s >= 3600 ? $"{s / 3600:0.#} hour" : s >= 60 ? $"{Math.Round(s / 60)} minute" : $"{Math.Round(s)} second";

        // ------------------------------------------------------------------ toasts
        static bool registered;

        /// <summary>A Windows toast under the "Jarvis" app id (registered in HKCU, no package needed); a tray balloon if toasts fail.</summary>
        public void Toast(string title, string body, bool alarm)
        {
            try
            {
                Register();
                var x = new StringBuilder();
                x.Append(alarm ? "<toast scenario=\"alarm\">" : "<toast>");
                x.Append("<visual><binding template=\"ToastGeneric\">");
                x.Append($"<text>{SecurityElement.Escape(title)}</text>");
                if (!string.IsNullOrEmpty(body)) x.Append($"<text>{SecurityElement.Escape(body)}</text>");
                x.Append("</binding></visual>");
                if (alarm)
                {
                    x.Append("<actions><action activationType=\"system\" arguments=\"dismiss\" content=\"\"/></actions>");
                    x.Append("<audio src=\"ms-winsoundevent:Notification.Looping.Alarm\" loop=\"true\"/>");
                }
                x.Append("</toast>");
                var doc = new WinXml();
                doc.LoadXml(x.ToString());
                var notifier = ToastNotificationManager.CreateToastNotifier(Program.Aumid);
                if (notifier.Setting != NotificationSetting.Enabled) throw new Exception("toasts disabled: " + notifier.Setting);
                notifier.Show(new ToastNotification(doc));
            }
            catch (Exception e)
            {
                Log.Write("toast: " + e.Message);
                balloon(title, body);
                if (alarm) System.Media.SystemSounds.Exclamation.Play();
            }
        }

        /// <summary>Where a click on the tray balloon goes when toasts don't work (null = open Jarvis).</summary>
        public static string BalloonUrl;

        /// <summary>A toast that can be updated in place (same tag), opens `launch` (a link) when clicked and has buttons that open
        ///   links or files (protocol activation: no COM activator needed for an unpackaged app). popup=false: quietly updates
        ///   the notification in the Action Center.</summary>
        public void Rich(string title, string body, string tag, bool popup, string launch, IList<(string label, string uri)> buttons)
        {
            try
            {
                Register();
                var x = new StringBuilder();
                x.Append(string.IsNullOrEmpty(launch) ? "<toast>" : $"<toast activationType=\"protocol\" launch=\"{SecurityElement.Escape(launch)}\">");
                x.Append("<visual><binding template=\"ToastGeneric\">");
                x.Append($"<text>{SecurityElement.Escape(title)}</text>");
                if (!string.IsNullOrEmpty(body)) x.Append($"<text>{SecurityElement.Escape(body)}</text>");
                x.Append("</binding></visual>");
                if (buttons != null && buttons.Count > 0)
                {
                    x.Append("<actions>");
                    foreach (var (label, uri) in buttons.Take(5))
                        x.Append($"<action content=\"{SecurityElement.Escape(label)}\" activationType=\"protocol\" arguments=\"{SecurityElement.Escape(uri)}\"/>");
                    x.Append("</actions>");
                }
                if (!popup) x.Append("<audio silent=\"true\"/>");
                x.Append("</toast>");
                var doc = new WinXml();
                doc.LoadXml(x.ToString());
                var notifier = ToastNotificationManager.CreateToastNotifier(Program.Aumid);
                if (notifier.Setting != NotificationSetting.Enabled) throw new Exception("toasts disabled: " + notifier.Setting);
                var t = new ToastNotification(doc) { SuppressPopup = !popup };
                if (!string.IsNullOrEmpty(tag)) { t.Tag = tag; t.Group = "jarvis"; }
                notifier.Show(t);
            }
            catch (Exception e)
            {
                Log.Write("toast: " + e.Message);
                if (popup) { BalloonUrl = launch; balloon(title, body); }
            }
        }

        static void Register()
        {
            if (registered) return;
            var png = Path.Combine(Paths.Dir, "jarvis.png");
            try
            {
                if (!File.Exists(png))
                    using (var ic = TrayApp.AppIcon(new Size(256, 256))) using (var b = ic.ToBitmap()) b.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            }
            catch { }
            using var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + Program.Aumid);
            k.SetValue("DisplayName", "Jarvis");
            if (File.Exists(png)) k.SetValue("IconUri", png);
            k.SetValue("IconBackgroundColor", "FF04070D");
            registered = true;
        }

        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] static extern bool LockWorkStation();
    }

    /// <summary>app.open: fuzzy match over Start-menu shortcuts (all users + this user) and shell:AppsFolder.</summary>
    static class Apps
    {
        sealed class App { public string Name, Lnk, AppsId; }
        static List<App> cache;
        static DateTime cachedAt;

        // ---------- laptop settings by voice (same names as the phone's settings.set) ----------
        public static async Task<object> SetSetting(string name, string value)
        {
            bool on = value == "on";
            switch (name)
            {
                case "wifi": await SetRadio(Windows.Devices.Radios.RadioKind.WiFi, on); break;
                case "bluetooth": await SetRadio(Windows.Devices.Radios.RadioKind.Bluetooth, on); break;
                case "airplane":
                    // airplane mode = every radio off (Windows keeps its own airplane switch out of reach of apps)
                    foreach (var r in await Windows.Devices.Radios.Radio.GetRadiosAsync())
                        await r.SetStateAsync(on ? Windows.Devices.Radios.RadioState.Off : Windows.Devices.Radios.RadioState.On);
                    break;
                case "brightness":
                    if (!int.TryParse(value, out var pct)) throw new ActionError("brightness needs a number");
                    pct = Math.Clamp(pct, 1, 100);
                    RunHidden("powershell", $"-NoProfile -Command \"(Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightnessMethods | Select-Object -First 1) | Invoke-CimMethod -MethodName WmiSetBrightness -Arguments @{{Timeout=1;Brightness={pct}}}\"");
                    break;
                case "autobrightness":
                    RunHidden("powercfg", $"/setacvalueindex SCHEME_CURRENT SUB_VIDEO ADAPTBRIGHT {(on ? 1 : 0)}");
                    RunHidden("powercfg", $"/setdcvalueindex SCHEME_CURRENT SUB_VIDEO ADAPTBRIGHT {(on ? 1 : 0)}");
                    RunHidden("powercfg", "/setactive SCHEME_CURRENT");
                    break;
                case "batterysaver":
                    // Energy saver turns on below this battery level: 100 = on now (on battery), 20 = Windows' default
                    RunHidden("powercfg", $"/setdcvalueindex SCHEME_CURRENT SUB_ENERGYSAVER ESBATTTHRESHOLD {(on ? 100 : 20)}");
                    RunHidden("powercfg", "/setactive SCHEME_CURRENT");
                    break;
                default:
                    throw new ActionError($"{name} can't be changed on the laptop");
            }
            return new { name, value };
        }

        static async Task SetRadio(Windows.Devices.Radios.RadioKind kind, bool on)
        {
            var access = await Windows.Devices.Radios.Radio.RequestAccessAsync();
            if (access != Windows.Devices.Radios.RadioAccessStatus.Allowed) throw new ActionError("Windows didn't allow changing radios");
            var radios = (await Windows.Devices.Radios.Radio.GetRadiosAsync()).Where(r => r.Kind == kind).ToList();
            if (radios.Count == 0) throw new ActionError($"no {kind} radio on this laptop");
            foreach (var r in radios) await r.SetStateAsync(on ? Windows.Devices.Radios.RadioState.On : Windows.Devices.Radios.RadioState.Off);
        }

        static void RunHidden(string exe, string args)
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit(15000);
        }

        public static async Task<string> Open(string query)
        {
            var apps = await List();
            var best = apps.Select(x => (x, s: Score(query, x.Name) + (x.Lnk != null ? 0.001 : 0))).OrderByDescending(t => t.s).FirstOrDefault();
            if (best.x == null || best.s < 0.5)
            {
                cache = null;                       // maybe just installed: rescan next time
                throw new ActionError($"no app matching \"{query}\"");
            }
            if (best.x.Lnk != null) Process.Start(new ProcessStartInfo(best.x.Lnk) { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + best.x.AppsId) { UseShellExecute = false });
            Log.Write($"app.open '{query}' -> {best.x.Name} ({best.s:0.00})");
            return best.x.Name;
        }

        static Task<List<App>> List()
        {
            if (cache != null && DateTime.UtcNow - cachedAt < TimeSpan.FromMinutes(10)) return Task.FromResult(cache);
            var tcs = new TaskCompletionSource<List<App>>();
            var t = new Thread(() =>
            {
                try { tcs.SetResult(Scan()); } catch (Exception e) { tcs.SetException(e); }
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);    // Shell.Application wants STA
            t.Start();
            return tcs.Task.ContinueWith(r => { cache = r.Result; cachedAt = DateTime.UtcNow; return cache; }, TaskScheduler.Default);
        }

        static readonly string[] Junk = { "uninstall", "readme", "documentation", "help", "release notes", "website", "license", "manual" };

        static List<App> Scan()
        {
            var list = new List<App>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList(); }
                catch { continue; }
                foreach (var f in files)
                {
                    var n = Path.GetFileNameWithoutExtension(f);
                    if (Junk.Any(j => n.Contains(j, StringComparison.OrdinalIgnoreCase))) continue;
                    if (seen.Add(n)) list.Add(new App { Name = n, Lnk = f });
                }
            }
            try
            {
                var t = Type.GetTypeFromProgID("Shell.Application");
                dynamic shell = Activator.CreateInstance(t);
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                dynamic items = folder.Items();
                int count = items.Count;
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        dynamic it = items.Item(i);
                        string name = it.Name, path = it.Path;
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(path)) continue;
                        if (Junk.Any(j => name.Contains(j, StringComparison.OrdinalIgnoreCase))) continue;
                        if (seen.Add(name)) list.Add(new App { Name = name, AppsId = path });
                    }
                    catch { }
                }
                Marshal.FinalReleaseComObject(shell);
            }
            catch (Exception e) { Log.Write("AppsFolder: " + e.Message); }
            return list;
        }

        static readonly HashSet<string> Filler = new HashSet<string> { "the", "app", "application", "program", "open", "launch", "start", "my" };

        static string[] Words(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s.ToLowerInvariant()) sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
            return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>0..1: exact 1, prefix .9, substring .8, every query word prefixing a name word .75, else edit-distance similarity × .7.</summary>
        public static double Score(string query, string name)
        {
            var qw = Words(query).Where(w => !Filler.Contains(w)).ToArray();
            if (qw.Length == 0) qw = Words(query);
            var nw = Words(name);
            string q = string.Concat(qw), n = string.Concat(nw);
            if (q.Length == 0 || n.Length == 0) return 0;
            if (q == n) return 1;
            double lenPenalty = Math.Min(0.1, (n.Length - q.Length) * 0.004);
            if (n.StartsWith(q)) return 0.9 - lenPenalty;
            if (n.Contains(q)) return 0.8 - lenPenalty;
            if (qw.All(w => nw.Any(x => x.StartsWith(w)))) return 0.75 - lenPenalty;
            if (qw.Length > 1 && string.Concat(nw.Select(w => w[0])) == q) return 0.75;    // "vs code" style initials are rare; "vlc" etc.
            int d = Lev(q, n);
            double sim = 1 - (double)d / Math.Max(q.Length, n.Length);
            // also compare with each name word (e.g. "chrome" vs "google chrome")
            foreach (var w in nw) sim = Math.Max(sim, 1 - (double)Lev(q, w) / Math.Max(q.Length, w.Length) - 0.05);
            return sim * 0.7;
        }

        static int Lev(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }
    }
}
