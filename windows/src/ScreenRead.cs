using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using UIA = System.Windows.Automation;

namespace Jarvis
{
    /// <summary>"Create a resume for this job" on the laptop: the window you are looking at (not Jarvis itself): app, title,
    ///   the browser's address, visible text and a screenshot of it. Only when asked.</summary>
    static class ScreenRead
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        static IntPtr lastOther = IntPtr.Zero;
        static readonly System.Threading.Timer watch = new System.Threading.Timer(_ => Remember(), null, 1000, 1500);

        /// <summary>Keeps the last window that isn't Jarvis, so asking from the Jarvis window still reads the page behind it.</summary>
        static void Remember()
        {
            try
            {
                var h = GetForegroundWindow();
                if (h != IntPtr.Zero && !Ours(h) && !Shell(h)) lastOther = h;
            }
            catch { }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);

        /// <summary>The taskbar, tray overflow, desktop, Alt+Tab, Start: never "the page you are looking at".</summary>
        static bool Shell(IntPtr h)
        {
            var sb = new System.Text.StringBuilder(64);
            GetClassName(h, sb, 64);
            var c = sb.ToString();
            return c is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland" or "Progman" or "WorkerW"
                or "XamlExplorerHostIslandWindow" or "Windows.UI.Core.CoreWindow" or "MultitaskingViewFrame" or "ForegroundStaging";
        }

        /// <summary>Starts watching which window is in front (so the tray menu, which takes the focus, still reads the page behind).</summary>
        public static void Init() => _ = watch;

        static bool Ours(IntPtr h)
        {
            GetWindowThreadProcessId(h, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }

        public static object Read()
        {
            _ = watch;
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero || Ours(h) || Shell(h)) h = lastOther;
            if (h == IntPtr.Zero || !IsWindowVisible(h)) throw new ActionError("no page");
            GetWindowThreadProcessId(h, out uint pid);
            string app = ""; try { app = Process.GetProcessById((int)pid).ProcessName; } catch { }
            string title = "", url = "", full = "", selected = "";
            var visible = new List<string>();
            try
            {
                var root = UIA.AutomationElement.FromHandle(h);
                title = root.Current.Name ?? "";
                var sw = Stopwatch.StartNew();
                // the address bar: an Edit control near the top (Chrome/Edge/Brave: "Address and search bar"; Firefox: "Search or enter address")
                var edits = root.FindAll(UIA.TreeScope.Descendants, new UIA.PropertyCondition(UIA.AutomationElement.ControlTypeProperty, UIA.ControlType.Edit));
                foreach (UIA.AutomationElement e in edits)
                {
                    var n = (e.Current.Name ?? "").ToLowerInvariant();
                    if (n.Contains("address") || n.Contains("adresse") || n.Contains("url") || n.Contains("search or enter"))
                    {
                        if (e.TryGetCurrentPattern(UIA.ValuePattern.Pattern, out var vp)) url = ((UIA.ValuePattern)vp).Current.Value ?? "";
                        if (url.Length > 0) break;
                    }
                    if (sw.ElapsedMilliseconds > 1500) break;
                }
                // visible text of the page: text elements on screen, capped in time and size
                var doc = root.FindFirst(UIA.TreeScope.Descendants, new UIA.PropertyCondition(UIA.AutomationElement.ControlTypeProperty, UIA.ControlType.Document)) ?? root;
                // the whole page (browsers expose it as one text range) and what you selected in it
                try
                {
                    if (doc.TryGetCurrentPattern(UIA.TextPattern.Pattern, out var tpo))
                    {
                        var tp = (UIA.TextPattern)tpo;
                        full = Clean(tp.DocumentRange.GetText(60000));
                        try { selected = Clean(string.Join("\n", tp.GetSelection().Select(r => r.GetText(30000)))); } catch { }
                    }
                }
                catch (Exception e) { Log.Write("screen read: page text " + e.Message); }
                if (string.IsNullOrEmpty(selected)) selected = Selection(pid);
                var walker = UIA.TreeWalker.ControlViewWalker;
                var stack = new Stack<UIA.AutomationElement>(); stack.Push(doc);
                var seen = new HashSet<string>(); int chars = 0;
                while (stack.Count > 0 && sw.ElapsedMilliseconds < 3500 && chars < 8000)
                {
                    var el = stack.Pop();
                    try
                    {
                        if (!el.Current.IsOffscreen)
                        {
                            var name = (el.Current.Name ?? "").Trim();
                            if (name.Length > 1 && seen.Add(name)) { visible.Add(name); chars += name.Length; }
                        }
                        var kids = new List<UIA.AutomationElement>();
                        for (var c = walker.GetFirstChild(el); c != null && kids.Count < 300; c = walker.GetNextSibling(c)) kids.Add(c);
                        for (int i = kids.Count - 1; i >= 0; i--) stack.Push(kids[i]);
                    }
                    catch { }
                }
            }
            catch (Exception e) { Log.Write("screen read: " + e.Message); }
            var vis = string.Join("\n", visible);
            var text = full.Length > vis.Length ? full : vis;
            Log.Write($"screen read: {app} url={Host(url)} text={text.Length} visible={vis.Length} selected={selected.Length}");
            return new { app, url, title, text, visible = vis, selected, screenshot = Shot(h) };
        }

