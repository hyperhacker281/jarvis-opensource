using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace Jarvis
{
    /// <summary>
    ///   Jarvis.exe [--background]  the tray app (one per user). A downloaded copy installs itself to
    ///   %LOCALAPPDATA%\Jarvis\app\Jarvis.exe (replacing a running older copy), adds a Start-menu shortcut and the Run key,
    ///   then starts the installed copy. --portable runs the exe where it is.
    ///   Jarvis.exe --resume-now [--dry]  asks the running app to make a resume for the window in front (--dry: test run, no resume).
    /// </summary>
    static class Program
    {
        public const string Aumid = "SelfHosted.Jarvis";
        static IntPtr onnxRuntimeHandle;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SetCurrentProcessExplicitAppUserModelID(string id);

        static void UseBundledOnnxRuntime()
        {
            var assembly = typeof(SessionOptions).Assembly;
            NativeLibrary.SetDllImportResolver(assembly, (name, _, _) =>
            {
                if (!string.Equals(name, "onnxruntime", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;

                return onnxRuntimeHandle;
            });

            var directories = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "")
                    .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Append(AppContext.BaseDirectory);
            foreach (var directory in directories)
            {
                var path = Path.Combine(directory, "onnxruntime.dll");
                if (!File.Exists(path)) continue;

                var version = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "bundled";
                var runtimeDirectory = Path.Combine(Path.GetTempPath(), "Jarvis", "onnx", version);
                Directory.CreateDirectory(runtimeDirectory);
                var runtimePath = Path.Combine(runtimeDirectory, "jarvis-onnxruntime.dll");
                File.Copy(path, runtimePath, true);
                var providers = Path.Combine(directory, "onnxruntime_providers_shared.dll");
                if (File.Exists(providers)) File.Copy(providers, Path.Combine(runtimeDirectory, "onnxruntime_providers_shared.dll"), true);

                onnxRuntimeHandle = NativeLibrary.Load(runtimePath);
                Log.Write("Bundled ONNX Runtime " + version + " loaded from " + runtimePath);
                return;
            }

            throw new DllNotFoundException("Jarvis could not find its bundled ONNX Runtime native library.");
        }

        [STAThread]
        static int Main(string[] args)
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);       // a UI error is logged, the app goes on
            Application.ThreadException += (_, e) => Log.Write("ui error: " + e.Exception);
            TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("task error: " + e.Exception?.GetBaseException().Message); e.SetObserved(); };
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);
            try { SetCurrentProcessExplicitAppUserModelID(Aumid); } catch { }
            UseBundledOnnxRuntime();

            if (args.Contains("--selftest-wake")) return WakeGate.SelfTest() ? 0 : 1;   // gate logic check, results in jarvis.log

            // "make resume for this job" from outside (a shortcut, a script, a test): signal the running tray app
            if (args.Contains("--resume-now"))
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(args.Contains("--dry") ? @"Local\JarvisResumeDry" : @"Local\JarvisResume");
                    ev.Set();
                    return 0;
                }
                catch { return 2; }   // Jarvis isn't running
            }

            bool background = args.Contains("--background");
            if (!args.Contains("--portable") && !string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), Path.GetFullPath(Paths.InstalledExe), StringComparison.OrdinalIgnoreCase))
            {
                if (Install()) return 0;
            }

            using var mutex = new Mutex(true, @"Local\JarvisTray", out bool first);
            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\JarvisShow");
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\JarvisQuit");
            if (!first) { if (!background) show.Set(); return 0; }
            Application.Run(new TrayApp(show, quit, background));
            GC.KeepAlive(mutex);
            return 0;
        }

        /// <summary>Copies this exe to the install folder and starts it there. False = run from here instead.</summary>
        static bool Install()
        {
            try
            {
                // stop a running (older) copy so its exe can be replaced
                using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\JarvisQuit"))
                using (var m = new Mutex(false, @"Local\JarvisTray"))
                {
                    bool owned = false;
                    try { owned = m.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
                    if (!owned)
                    {
                        quit.Set();
                        try { owned = m.WaitOne(8000); } catch (AbandonedMutexException) { owned = true; }
                    }
                    if (owned) m.ReleaseMutex();
                }
                Directory.CreateDirectory(Path.GetDirectoryName(Paths.InstalledExe));
                for (int i = 0; ; i++)
                {
                    try { File.Copy(Environment.ProcessPath, Paths.InstalledExe, true); break; }
                    catch (IOException) when (i < 20) { Thread.Sleep(300); }
                }
                Shortcut();
                var s = Settings.Load();
                if (!s.AutoStartChosen || AutoStart.Enabled)
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                    k.SetValue("Jarvis", $"\"{Paths.InstalledExe}\" --background");
                    s.AutoStartChosen = true; s.Save();
                }
                Process.Start(new ProcessStartInfo(Paths.InstalledExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Paths.InstalledExe) });
                Log.Write($"installed {Const.Version} from {Environment.ProcessPath}");
                return true;
            }
            catch (Exception e)
            {
                Log.Write("install failed, running in place: " + e);
                return false;
            }
        }

        /// <summary>Start menu shortcut "Jarvis" (so it can be reopened after Quit).</summary>
        static void Shortcut()
        {
            try
            {
                var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Jarvis.lnk");
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return;
                dynamic sh = Activator.CreateInstance(t);
                dynamic sc = sh.CreateShortcut(lnk);
                sc.TargetPath = Paths.InstalledExe;
                sc.WorkingDirectory = Path.GetDirectoryName(Paths.InstalledExe);
                sc.Description = "Jarvis voice assistant";
                sc.IconLocation = Paths.InstalledExe + ",0";
                sc.Save();
                Marshal.FinalReleaseComObject(sc);
                Marshal.FinalReleaseComObject(sh);
            }
            catch (Exception e) { Log.Write("shortcut: " + e.Message); }
        }
    }
}
