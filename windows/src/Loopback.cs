using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Jarvis
{
    /// <summary>
    /// What the laptop itself plays (YouTube, videos, music, calls): WASAPI loopback of the default playback device,
    /// down-mixed and resampled to 16 kHz mono 16-bit for listening memory. Plain Core Audio COM, no NuGet.
    ///  - Windows sends no packets while nothing plays: Read() then fills zeros
    ///  - the default device is re-checked every second (headphones plugged in / Bluetooth) and capture moves with it
    ///  - a lost device (AUDCLNT_E_DEVICE_INVALIDATED) restarts capture after 2 s
    /// </summary>
    sealed class Loopback : IDisposable
    {
        // MMDeviceEnumerator is made with Activator: two [ComImport] classes for one CLSID (Audio + Loopback) made the
        // second `new` throw InvalidCastException in .NET 10 (volume.set failed while laptop audio capture ran)

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
            [PreserveSig] int GetId(out IntPtr id);
            [PreserveSig] int GetState(out int state);
        }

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

        const int eRender = 0, eConsole = 0, CLSCTX_ALL = 23, SHARED = 0, BUFFER_SILENT = 2;
        const uint STREAMFLAGS_LOOPBACK = 0x00020000;
        static readonly Guid FloatFormat = new Guid("00000003-0000-0010-8000-00aa00389b71");

        /// <summary>
        /// One consumer's view of the laptop audio (listening memory and the wake word each have one): a 1 s ring,
        /// read in 80 ms frames ~160 ms behind live so frames come out smooth.
        /// </summary>
        public sealed class Reader
        {
            readonly Loopback owner;
            readonly short[] ring = new short[Mic.Rate];
            int head, count;
            bool primed;
            internal Reader(Loopback owner) { this.owner = owner; }

            /// <summary>Fills dst (one 80 ms frame) with what played; zeros when nothing did (or capture is off). Any thread.</summary>
            public void Read(short[] dst)
            {
                lock (ring)
                {
                    if (count > 6400) Drop(count - 2560);                      // consumer fell behind: stay ~160 ms behind live
                    if (!primed && count >= 2560) primed = true;
                    int n = primed ? Math.Min(dst.Length, count) : 0;
                    for (int i = 0; i < n; i++) dst[i] = ring[(head + i) % ring.Length];
                    Drop(n);
                    if (n < dst.Length) Array.Clear(dst, n, dst.Length - n);
                    if (count == 0 && Environment.TickCount64 - owner.LastPacket > 300) primed = false;   // playback stopped: re-buffer next time
                }
            }

            void Drop(int n) { head = (head + n) % ring.Length; count -= n; }

            internal void Put(short[] src, int n)
            {
                lock (ring)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (count == ring.Length) Drop(1);
                        ring[(head + count) % ring.Length] = src[i];
                        count++;
                    }
                }
            }

            internal void Clear() { lock (ring) { head = 0; count = 0; primed = false; } }
        }

        readonly List<Reader> readers = new List<Reader>();
        public Reader NewReader() { var r = new Reader(this); lock (readers) readers.Add(r); return r; }

        // converted 16 kHz samples of one packet, handed to every reader at once
        short[] outBuf = new short[4096];
        int outN;

        volatile bool running;
        Thread thread;
        readonly ManualResetEventSlim wake = new ManualResetEventSlim(false);

        // resampler (box filter = cheap anti-aliasing before the decimation)
        double step, phase;
        float acc;
        int accN;

        public string State { get; private set; } = "off";
        public bool Running => running;
        /// <summary>Environment.TickCount64 of the last packet that had sound.</summary>
        public long LastSound { get; private set; }
        internal long LastPacket;

        public void Start()
        {
            if (running) return;
            try { thread?.Join(1500); } catch { }
            running = true;
            wake.Reset();
            thread = new Thread(Loop) { IsBackground = true, Name = "jarvis-loopback", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            wake.Set();
            try { thread?.Join(1500); } catch { }
            State = "off";
        }

        public void Dispose() => Stop();

        void Put(float v)
        {
            int s = (int)Math.Round(v * 32767f);
            if (s > short.MaxValue) s = short.MaxValue; else if (s < short.MinValue) s = short.MinValue;
            if (outN == outBuf.Length) Flush();
            outBuf[outN++] = (short)s;
        }

        void Flush()
        {
            if (outN == 0) return;
            lock (readers) foreach (var r in readers) r.Put(outBuf, outN);
            outN = 0;
        }

        void Push(float mono)
        {
            acc += mono; accN++;
            phase += 1;
            if (phase >= step) { Put(acc / accN); acc = 0; accN = 0; phase -= step; }
        }

        void Loop()
        {
            while (running)
            {
                try { RunDevice(); }
                catch (Exception e) { State = "error: " + e.Message; Log.Write("loopback: " + e.Message); }
                if (running) wake.Wait(2000);
            }
        }

        static string Id(IMMDevice d)
        {
            if (d.GetId(out var p) < 0 || p == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(p) ?? ""; } finally { Marshal.FreeCoTaskMem(p); }
        }

        static string DefaultId(IMMDeviceEnumerator en)
        {
            if (en.GetDefaultAudioEndpoint(eRender, eConsole, out var d) < 0 || d == null) return "";
            try { return Id(d); } finally { Marshal.ReleaseComObject(d); }
        }

        static void Check(int hr, string what) { if (hr < 0) throw new Exception($"{what} (0x{hr:X8})"); }

        void RunDevice()
        {
            var en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true));
            IMMDevice dev = null;
            object clientObj = null, capObj = null;
            IntPtr fmt = IntPtr.Zero;
            try
            {
                if (en.GetDefaultAudioEndpoint(eRender, eConsole, out dev) < 0 || dev == null) { State = "no playback device"; dev = null; return; }
                string id = Id(dev);
                var iid = typeof(IAudioClient).GUID;
                Check(dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out clientObj), "activate");
                var client = (IAudioClient)clientObj;
                Check(client.GetMixFormat(out fmt), "mix format");
                int tag = (ushort)Marshal.ReadInt16(fmt, 0), channels = Marshal.ReadInt16(fmt, 2), rate = Marshal.ReadInt32(fmt, 4);
                int align = Marshal.ReadInt16(fmt, 12), bits = Marshal.ReadInt16(fmt, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    var sub = new byte[16];
                    Marshal.Copy(fmt + 24, sub, 0, 16);
                    isFloat = new Guid(sub) == FloatFormat;
                }
                if (!(isFloat && bits == 32) && bits != 16 && bits != 32) { State = $"unsupported format {bits} bit"; return; }
                Check(client.Initialize(SHARED, STREAMFLAGS_LOOPBACK, 10_000_000, 0, fmt, IntPtr.Zero), "initialize");
                var cid = typeof(IAudioCaptureClient).GUID;
                Check(client.GetService(ref cid, out capObj), "capture service");
                var cap = (IAudioCaptureClient)capObj;
                step = rate / (double)Mic.Rate; phase = 0; acc = 0; accN = 0;
                Check(client.Start(), "start");
                State = "running";
                Log.Write($"loopback running: {rate} Hz, {channels} ch, {(isFloat ? "float" : "pcm")} {bits} bit");

                float[] fbuf = Array.Empty<float>();
                short[] sbuf = Array.Empty<short>();
                int[] ibuf = Array.Empty<int>();
                var checkDev = Stopwatch.StartNew();
                try
                {
                    while (running)
                    {
                        wake.Wait(20);
                        while (running)
                        {
                            Check(cap.GetNextPacketSize(out int next), "packet size");
                            if (next == 0) break;
                            Check(cap.GetBuffer(out var data, out int frames, out int flags, out _, out _), "get buffer");
                            int total = frames * channels;
                            bool silent = (flags & BUFFER_SILENT) != 0;
                            bool sound = false;
                            if (silent) { for (int i = 0; i < frames; i++) Push(0); }
                            else if (isFloat)
                            {
                                if (fbuf.Length < total) fbuf = new float[total];
                                Marshal.Copy(data, fbuf, 0, total);
                                for (int i = 0; i < frames; i++)
                                {
                                    float m = 0;
                                    for (int c = 0; c < channels; c++) m += fbuf[i * channels + c];
                                    m /= channels;
                                    if (m > 0.0005f || m < -0.0005f) sound = true;
                                    Push(m);
                                }
                            }
                            else if (bits == 16)
                            {
                                if (sbuf.Length < total) sbuf = new short[total];
                                Marshal.Copy(data, sbuf, 0, total);
                                for (int i = 0; i < frames; i++)
                                {
                                    float m = 0;
                                    for (int c = 0; c < channels; c++) m += sbuf[i * channels + c] / 32768f;
                                    m /= channels;
                                    if (m > 0.0005f || m < -0.0005f) sound = true;
                                    Push(m);
                                }
                            }
                            else
                            {
                                if (ibuf.Length < total) ibuf = new int[total];
                                Marshal.Copy(data, ibuf, 0, total);
                                for (int i = 0; i < frames; i++)
                                {
                                    float m = 0;
                                    for (int c = 0; c < channels; c++) m += ibuf[i * channels + c] / 2147483648f;
                                    m /= channels;
                                    if (m > 0.0005f || m < -0.0005f) sound = true;
                                    Push(m);
                                }
                            }
                            cap.ReleaseBuffer(frames);
                            Flush();
                            LastPacket = Environment.TickCount64;
                            if (sound) LastSound = Environment.TickCount64;
                        }
                        if (checkDev.ElapsedMilliseconds > 1000)
                        {
                            checkDev.Restart();
                            var now = DefaultId(en);
                            if (now != id) { Log.Write("loopback: playback device changed, following it"); break; }
                        }
                    }
                }
                finally { try { client.Stop(); } catch { } }
            }
            finally
            {
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (capObj != null) Marshal.ReleaseComObject(capObj);
                if (clientObj != null) Marshal.ReleaseComObject(clientObj);
                if (dev != null) Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
                outN = 0;
                lock (readers) foreach (var r in readers) r.Clear();
            }
        }
    }
}
