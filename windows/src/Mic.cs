using System.Runtime.InteropServices;

namespace Jarvis
{
    /// <summary>
    /// Microphone through winmm waveIn: 16 kHz mono 16-bit, 80 ms frames (1280 samples), read on its own thread.
    /// Windows' own speech recognizer gave "Unknown" with no text in this unpackaged app, so Jarvis records the audio
    /// itself and the server (Whisper) turns it into words, as on Android.
    /// </summary>
    sealed class Mic : IDisposable
    {
        public const int Rate = 16000, Frame = 1280;
        const int Buffers = 6;
        const uint WAVE_MAPPER = 0xFFFFFFFF, CALLBACK_EVENT = 0x50000, WHDR_DONE = 1;

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct WaveFormat { public ushort Tag, Channels; public uint Rate, AvgBytes; public ushort Align, Bits, Size; }

        [StructLayout(LayoutKind.Sequential)]
        struct WaveHdr { public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }

        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, uint dev, ref WaveFormat fmt, IntPtr cb, IntPtr inst, uint flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

        static readonly int HdrSize = Marshal.SizeOf<WaveHdr>();
        IntPtr handle;
        readonly IntPtr[] hdrs = new IntPtr[Buffers];
        readonly AutoResetEvent ready = new AutoResetEvent(false);
        volatile bool running;
        Thread thread;

        /// <summary>One 80 ms frame, on the mic thread.</summary>
        public event Action<short[]> FrameRead;
        public event Action<string> Failed;

        public void Start()
        {
            var fmt = new WaveFormat { Tag = 1, Channels = 1, Rate = Rate, AvgBytes = Rate * 2, Align = 2, Bits = 16, Size = 0 };
            int r = waveInOpen(out handle, WAVE_MAPPER, ref fmt, ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
            if (r != 0) throw new ActionError(r == 4 ? "the microphone is in use or blocked (Windows Settings > Privacy > Microphone)" : $"no microphone (waveIn error {r})");
            for (int i = 0; i < Buffers; i++)
            {
                var h = new WaveHdr { Data = Marshal.AllocHGlobal(Frame * 2), Length = Frame * 2 };
                hdrs[i] = Marshal.AllocHGlobal(HdrSize);
                Marshal.StructureToPtr(h, hdrs[i], false);
                waveInPrepareHeader(handle, hdrs[i], HdrSize);
                waveInAddBuffer(handle, hdrs[i], HdrSize);
            }
            running = true;
            waveInStart(handle);
            thread = new Thread(Loop) { IsBackground = true, Name = "jarvis-mic" };
            thread.Start();
        }

        void Loop()
        {
            int next = 0;
            try
            {
                while (running)
                {
                    ready.WaitOne(200);
                    while (running)
                    {
                        var h = Marshal.PtrToStructure<WaveHdr>(hdrs[next]);
                        if ((h.Flags & WHDR_DONE) == 0) break;
                        var pcm = new short[h.Recorded / 2];
                        Marshal.Copy(h.Data, pcm, 0, pcm.Length);
                        waveInAddBuffer(handle, hdrs[next], HdrSize);
                        next = (next + 1) % Buffers;
                        if (pcm.Length > 0) FrameRead?.Invoke(pcm);
                    }
                }
            }
            catch (Exception e) { Log.Write("mic: " + e.Message); if (running) Failed?.Invoke(e.Message); }
        }

        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            running = false;
            ready.Set();
            try { thread?.Join(500); } catch { }
            waveInReset(handle);
            foreach (var p in hdrs)
            {
                if (p == IntPtr.Zero) continue;
                waveInUnprepareHeader(handle, p, HdrSize);
                Marshal.FreeHGlobal(Marshal.PtrToStructure<WaveHdr>(p).Data);
                Marshal.FreeHGlobal(p);
            }
            waveInClose(handle);
            handle = IntPtr.Zero;
        }

        public static double Rms(short[] pcm)
        {
            double sq = 0;
            foreach (var v in pcm) sq += (double)v * v;
            return pcm.Length == 0 ? 0 : Math.Sqrt(sq / pcm.Length);
        }

        public static byte[] Wav(IReadOnlyList<short> pcm)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            int bytes = pcm.Count * 2;
            w.Write("RIFF"u8.ToArray()); w.Write(36 + bytes); w.Write("WAVEfmt "u8.ToArray());
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8.ToArray()); w.Write(bytes);
            foreach (var v in pcm) w.Write(v);
            w.Flush();
            return ms.ToArray();
        }

        /// <summary>
        /// One spoken turn for the page (listen.record): waits for speech up to waitMs, stops after ~1 s of quiet
        /// or 15 s, keeps 0.4 s from before the first word. Null when nobody spoke.
        /// </summary>
        public static async Task<byte[]> RecordTurn(int waitMs, CancellationToken stop)
        {
            var done = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pre = new Queue<short[]>();
            var got = new List<short>();
            double noise = 0; int frames = 0, quiet = 0; bool speaking = false;
            using var mic = new Mic();
            mic.Failed += e => done.TrySetException(new ActionError(e));
            mic.FrameRead += pcm =>
            {
                frames++;
                double rms = Rms(pcm);
                if (frames <= 4) { noise = Math.Max(noise, rms); pre.Enqueue(pcm); return; }
                double start = Math.Max(380, noise * 2);
                if (!speaking)
                {
                    pre.Enqueue(pcm); while (pre.Count > 5) pre.Dequeue();
                    if (rms >= start) { speaking = true; foreach (var p in pre) got.AddRange(p); }
                    else if (frames * 80 > waitMs) done.TrySetResult(null);
                    return;
                }
                got.AddRange(pcm);
                quiet = rms < start * 0.7 ? quiet + 1 : 0;
                if (quiet >= 13 || got.Count >= Rate * 15) done.TrySetResult(Wav(got));
            };
            mic.Start();
            using (stop.Register(() => done.TrySetResult(speaking ? Wav(got) : null)))
                return await done.Task;
        }
    }
}
