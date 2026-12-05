using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Jarvis
{
    /// <summary>
    /// Meeting translate's audio: ONLY what one app (and its child processes) plays, through WASAPI process loopback
    /// (ActivateAudioInterfaceAsync "VAD\Process_Loopback", PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE; Windows 10
    /// 2104 / build 20348+). The owner's own voice is never in it: call apps don't play the local mic back.
    /// Falls back to the whole laptop's sound (the shared system Loopback) when process loopback can't start.
    /// Hands out 80 ms frames of 16 kHz mono 16-bit; silence is filled in while the app plays nothing.
    /// </summary>
    sealed class AppAudio : IDisposable
    {
        // ------------------------------------------------------------------ COM
        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceCompletionHandler
        {
            [PreserveSig] int ActivateCompleted(IntPtr operation);
        }

        [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAgileObject { }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);
            [PreserveSig] int ReleaseBuffer(int frames);
            [PreserveSig] int GetNextPacketSize(out int frames);
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true)]
        static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, ref Guid riid, IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler, out IntPtr activationOperation);

        /// <summary>The completion callback: must be agile (it's called on an audio thread).</summary>
        [ComVisible(true)]
        sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public int Hr = unchecked((int)0x80004005);
            public object Client;

            public int ActivateCompleted(IntPtr operation)
            {
                try
                {
                    var op = (IActivateAudioInterfaceAsyncOperation)Marshal.GetObjectForIUnknown(operation);
                    int hr2 = op.GetActivateResult(out int hr, out object o);
                    Hr = hr2 < 0 ? hr2 : hr;
                    if (Hr >= 0) Client = o;
                    Marshal.ReleaseComObject(op);
                }
                catch (Exception e) { Hr = e.HResult; }
                finally { Done.Set(); }
                return 0;
            }
        }

        const int SHARED = 0, BUFFER_SILENT = 2;
        const uint LOOPBACK = 0x00020000, EVENTCALLBACK = 0x00040000, AUTOCONVERTPCM = 0x80000000, SRC_DEFAULT_QUALITY = 0x08000000;

        // ------------------------------------------------------------------ state
        readonly int pid;
        readonly Loopback.Reader fallback;
        readonly Action<bool> needSystemLoopback;
        volatile bool running;
        Thread thread;
        readonly ManualResetEventSlim stop = new ManualResetEventSlim(false);
        bool usedSystem;

        /// <summary>"app" (only the meeting app), "system" (all laptop sound), "off", or "error: ...".</summary>
        public string Mode { get; private set; } = "off";
        public long LastSound { get; private set; }
        /// <summary>One 80 ms frame (Mic.Frame samples), on the capture thread.</summary>
        public event Action<short[]> Frame;

        public AppAudio(int pid, Loopback.Reader fallback, Action<bool> needSystemLoopback)
        {
            this.pid = pid;
            this.fallback = fallback;
            this.needSystemLoopback = needSystemLoopback;
        }

        public void Start()
        {
            if (running) return;
            running = true;
            stop.Reset();
            thread = new Thread(Run) { IsBackground = true, Name = "jarvis-meeting-audio", Priority = ThreadPriority.AboveNormal };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Dispose()
        {
            running = false;
            stop.Set();
            try { thread?.Join(2000); } catch { }
            if (usedSystem) { usedSystem = false; needSystemLoopback(false); }
            Mode = "off";
        }

        void Run()
        {
            if (pid > 0 && Environment.OSVersion.Version.Build >= 20348)
            {
                try { RunProcess(); }
                catch (Exception e) { Log.Write($"meeting audio: process loopback for pid {pid} failed: {e.Message}; using all laptop sound"); }
            }
            else if (pid > 0) Log.Write("meeting audio: Windows too old for process loopback; using all laptop sound");
            if (running) RunSystem();
        }

        // ------------------------------------------------------------------ framing
        readonly short[] frame = new short[Mic.Frame];
        int frameN;
        long emitted;                       // samples handed out since start, against the wall clock (silence fill)
        readonly Stopwatch clock = new Stopwatch();

        void PutSample(short s)
        {
            frame[frameN++] = s;
            if (frameN == frame.Length) { Emit(); }
        }

        void Emit()
        {
            frameN = 0;
            emitted += frame.Length;
            try { Frame?.Invoke((short[])frame.Clone()); } catch (Exception e) { Log.Write("meeting frame: " + e.Message); }
        }

        /// <summary>The app plays nothing (no packets): keep time moving with silent frames so speech ends get noticed.</summary>
        void FillSilence()
        {
            long expected = clock.ElapsedMilliseconds * (Mic.Rate / 1000);
            if (emitted > expected + Mic.Rate) emitted = expected;               // a burst ran ahead: re-sync
            while (emitted + frameN < expected - 2 * Mic.Frame && running)
            {
                while (frameN < frame.Length) frame[frameN++] = 0;
                Emit();
            }
        }

        // ------------------------------------------------------------------ process loopback
        void RunProcess()
        {
            object clientObj = null, capObj = null;
            IntPtr fmt = IntPtr.Zero;
            var ev = new AutoResetEvent(false);
            try
            {
                // 16 kHz mono 16-bit straight from Windows' converter; if refused, 48 kHz stereo and we convert
                int rate = Mic.Rate, channels = 1;
                int hr = -1;
                foreach (var (r, c, flags) in new[] { (Mic.Rate, 1, LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY), (48000, 2, LOOPBACK | EVENTCALLBACK) })
                {
                    if (clientObj != null) { Marshal.ReleaseComObject(clientObj); clientObj = null; }
                    clientObj = Activate();
                    var cl = (IAudioClient)clientObj;
                    if (fmt != IntPtr.Zero) Marshal.FreeHGlobal(fmt);
                    fmt = Marshal.AllocHGlobal(18);
                    Marshal.WriteInt16(fmt, 0, 1);                       // WAVE_FORMAT_PCM
                    Marshal.WriteInt16(fmt, 2, (short)c);
                    Marshal.WriteInt32(fmt, 4, r);
                    Marshal.WriteInt32(fmt, 8, r * c * 2);
                    Marshal.WriteInt16(fmt, 12, (short)(c * 2));
                    Marshal.WriteInt16(fmt, 14, 16);
                    Marshal.WriteInt16(fmt, 16, 0);
                    hr = cl.Initialize(SHARED, flags, 2_000_000, 0, fmt, IntPtr.Zero);
                    if (hr >= 0) { rate = r; channels = c; break; }
                    Log.Write($"meeting audio: {r} Hz x{c} refused (0x{hr:X8})");
                }
                if (hr < 0) throw new Exception($"initialize 0x{hr:X8}");
                var client = (IAudioClient)clientObj;
                Check(client.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle()), "event");
                var cid = typeof(IAudioCaptureClient).GUID;
                Check(client.GetService(ref cid, out capObj), "capture service");
                var cap = (IAudioCaptureClient)capObj;
                Check(client.Start(), "start");
                Mode = "app";
                Log.Write($"meeting audio: capturing only pid {pid} and its children ({rate} Hz x{channels})");
                clock.Restart(); emitted = 0; frameN = 0;
                double step = rate / (double)Mic.Rate, phase = 0; float acc = 0; int accN = 0;
                short[] buf = Array.Empty<short>();
                try
                {
                    while (running)
                    {
                        ev.WaitOne(100);
                        while (running)
                        {
                            Check(cap.GetNextPacketSize(out int next), "packet size");
                            if (next == 0) break;
                            Check(cap.GetBuffer(out var data, out int frames, out int bflags, out _, out _), "get buffer");
                            int total = frames * channels;
                            bool silent = (bflags & BUFFER_SILENT) != 0, sound = false;
                            if (!silent)
                            {
                                if (buf.Length < total) buf = new short[total];
                                Marshal.Copy(data, buf, 0, total);
                            }
                            for (int i = 0; i < frames; i++)
                            {
                                float m = 0;
                                if (!silent) { for (int ch = 0; ch < channels; ch++) m += buf[i * channels + ch]; m /= channels; }
                                if (m > 30 || m < -30) sound = true;
                                if (rate == Mic.Rate) PutSample((short)m);
                                else
                                {
                                    acc += m; accN++; phase += 1;
                                    if (phase >= step) { PutSample((short)Math.Clamp(acc / accN, short.MinValue, short.MaxValue)); acc = 0; accN = 0; phase -= step; }
                                }
                            }
                            cap.ReleaseBuffer(frames);
                            if (sound) LastSound = Environment.TickCount64;
                        }
                        FillSilence();
                    }
                }
                finally { try { client.Stop(); } catch { } }
            }
            finally
            {
                if (fmt != IntPtr.Zero) Marshal.FreeHGlobal(fmt);
                if (capObj != null) Marshal.ReleaseComObject(capObj);
                if (clientObj != null) Marshal.ReleaseComObject(clientObj);
                ev.Dispose();
            }
        }

        object Activate()
        {
            // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType = PROCESS_LOOPBACK (1), { TargetProcessId, INCLUDE_TARGET_PROCESS_TREE (0) } }
            IntPtr parms = Marshal.AllocHGlobal(12), pv = Marshal.AllocHGlobal(24);
            bool pending = false;
            try
            {
                Marshal.WriteInt32(parms, 0, 1);
                Marshal.WriteInt32(parms, 4, pid);
                Marshal.WriteInt32(parms, 8, 0);
                // PROPVARIANT VT_BLOB { cbSize, pBlobData }
                for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
                Marshal.WriteInt16(pv, 0, 65);
                Marshal.WriteInt32(pv, 8, 12);
                Marshal.WriteIntPtr(pv, 16, parms);
                var done = new Completion();
                var iid = typeof(IAudioClient).GUID;
                Check(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, pv, done, out var op), "activate");
                try
                {
                    if (!done.Done.Wait(5000)) { pending = true; throw new Exception("activation timed out"); }   // keep its memory
                    Check(done.Hr, "activation");
                    return done.Client ?? throw new Exception("no audio client");
                }
                finally { if (op != IntPtr.Zero) Marshal.Release(op); }
            }
            finally { if (!pending) { Marshal.FreeHGlobal(pv); Marshal.FreeHGlobal(parms); } }
        }

        static void Check(int hr, string what) { if (hr < 0) throw new Exception($"{what} (0x{hr:X8})"); }

        // ------------------------------------------------------------------ fallback: everything the laptop plays
        void RunSystem()
        {
            usedSystem = true;
            needSystemLoopback(true);
            Mode = "system";
            var f = new short[Mic.Frame];
            long next = Environment.TickCount64;
            while (running)
            {
                next += 80;
                var wait = next - Environment.TickCount64;
                if (wait > 0) stop.Wait((int)wait); else if (wait < -1000) next = Environment.TickCount64;
                if (!running) break;
                fallback.Read(f);
                for (int i = 0; i < f.Length; i++) if (f[i] > 30 || f[i] < -30) { LastSound = Environment.TickCount64; break; }
                try { Frame?.Invoke((short[])f.Clone()); } catch (Exception e) { Log.Write("meeting frame: " + e.Message); }
            }
        }
    }
}
