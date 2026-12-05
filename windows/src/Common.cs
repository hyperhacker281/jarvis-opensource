using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace Jarvis
{
    /// <summary>
    /// Closes a popup menu (ContextMenuStrip) when the mouse is pressed anywhere outside it — including in other apps —
    /// or when Esc is pressed. The meeting boxes and the chat panel never take focus, so the menu's own outside-click /
    /// deactivation close doesn't fire reliably; low-level mouse + keyboard hooks make it dismiss everywhere. The opener
    /// (⚙) toggling the menu shut on a re-click is handled by the caller (a short "just closed" guard). Owner 2026-11-21.
    /// </summary>
    static class MenuDismiss
    {
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc cb, IntPtr mod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
        delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104, VK_ESCAPE = 0x1B;
        const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_NCLBUTTONDOWN = 0xA1;
        [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public int x, y; public uint data, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vk, scan, flags, time; public IntPtr extra; }

        /// <summary>Arms outside-click and Esc dismissal for a shown menu. Hooks are removed when it closes.</summary>
        public static void Attach(ToolStripDropDown menu)
        {
            IntPtr mouseHook = IntPtr.Zero, keyHook = IntPtr.Zero;
            void Close() { try { if (menu.Visible) menu.Close(ToolStripDropDownCloseReason.AppClicked); } catch { } }

            HookProc mproc = (code, w, l) =>
            {
                if (code >= 0)
                {
                    int msg = (int)w;
                    if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                    {
                        var p = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
                        if (!Inside(menu, new Point(p.x, p.y))) Close();
                    }
                }
                return CallNextHookEx(mouseHook, code, w, l);
            };
            HookProc kproc = (code, w, l) =>
            {
                if (code >= 0 && ((int)w == WM_KEYDOWN || (int)w == WM_SYSKEYDOWN))
                {
                    var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
                    if (k.vk == VK_ESCAPE) Close();
                }
                return CallNextHookEx(keyHook, code, w, l);
            };

            try { mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mproc, IntPtr.Zero, 0); } catch { }
            try { keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, kproc, IntPtr.Zero, 0); } catch { }

            void Cleanup(object s, EventArgs e)
            {
                menu.Closed -= Cleanup;
                if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
                if (keyHook != IntPtr.Zero) { UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; }
                GC.KeepAlive(mproc); GC.KeepAlive(kproc);
            }
            menu.Closed += Cleanup;
        }

        static bool Inside(ToolStripDropDown m, Point screen)
        {
            if (m.Visible && m.Bounds.Contains(screen)) return true;           // dropdown bounds are screen coordinates
            foreach (var it in m.Items.OfType<ToolStripMenuItem>())
                if (it.HasDropDownItems && it.DropDown.Visible && Inside(it.DropDown, screen)) return true;
            return false;
        }
    }

    static class Const
    {
        public static readonly string Site = (Environment.GetEnvironmentVariable("JARVIS_URL") ?? "http://127.0.0.1:8080").TrimEnd('/');
        public const string Cookie = "jarvis_session";
        public static readonly string Version = VersionText();
        public static readonly string[] Caps =
        {
            "info", "listen.record", "listen.stop", "wake.set", "wake.get", "timer.set", "alarm.set", "app.open", "url.open",
            "volume.set", "volume.change", "media", "battery", "lock", "notify", "orb", "bubble.show", "bubble.hide", "screen.context",
            "settings.set", "ambient.status", "ambient.set",
            "meetingtranslate.status", "meetingtranslate.set", "meetingtranslate.start", "meetingtranslate.stop", "meetingtranslate.probe",
            "meetingtranslate.bench", "meetingtranslate.simulate",
        };

        static string VersionText()
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    static class Paths
    {
        /// <summary>%LOCALAPPDATA%\Jarvis: WebView2 profile (login cookie), device.id, settings, log, installed exe.</summary>
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jarvis");
        public static readonly string InstalledExe = Path.Combine(Dir, "app", "Jarvis.exe");
        static Paths() { Directory.CreateDirectory(Dir); }
    }

    static class Log
    {
        static readonly object gate = new object();
        static readonly string file = Path.Combine(Paths.Dir, "jarvis.log");

        public static void Write(string msg)
        {
            lock (gate)
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > 1_000_000) File.Move(file, file + ".old", true);
                    File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\r\n");
                }
                catch { }
            }
        }
    }

    /// <summary>The stable device id (also reported by the page through info) in %LOCALAPPDATA%\Jarvis\device.id.</summary>
    static class Device
    {
        static string id;
        public static string Id
        {
            get
            {
                if (id != null) return id;
                var f = Path.Combine(Paths.Dir, "device.id");
                try { var s = File.ReadAllText(f).Trim(); if (s.Length >= 8) return id = s; } catch { }
                id = "win-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                try { File.WriteAllText(f, id); } catch { }
                return id;
            }
        }
        public static string Name => Environment.MachineName;
    }

    sealed class Settings
    {
        public bool Wake { get; set; } = true;
        /// <summary>Listening memory (on by default, the owner's wish) and whether it includes what the laptop plays.</summary>
        public bool Memory { get; set; } = true;
        public bool MemoryMedia { get; set; } = true;
        public bool Orb { get; set; }
        /// <summary>"Make resume for this job" hotkey: Ctrl+Alt+this letter ("" = off).</summary>
        public string ResumeKey { get; set; } = "R";
        public int OrbX { get; set; } = -99999;
        public int OrbY { get; set; } = -99999;
        /// <summary>Set once the Run key was first written, so turning "Start with Windows" off sticks.</summary>
        public bool AutoStartChosen { get; set; }
        /// <summary>Meeting translate: ask | auto | off when a meeting starts, languages.</summary>
        public string MeetMode { get; set; } = "ask";
        public string MeetFrom { get; set; } = "de";
        public string MeetTo { get; set; } = "en";
        /// <summary>"Any" mode: the language last detected in a meeting (the next meeting starts with it, then checks).</summary>
        public string MeetHeard { get; set; }
        /// <summary>The owner's context for the meeting assistant (who, topic, goals): kept for the next meeting.</summary>
        public string MeetNotes { get; set; } = "";
        public bool MeetOriginal { get; set; }
        public bool MeetSuggest { get; set; } = true;   // owner 2026-11-21: suggested replies like the phone
        /// <summary>Live partial captions while they talk: auto (fastest measured) | local (whisper on the laptop) | server.</summary>
        public string MeetQuick { get; set; } = "auto";
        /// <summary>Suggested replies: auto (Claude Code on this laptop if signed in, else the Jarvis server) | claude | server.</summary>
        public string MeetSuggestAi { get; set; } = "auto";
        /// <summary>The captions box look: text colour (ARGB), background colour (RGB), background opacity 0-90 %, font px.</summary>
        public int MeetColor { get; set; } = unchecked((int)0xFFFFFFFF);
        public int MeetBg { get; set; } = 0x0A0E18;
        public int MeetOpacity { get; set; } = 55;
        public int MeetFont { get; set; } = 16;
        /// <summary>The suggested-replies box look.</summary>
        public int SugColor { get; set; } = unchecked((int)0xFFF2F4F8);
        public int SugBg { get; set; } = 0x0A0E18;
        public int SugOpacity { get; set; } = 60;
        public int SugFont { get; set; } = 15;
        /// <summary>Meeting speech on the laptop's GPU (Vulkan) when there is one; models for the live words and the final line;
        /// where the final line is made: auto (laptop GPU when ready, else the server) | laptop | server; its audio windows.</summary>
        public bool MeetGpu { get; set; } = true;
        /// <summary>Vulkan device for meeting speech: -1 = the first dedicated card (the laptop lists Intel UHD as 0, the GTX 1650 as 1).</summary>
        public int MeetGpuDevice { get; set; } = -1;
        public string MeetLiveModel { get; set; } = "base";
        public string MeetFinalModel { get; set; } = "turbo-q5";
        public string MeetFinalWhere { get; set; } = "auto";
        public string MeetFinalCtx { get; set; } = "384";        // phrases are <= 6.3 s; more windows = more VRAM (4 slowed to 11 s)
        /// <summary>Suggestions in "auto": Claude on this laptop joins when the free models haven't answered within this (ms).</summary>
        public int MeetClaudeDelay { get; set; } = 800;
        /// <summary>Chat panel window opacity 40-100 %.</summary>
        public int PanelOpacity { get; set; } = 85;      // measured 2026-11-21: WebView2 renders fine in the translucent window
        /// <summary>Box places per meeting screen: "cap|\\.\DISPLAY1" -> "x,bottom,w,maxH" (screen pixels).</summary>
        public Dictionary<string, string> Places { get; set; } = new Dictionary<string, string>();
        /// <summary>Settings migrations: 2 = suggested replies on once (the owner asked for them; an older build saved false).</summary>
        public int Version { get; set; }
        const int CurrentVersion = 2;

        static readonly string file = Path.Combine(Paths.Dir, "settings.json");
        public static Settings Load()
        {
            Settings s;
            try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(file)) ?? new Settings(); } catch { s = new Settings(); }
            s.Places ??= new Dictionary<string, string>();
            if (s.Version < 2) { s.MeetSuggest = true; if (s.MeetOpacity < 25) s.MeetOpacity = 55; }
            if (s.Version < CurrentVersion) { s.Version = CurrentVersion; s.Save(); }
            return s;
        }
        public void Save() { try { File.WriteAllText(file, JsonSerializer.Serialize(this)); } catch (Exception e) { Log.Write("settings: " + e.Message); } }
    }

    static class AutoStart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static string Command => $"\"{Environment.ProcessPath}\" --background";

        public static bool Enabled
        {
            get
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key);
                return k?.GetValue("Jarvis") is string s && s.Length > 0;
            }
            set
            {
                using var k = Registry.CurrentUser.CreateSubKey(Key);
                if (value) k.SetValue("Jarvis", Command); else k.DeleteValue("Jarvis", false);
            }
        }

        /// <summary>Points an existing Run entry at this exe (after an update or a move).</summary>
        public static void Refresh() { if (Enabled) Enabled = true; }
    }

    /// <summary>An action that failed in an expected way; its message is the ok:false error.</summary>
    sealed class ActionError : Exception { public ActionError(string m) : base(m) { } }

    static class J
    {
        public static readonly JsonSerializerOptions Opt = new JsonSerializerOptions { PropertyNamingPolicy = null };
        public static string S(object o) => JsonSerializer.Serialize(o, Opt);

        public static JsonElement Prop(this JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

        public static string Str(this JsonElement e, string name)
        {
            var v = e.Prop(name);
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
        }

        public static double? Num(this JsonElement e, string name)
        {
            var v = e.Prop(name);
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
            return null;
        }

        public static bool Bool(this JsonElement e, string name, bool def = false)
        {
            var v = e.Prop(name);
            return v.ValueKind == JsonValueKind.True || (v.ValueKind != JsonValueKind.False && def);
        }
    }
}