        static string Host(string url)
        {
            try { return url.Length == 0 ? "-" : new Uri(url.StartsWith("http") ? url : "https://" + url).Host; } catch { return "?"; }
        }

        static string Clean(string t) => System.Text.RegularExpressions.Regex.Replace((t ?? "").Replace("\r", ""), @"\n{3,}", "\n\n").Trim();

        /// <summary>Selected text in the focused control of that app (any app with UI Automation text: Word, PDF readers, editors).</summary>
        static string Selection(uint pid)
        {
            try
            {
                var f = UIA.AutomationElement.FocusedElement;
                for (int i = 0; f != null && i < 8; i++, f = UIA.TreeWalker.ControlViewWalker.GetParent(f))
                {
                    if (f.Current.ProcessId != (int)pid) return "";
                    if (f.TryGetCurrentPattern(UIA.TextPattern.Pattern, out var tpo))
                    {
                        var sel = Clean(string.Join("\n", ((UIA.TextPattern)tpo).GetSelection().Select(r => r.GetText(30000))));
                        if (sel.Length > 0) return sel;
                    }
                }
            }
            catch { }
            return "";
        }

        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        delegate bool EnumProc(IntPtr h, IntPtr l);

        /// <summary>The window as JPEG (base64): its own content (PrintWindow, so nothing on top of it is in the picture), else the
        ///   screen area with Jarvis' own windows (orb, boxes, panels) excluded from the capture.</summary>
        static string Shot(IntPtr h)
        {
            try
            {
                GetWindowRect(h, out var r);
                int w = Math.Max(1, r.Right - r.Left), hh = Math.Max(1, r.Bottom - r.Top);
                using var bmp = new Bitmap(w, hh);
                bool ok = false;
                using (var g = Graphics.FromImage(bmp))
                {
                    var hdc = g.GetHdc();
                    try { ok = PrintWindow(h, hdc, 2); } finally { g.ReleaseHdc(hdc); }   // PW_RENDERFULLCONTENT
                }
                if (!ok || Blank(bmp))
                {
                    var ours = new List<(IntPtr, uint)>();
                    EnumWindows((x, _) =>
                    {
                        if (Ours(x) && IsWindowVisible(x) && GetWindowDisplayAffinity(x, out var a) && a != 0x11) ours.Add((x, a));
                        return true;
                    }, IntPtr.Zero);
                    foreach (var (x, _) in ours) SetWindowDisplayAffinity(x, 0x11);
                    try { using var g = Graphics.FromImage(bmp); g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, hh)); }
                    finally { foreach (var (x, a) in ours) SetWindowDisplayAffinity(x, a); }
                }
                int tw = Math.Min(1400, w), th = (int)(hh * (tw / (double)w));
                using var small = new Bitmap(bmp, new Size(tw, th));
                using var ms = new MemoryStream();
                var enc = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
                var ps = new EncoderParameters(1); ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 78L);
                small.Save(ms, enc, ps);
                return Convert.ToBase64String(ms.ToArray());
            }
            catch (Exception e) { Log.Write("screen read: shot " + e.Message); return ""; }
        }

        /// <summary>PrintWindow gives a black / empty picture for some apps (hardware-accelerated, protected).</summary>
        static bool Blank(Bitmap b)
        {
            var first = b.GetPixel(b.Width / 2, b.Height / 2);
            for (int i = 1; i < 12; i++)
                for (int j = 1; j < 12; j++)
                    if (b.GetPixel(b.Width * i / 12, b.Height * j / 12) != first) return false;
            return true;
        }
    }
}
