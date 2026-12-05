using System.Runtime.InteropServices;

namespace Jarvis
{
    /// <summary>Master volume of the default playback device, through Core Audio (IAudioEndpointVolume), no NuGet.</summary>
    static class Audio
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
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
            [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
            [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        const int eRender = 0, eMultimedia = 1, CLSCTX_ALL = 23;

        static T With<T>(Func<IAudioEndpointVolume, T> f)
        {
            var en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true));
            IMMDevice dev = null;
            object o = null;
            try
            {
                Check(en.GetDefaultAudioEndpoint(eRender, eMultimedia, out dev), "no playback device");
                var iid = typeof(IAudioEndpointVolume).GUID;
                Check(dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o), "volume control unavailable");
                return f((IAudioEndpointVolume)o);
            }
            finally
            {
                if (o != null) Marshal.ReleaseComObject(o);
                if (dev != null) Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
            }
        }

        static void Check(int hr, string what) { if (hr < 0) throw new ActionError($"{what} (0x{hr:X8})"); }

        /// <summary>Current level 0-100 (0 while muted).</summary>
        public static int Get() => With(v =>
        {
            Check(v.GetMasterVolumeLevelScalar(out var l), "volume read failed");
            v.GetMute(out var muted);
            return muted ? 0 : (int)Math.Round(l * 100);
        });

        public static int Set(int level)
        {
            level = Math.Clamp(level, 0, 100);
            return With(v =>
            {
                var ctx = Guid.Empty;
                Check(v.SetMasterVolumeLevelScalar(level / 100f, ref ctx), "volume change failed");
                v.SetMute(level == 0, ref ctx);
                return level;
            });
        }

        public static int Change(int delta)
        {
            int now = With(v => { v.GetMasterVolumeLevelScalar(out var l); return (int)Math.Round(l * 100); });
            return Set(now + delta);
        }
    }
}
