using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Jarvis
{
    /// <summary>A call app that looks like it is in a meeting right now.</summary>
    sealed class MeetingApp
    {
        public string Name = "";      // "Teams", "Zoom", "Google Meet"...
        public string Exe = "";       // lower case, no .exe
        public int Pid;               // root of the app's process tree: what process loopback captures
        public IntPtr Window;         // its (meeting) window: the captions go on that screen
        public bool Mic;              // using the microphone now
        public bool Audio;            // has an active playback session now
        public bool Browser;
        public string Key => Name + "/" + Pid;
        public override string ToString() => $"{Name} ({Exe} {Pid}{(Mic ? ", mic" : "")}{(Audio ? ", audio" : "")})";
    }

    /// <summary>
    /// Meeting detection for meeting translate, polled every ~2 s:
    ///  - which apps use the microphone NOW: CapabilityAccessManager ConsentStore\microphone (packaged apps by package
    ///    family name, NonPackaged by exe path), LastUsedTimeStop == 0 while in use
    ///  - which processes have an ACTIVE playback session (Core Audio session manager, every active output device)
    ///  - call apps by exe (Teams, Zoom, Webex, Slack, Discord, WhatsApp, Skype...), browsers by their window titles
    ///    (Google Meet "Meet - abc-defg-hij", Teams web, Zoom web, Webex, Jitsi, Whereby...)
    /// </summary>
    static class MeetingDetect
    {
        static readonly (string exe, string name)[] Native =
        {
            ("ms-teams", "Teams"), ("teams", "Teams"), ("msteams", "Teams"), ("zoom", "Zoom"), ("cpthost", "Zoom"),
            ("webexmta", "Webex"), ("ciscocollabhost", "Webex"), ("atmgr", "Webex"), ("webex", "Webex"),
            ("slack", "Slack"), ("discord", "Discord"), ("whatsapp", "WhatsApp"), ("whatsapp.root", "WhatsApp"),
            ("skype", "Skype"), ("signal", "Signal"), ("telegram", "Telegram"),
        };
        static readonly string[] Browsers = { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "zen", "chromium" };
        // packaged apps: ConsentStore key (package family name) contains...
        static readonly (string part, string name)[] Packaged =
        {
            ("msteams", "Teams"), ("microsoftteams", "Teams"), ("whatsapp", "WhatsApp"), ("skype", "Skype"), ("zoom", "Zoom"), ("discord", "Discord"),
        };

        static readonly Regex MeetTitle = new Regex(@"^\s*Meet\s*[-–—:]|\bGoogle Meet\b", RegexOptions.IgnoreCase);
        static readonly (Regex re, string name)[] WebTitles =
        {
            (MeetTitle, "Google Meet"),
            (new Regex(@"Microsoft Teams|\bTeams\s*(meeting|call)", RegexOptions.IgnoreCase), "Teams"),
            (new Regex(@"\bZoom\b", RegexOptions.IgnoreCase), "Zoom"),
            (new Regex(@"\bWebex\b", RegexOptions.IgnoreCase), "Webex"),
            (new Regex(@"\bJitsi\b", RegexOptions.IgnoreCase), "Jitsi"),
            (new Regex(@"\bWhereby\b", RegexOptions.IgnoreCase), "Whereby"),
            (new Regex(@"\bSlack\b|\bhuddle\b", RegexOptions.IgnoreCase), "Slack"),
            (new Regex(@"\bDiscord\b", RegexOptions.IgnoreCase), "Discord"),
            (new Regex(@"\bWhatsApp\b", RegexOptions.IgnoreCase), "WhatsApp"),
            (new Regex(@"\bSkype\b", RegexOptions.IgnoreCase), "Skype"),
        };

        public static string LastError = "";

        /// <summary>Every call app that uses the mic or plays sound right now (browsers only with a meeting window). Any thread.</summary>
        public static List<MeetingApp> Scan()
        {
            var list = new List<MeetingApp>();
            try
            {
                var procs = Processes();
                var children = new Dictionary<int, List<int>>();
                foreach (var (pid, p) in procs)
                {
                    if (!children.TryGetValue(p.ppid, out var l)) children[p.ppid] = l = new List<int>();
                    if (p.ppid != pid) l.Add(pid);
                }
                var (micExes, micApps) = MicInUse();
                HashSet<int> audio;
                try { audio = ActiveAudioPids(); if (LastError.StartsWith("audio")) LastError = ""; }
                catch (Exception e)
                {
                    audio = new HashSet<int>();
                    var msg = "audio sessions: " + e.Message;
                    if (msg != LastError) Log.Write("meeting detect: " + e);
                    LastError = msg;
                }
                var windows = TopWindows();

                HashSet<int> Tree(int root)
                {
                    var set = new HashSet<int> { root };
                    var stack = new Stack<int>(); stack.Push(root);
                    while (stack.Count > 0 && set.Count < 500)
                        if (children.TryGetValue(stack.Pop(), out var kids))
                            foreach (var k in kids) if (set.Add(k)) stack.Push(k);
                    return set;
                }
                IEnumerable<int> Roots(string exe) => procs.Where(kv => kv.Value.exe == exe && !(procs.TryGetValue(kv.Value.ppid, out var par) && par.exe == exe)).Select(kv => kv.Key);

                foreach (var (exe, name) in Native)
                {
                    foreach (var root in Roots(exe))
                    {
                        var tree = Tree(root);
                        bool mic = micExes.Contains(exe) || micApps.Contains(name);
                        bool aud = tree.Overlaps(audio);
                        if (!mic && !aud) continue;
                        var win = windows.Where(w => tree.Contains(w.pid)).OrderByDescending(w => w.area).FirstOrDefault();
                        var app = new MeetingApp { Name = name, Exe = exe, Pid = root, Window = win.hwnd, Mic = mic, Audio = aud };
                        int same = list.FindIndex(x => x.Name == name && !x.Browser);     // Zoom.exe + CptHost.exe, classic + new Teams
                        if (same < 0) list.Add(app);
                        else if (!list[same].Audio && aud) { app.Mic |= list[same].Mic; list[same] = app; }
                    }
                }
                foreach (var b in Browsers)
                {
                    foreach (var root in Roots(b))
                    {
                        var tree = Tree(root);
                        string name = null; IntPtr hwnd = IntPtr.Zero;
                        foreach (var w in windows.Where(w => tree.Contains(w.pid)).OrderByDescending(w => w.area))
                        {
                            foreach (var (re, n) in WebTitles) if (re.IsMatch(w.title)) { name = n; hwnd = w.hwnd; break; }
                            if (name != null) break;
                        }
                        if (name == null) continue;
                        bool mic = micExes.Contains(b), aud = tree.Overlaps(audio);
                        if (!mic && !aud) continue;
                        list.Add(new MeetingApp { Name = name, Exe = b, Pid = root, Window = hwnd, Mic = mic, Audio = aud, Browser = true });
                    }
                }
            }
            catch (Exception e) { LastError = e.Message; Log.Write("meeting detect: " + e); }
            return list;
        }

        /// <summary>A browser meeting whose meeting window (title "Meet - …", Teams, Zoom…) is still open: a silent moment
        /// (no audio session, mic muted) isn't the end of the meeting. Owner 2026-11-21.</summary>
        public static bool MeetingWindowOpen(MeetingApp app)
        {
            if (app == null || !app.Browser) return false;
            try
            {
                foreach (var w in TopWindows())
                    foreach (var (re, n) in WebTitles)
                        if (n == app.Name && re.IsMatch(w.title)) return true;
            }
            catch { }
            return false;
        }

        // ------------------------------------------------------------------ microphone in use (privacy consent store)
        const string MicKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

        /// <summary>exe names (NonPackaged, lower case without .exe) and app names (packaged) using the mic right now.</summary>
        public static (HashSet<string> exes, HashSet<string> apps) MicInUse()
        {
            var exes = new HashSet<string>(); var apps = new HashSet<string>();
            using var root = Registry.CurrentUser.OpenSubKey(MicKey);
            if (root == null) return (exes, apps);
            foreach (var name in root.GetSubKeyNames())
            {
                if (name == "NonPackaged")
                {
                    using var np = root.OpenSubKey(name);
                    if (np == null) continue;
                    foreach (var n2 in np.GetSubKeyNames())
                        if (InUse(np, n2))
                        {
                            var exe = n2.Split('#').Last().ToLowerInvariant();
                            if (exe.EndsWith(".exe")) exe = exe[..^4];
                            exes.Add(exe);
                        }
                }
                else if (InUse(root, name))
                {
                    var low = name.ToLowerInvariant();
                    foreach (var (part, app) in Packaged) if (low.Contains(part)) apps.Add(app);
                }
            }
            return (exes, apps);
        }

        static bool InUse(RegistryKey parent, string name)
        {
            try
            {
                using var k = parent.OpenSubKey(name);
                if (k == null) return false;
                return k.GetValue("LastUsedTimeStop") is long stop && stop == 0 && k.GetValue("LastUsedTimeStart") is long start && start != 0;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ processes (Toolhelp)
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        /// <summary>pid -> (parent pid, exe lower case without .exe)</summary>
        public static Dictionary<int, (int ppid, string exe)> Processes()
        {
            var d = new Dictionary<int, (int, string)>();
            var snap = CreateToolhelp32Snapshot(2 /*TH32CS_SNAPPROCESS*/, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return d;
            try
            {
                var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snap, ref e)) return d;
                do
                {
                    var exe = (e.szExeFile ?? "").ToLowerInvariant();
                    if (exe.EndsWith(".exe")) exe = exe[..^4];
                    d[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, exe);
                } while (Process32NextW(snap, ref e));
            }
            finally { CloseHandle(snap); }
            return d;
        }

        // ------------------------------------------------------------------ windows
        delegate bool EnumProc(IntPtr hwnd, IntPtr lp);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lp);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

        static List<(IntPtr hwnd, int pid, string title, long area)> TopWindows()
        {
            var list = new List<(IntPtr, int, string, long)>();
            var sb = new StringBuilder(512);
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                sb.Clear();
                if (GetWindowTextW(h, sb, sb.Capacity) <= 0) return true;
                GetWindowThreadProcessId(h, out int pid);
                long area = GetWindowRect(h, out var r) ? Math.Max(0L, (long)(r.R - r.L) * (r.B - r.T)) : 0;
                list.Add((h, pid, sb.ToString(), area));
                return true;
            }, IntPtr.Zero);
            return list;
        }

        // ------------------------------------------------------------------ active playback sessions (Core Audio)
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int i, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr ctl);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr vol);
            [PreserveSig] int GetSessionEnumerator(out IntPtr e);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int n);
            [PreserveSig] int GetSession(int i, out IntPtr s);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr name, IntPtr ctx);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr path, IntPtr ctx);
            [PreserveSig] int GetGroupingParam(out Guid g);
            [PreserveSig] int SetGroupingParam(IntPtr g, IntPtr ctx);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
            [PreserveSig] int GetSessionIdentifier(out IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
            [PreserveSig] int GetProcessId(out int pid);
        }

        /// <summary>Processes with an active playback stream on any output device. Each step named, so a failure says where.</summary>
        static HashSet<int> ActiveAudioPids()
        {
            var set = new HashSet<int>();
            string step = "enumerator";
            var objs = new List<object>();
            try
            {
                // not `new MMDeviceEnumeratorCom()`: Loopback / Audio declare the same CLSID as their own class, and a second
                // [ComImport] class for it threw InvalidCastException in .NET 10 (seen on the laptop, 1.0.23-1.0.26)
                var enObj = Track(objs, Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)));
                if (enObj is not IMMDeviceEnumerator en)
                {
                    // say why: the QueryInterface result
                    var unk = Marshal.GetIUnknownForObject(enObj);
                    var iid0 = typeof(IMMDeviceEnumerator).GUID;
                    int qhr = Marshal.QueryInterface(unk, ref iid0, out var q);
                    if (q != IntPtr.Zero) Marshal.Release(q);
                    Marshal.Release(unk);
                    throw new InvalidCastException($"QueryInterface 0x{qhr:X8}, com {Marshal.IsComObject(enObj)}, apartment {Thread.CurrentThread.GetApartmentState()}");
                }
                step = "endpoints";
                if (en.EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out var col) < 0 || col == null) return set;
                Track(objs, col);
                col.GetCount(out int n);
                for (int i = 0; i < n; i++)
                {
                    step = "device " + i;
                    if (col.Item(i, out var dev) < 0 || dev == null) continue;
                    Track(objs, dev);
                    step = "session manager " + i;
                    var iid = typeof(IAudioSessionManager2).GUID;
                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out var mgrObj) < 0 || mgrObj == null) continue;
                    Track(objs, mgrObj);
                    if (mgrObj is not IAudioSessionManager2 mgr) { step += " (no IAudioSessionManager2)"; throw new InvalidCastException("session manager"); }
                    step = "session list " + i;
                    if (mgr.GetSessionEnumerator(out var sePtr) < 0 || sePtr == IntPtr.Zero) continue;
                    var seObj = Marshal.GetObjectForIUnknown(sePtr);
                    Marshal.Release(sePtr);
                    Track(objs, seObj);
                    if (seObj is not IAudioSessionEnumerator se) throw new InvalidCastException("session enumerator");
                    se.GetCount(out int sc);
                    for (int j = 0; j < sc; j++)
                    {
                        step = $"session {i}.{j}";
                        if (se.GetSession(j, out var sPtr) < 0 || sPtr == IntPtr.Zero) continue;
                        var sObj = Marshal.GetObjectForIUnknown(sPtr);
                        Marshal.Release(sPtr);
                        Track(objs, sObj);
                        if (sObj is not IAudioSessionControl2 s) continue;
                        if (s.GetState(out int st) >= 0 && st == 1 && s.GetProcessId(out int pid) >= 0 && pid > 0) set.Add(pid);
                    }
                }
            }
            catch (Exception e) { throw new Exception($"{step}: {e.GetType().Name} {e.Message}", e); }
            finally { foreach (var o in objs) try { Marshal.ReleaseComObject(o); } catch { } }
            return set;
        }

        static object Track(List<object> objs, object o) { if (o != null && Marshal.IsComObject(o)) objs.Add(o); return o; }
    }
}
