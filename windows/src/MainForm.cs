using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Jarvis
{
    /// <summary>The borderless Jarvis window docked by the tray: a slim title bar (pin, hide) over the site in WebView2.</summary>
    sealed class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(4, 7, 13), Cyan = Color.FromArgb(70, 216, 255), Dim = Color.FromArgb(120, 140, 160);
        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        readonly Panel bar = new Panel { Dock = DockStyle.Top, Height = 32 };
        readonly Label pin, hide;
        readonly List<string> queue = new List<string>();
        bool ready;
        public bool Pinned { get; private set; }
        public bool Quitting;
        /// <summary>Raw JSON of each chrome.webview.postMessage from the page (UI thread).</summary>
        public event Action<string> Message;
        public event Action Ready;

        public MainForm(Icon icon)
        {
            Text = "Jarvis";
            Icon = icon;
            BackColor = Bg;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            web.DefaultBackgroundColor = Bg;

            bar.BackColor = Bg;
            var title = new Label { Text = "J A R V I S", ForeColor = Cyan, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0), Font = new Font("Segoe UI Semibold", 9f) };
            pin = Glyph("", "Pin (keep open when you click elsewhere)");
            hide = Glyph("", "Hide to tray");
            pin.Click += (_, __) => SetPinned(!Pinned);
            hide.Click += (_, __) => Hide();
            bar.Controls.Add(title);
            bar.Controls.Add(pin);
            bar.Controls.Add(hide);
            title.MouseDown += Drag;
            bar.MouseDown += Drag;
            Controls.Add(web);
            Controls.Add(bar);
            _ = Handle;
            _ = web.Handle;       // create the WebView2 while hidden, so the page (and wake events) work in --background
            _ = Init();
        }

        Label Glyph(string text, string tip)
        {
            var l = new Label { Text = text, Font = new Font("Segoe MDL2 Assets", 10f), ForeColor = Dim, Dock = DockStyle.Right, Width = 40, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand };
            new ToolTip().SetToolTip(l, tip);
            l.MouseEnter += (_, __) => l.BackColor = Color.FromArgb(18, 26, 38);
            l.MouseLeave += (_, __) => l.BackColor = Color.Transparent;
            return l;
        }

        void SetPinned(bool on)
        {
            Pinned = on;
            pin.Text = on ? "" : "";        // PinFill / Pin
            pin.ForeColor = on ? Cyan : Dim;
        }

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        void Drag(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);   // WM_NCLBUTTONDOWN, HTCAPTION
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; return cp; }   // CS_DROPSHADOW
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }   // Windows 11 rounded corners
        }

        async Task Init()
        {
            try
            {
                var opts = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                var env = await CoreWebView2Environment.CreateAsync(null, Paths.Dir, opts);
                await web.EnsureCoreWebView2Async(env);
                var core = web.CoreWebView2;
                core.Settings.UserAgent += $" JarvisApp/windows/{Const.Version}";
                core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.PermissionRequested += (_, e) =>
                {
                    if (!SameSite(e.Uri)) return;
                    var k = e.PermissionKind.ToString();
                    if (k == "Microphone" || k == "Autoplay" || k == "Notifications") e.State = CoreWebView2PermissionState.Allow;
                };
                core.WebMessageReceived += (_, e) => Message?.Invoke(e.WebMessageAsJson);
                core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
                core.NavigationStarting += (_, e) =>
                {
                    if (!SameSite(e.Uri) && !e.Uri.StartsWith("about:")) { e.Cancel = true; OpenExternal(e.Uri); return; }
                    ready = false;
                };
                core.NavigationCompleted += (_, e) =>
                {
                    ready = true;
                    foreach (var s in queue) core.ExecuteScriptAsync(s);
                    queue.Clear();
                    Ready?.Invoke();
                    if (!e.IsSuccess) Log.Write("navigation failed: " + e.WebErrorStatus);
                };
                core.ProcessFailed += (_, e) => { Log.Write("webview process failed: " + e.ProcessFailedKind); try { core.Reload(); } catch { } };
                core.Navigate(Const.Site + "/");
            }
            catch (WebView2RuntimeNotFoundException)
            {
                ShowMessage("Jarvis needs Microsoft Edge WebView2 (built into Windows 11).\nInstall it from microsoft.com/edge/webview2, then reopen Jarvis.");
            }
            catch (Exception e)
            {
                Log.Write("webview: " + e);
                ShowMessage("The Jarvis window could not start:\n" + e.Message);
            }
        }

        static bool SameSite(string uri) =>
            uri != null && (uri.Equals(Const.Site, StringComparison.OrdinalIgnoreCase) || uri.StartsWith(Const.Site + "/", StringComparison.OrdinalIgnoreCase));

        void ShowMessage(string text)
        {
            Controls.Remove(web);
            var l = new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White, Padding = new Padding(24) };
            Controls.Add(l);
            l.BringToFront();
        }

        static void OpenExternal(string uri)
        {
            if (string.IsNullOrEmpty(uri) || !(uri.StartsWith("https://") || uri.StartsWith("http://"))) return;
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
        }

        /// <summary>window.jarvisNative(json): replies and events. Events sent before the page loads wait for it.</summary>
        public void Send(string json)
        {
            var script = $"window.jarvisNative && window.jarvisNative({json})";
            if (ready && web.CoreWebView2 != null) _ = web.CoreWebView2.ExecuteScriptAsync(script);
            else if (queue.Count < 50) queue.Add(script);
        }

        /// <summary>The jarvis_session login cookie from the WebView2 profile, or null.</summary>
        public async Task<string> SessionCookie()
        {
            if (web.CoreWebView2 == null) return null;
            var list = await web.CoreWebView2.CookieManager.GetCookiesAsync(Const.Site);
            return list.FirstOrDefault(c => c.Name == Const.Cookie)?.Value;
        }

        /// <summary>Shows the window docked in the corner next to the taskbar's tray.</summary>
        public void ShowDocked()
        {
            if (!Visible)
            {
                var scr = Screen.PrimaryScreen;
                float k = DeviceDpi / 96f;
                int w = (int)(460 * k), h = (int)(760 * k), m = (int)(12 * k);
                var wa = scr.WorkingArea; var b = scr.Bounds;
                h = Math.Min(h, wa.Height - 2 * m);
                int x = wa.Left > b.Left ? wa.Left + m : wa.Right - w - m;   // taskbar on the left -> left corner
                int y = wa.Top > b.Top ? wa.Top + m : wa.Bottom - h - m;                                                            // taskbar on top -> top corner
                Bounds = new Rectangle(x, y, w, h);
                bar.Height = (int)(32 * k);
                foreach (Control c in bar.Controls) if (c.Dock == DockStyle.Right) c.Width = (int)(40 * k);
                Show();
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            try { web.Focus(); } catch { }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!Pinned && !Quitting && Visible) BeginInvoke(new Action(() => { if (!Pinned && !ContainsFocus && Form.ActiveForm != this) Hide(); }));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!Quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }   // stays in the tray
            base.OnFormClosing(e);
        }
    }
}
