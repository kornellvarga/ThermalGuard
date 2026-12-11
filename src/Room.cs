using System;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThermalGuard
{
    /// <summary>The real laptop for away detection: input idle time, screen, sound, keyboard light, webcam glances.</summary>
    sealed class Room : IRoom
    {
        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        [DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr inBuf, uint inLen, out uint outBuf, uint outLen);

        readonly Shades shades = new Shades();
        Process look, watch, pausing;
        DateTime lookStarted;
        readonly Settings s;

        public Room(Settings s) { this.s = s; }

        public double IdleSeconds
        {
            get
            {
                var i = new LASTINPUTINFO { cbSize = 8 };
                if (!GetLastInputInfo(ref i)) return 0;
                double idle = unchecked((uint)Environment.TickCount - i.dwTime) / 1000.0;
                return Math.Min(idle, shades.KeyIdleSeconds);   // keys the glass lock swallowed count as input too
            }
        }

        // Windows notes every app's webcam use here; an open session (start set, stop 0) means it is in use now.
        public bool CameraInUse
        {
            get
            {
                try
                {
                    using (var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam"))
                        return root != null && InUse(root, true);
                }
                catch { return false; }
            }
        }

        static bool InUse(RegistryKey key, bool top)
        {
            foreach (string name in key.GetSubKeyNames())
            {
                if (name.IndexOf("ThermalGuard", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // our own glances
                using (var k = key.OpenSubKey(name))
                {
                    if (k == null) continue;
                    if (top && name == "NonPackaged") { if (InUse(k, false)) return true; continue; }
                    object start = k.GetValue("LastUsedTimeStart"), stop = k.GetValue("LastUsedTimeStop");
                    if (start is long && stop is long && (long)start > 0 && (long)stop == 0) return true;
                }
            }
            return false;
        }

        public bool Looking { get { return look != null; } }

        /// <summary>
        /// Runs ThermalGuard.exe --look at low priority. The camera and its memory live only in that process; what it
        /// saw comes back as numbers only, one SEEN line on its stdout.
        /// </summary>
        public void StartLook(bool picture)
        {
            if (look != null) return;
            var psi = new ProcessStartInfo(Application.ExecutablePath, picture ? "--look --picture" : "--look")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            var said = new StringBuilder();
            var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (said) { if (said.Length < 1 << 20) said.AppendLine(e.Data); } };
            p.Start();
            p.BeginOutputReadLine();
            look = p;
            lookSaid = said;
            lookStarted = DateTime.Now;
            try { look.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }

        StringBuilder lookSaid;

        /// <summary>
        /// The finished glance's answer (Glance codes), what it saw and its picture (only when asked for, without a face;
        /// in memory only, the caller passes it on or drops it), or null while none has finished.
        /// </summary>
        public int? Collect(out Seen seen, out byte[] picture)
        {
            seen = null; picture = null;
            if (look == null) return null;
            int code;
            try
            {
                if (!look.HasExited)
                {
                    if ((DateTime.Now - lookStarted).TotalSeconds < 15) return null;
                    try { look.Kill(); look.WaitForExit(2000); } catch { }   // a stuck camera driver: give up on this one
                    code = Glance.Failed;
                }
                else
                {
                    look.WaitForExit();   // after HasExited: lets the last stdout lines arrive
                    code = look.ExitCode;
                    string said;
                    lock (lookSaid) { said = lookSaid.ToString(); lookSaid.Clear(); }
                    seen = Seen.Parse(said);
                    if (seen != null && seen.Code != code) seen = null;
                    if (seen != null && code == Glance.NoFace) picture = Seen.PictureIn(said);
                }
            }
            catch { code = Glance.Failed; }
            look.Dispose();
            look = null;
            lookSaid = null;
            return code;
        }

        // SystemExecutionState (16) carries ES_DISPLAY_REQUIRED (2) while an app keeps the screen on: a browser
        // playing a video (YouTube), a video player, a presentation. Music alone does not set it.
        public bool VideoPlaying
        {
            get { uint es; return CallNtPowerInformation(16, IntPtr.Zero, 0, out es, 4) == 0 && (es & 2) != 0; }
        }

        public void PauseMedia() { pausing = Helper("--media pause"); }

        public void ResumeMedia()
        {
            WaitForPause();
            var p = Helper("--media resume");
            if (p != null) p.Dispose();
        }

        // Let the pause finish first (it notes what it paused); it takes well under a second.
        void WaitForPause()
        {
            if (pausing == null) return;
            try { pausing.WaitForExit(3000); } catch { }
            pausing.Dispose();
            pausing = null;
        }

        static Process Helper(string args)
        {
            var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = false, CreateNoWindow = true });
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            return p;
        }

        public bool Watching { get { return watch != null; } }

        /// <summary>ThermalGuard.exe --watch: the camera stays open and checks twice a second until it sees a face.</summary>
        public void StartWatch()
        {
            if (watch != null || s.AwayWatchMinutes <= 0) return;
            var psi = new ProcessStartInfo(Application.ExecutablePath,
                "--watch " + s.AwayWatchMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + Process.GetCurrentProcess().Id)
                { UseShellExecute = false, CreateNoWindow = true };
            watch = Process.Start(psi);
            try { watch.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }

        public void StopWatch()
        {
            if (watch == null) return;
            try { if (!watch.HasExited) { watch.Kill(); watch.WaitForExit(2000); } } catch { }
            watch.Dispose();
            watch = null;
        }

        /// <summary>How the watch ended (Glance codes), or null while it is still watching.</summary>
        public int? CollectWatch()
        {
            if (watch == null) return null;
            int code;
            try { if (!watch.HasExited) return null; code = watch.ExitCode; }
            catch { code = Glance.Failed; }
            watch.Dispose();
            watch = null;
            return code;
        }

        // Black windows over every screen, not a real power-off: on this laptop (Modern Standby) switching the
        // screen off (SC_MONITORPOWER) puts the whole machine into standby, which can pause running work.
        // Black on the mini-LED panel lets its dimming zones go dark. With a glass lock PIN set, a tiny blurred
        // copy of each screen is kept first (in memory only) for the glass.
        public void ScreenOff()
        {
            if (shades.InSetup) shades.Close();
            if (!shades.Open && HasPin) try { shades.Capture(); } catch { }
            shades.Black();
        }

        public void ScreenOn() { shades.Close(); }

        public bool HasPin { get { return LockPin.Exists; } }

        // ES_CONTINUOUS | ES_SYSTEM_REQUIRED from the widget's UI thread, which lives as long as the widget does.
        public void KeepAwake(bool on) { SetThreadExecutionState(on ? 0x80000001u : 0x80000000u); }
        public void ArmLock() { shades.Arm(); }
        public void ShowLock() { shades.Glass(); }

        public Tries Tries { get { return shades.Tries; } }
        public void PhoneTried(bool right) { shades.PhoneTried(right); }
        public byte[] Backdrop() { return shades.Backdrop(); }

        /// <summary>The right PIN went in since the last call.</summary>
        public bool CollectUnlock() { return shades.CollectUnlock(); }

        /// <summary>Set or change the PIN on the glass. done gets a line for the log (null when cancelled).</summary>
        public void SetupPin(Action<string> done) { if (!shades.Open) shades.Setup(done); }

        public bool Muted { get { return Audio.Muted(); } }
        public void SetMuted(bool muted) { Audio.SetMuted(muted); }

        public int Backlight { get { return KeyboardLight.StoredLevel(); } }
        public void SetBacklight(int level) { KeyboardLight.Set(level); }
    }

    /// <summary>Mute of the default playback device (Core Audio).</summary>
    static class Audio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int flow, int mask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice { int Activate(ref Guid iid, int context, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            int RegisterControlChangeNotify(IntPtr p); int UnregisterControlChangeNotify(IntPtr p); int GetChannelCount(out int c);
            int SetMasterVolumeLevel(float l, ref Guid g); int SetMasterVolumeLevelScalar(float l, ref Guid g);
            int GetMasterVolumeLevel(out float l); int GetMasterVolumeLevelScalar(out float l);
            int SetChannelVolumeLevel(uint c, float l, ref Guid g); int SetChannelVolumeLevelScalar(uint c, float l, ref Guid g);
            int GetChannelVolumeLevel(uint c, out float l); int GetChannelVolumeLevelScalar(uint c, out float l);
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, ref Guid g);
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
        }

        static T Use<T>(Func<IAudioEndpointVolume, T> f)
        {
            object e = null, v = null; IMMDevice d = null;
            try
            {
                e = new MMDeviceEnumerator();
                Marshal.ThrowExceptionForHR(((IMMDeviceEnumerator)e).GetDefaultAudioEndpoint(0, 1, out d));   // render, multimedia
                var iid = typeof(IAudioEndpointVolume).GUID;
                Marshal.ThrowExceptionForHR(d.Activate(ref iid, 23, IntPtr.Zero, out v));
                return f((IAudioEndpointVolume)v);
            }
            finally
            {
                if (v != null) Marshal.ReleaseComObject(v);
                if (d != null) Marshal.ReleaseComObject(d);
                if (e != null) Marshal.ReleaseComObject(e);
            }
        }

        public static bool Muted() { return Use(v => { bool m; v.GetMute(out m); return m; }); }
        public static void SetMuted(bool muted) { Use(v => { var g = Guid.Empty; return v.SetMute(muted, ref g); }); }
    }

    /// <summary>
    /// ASUS keyboard backlight: HID feature report 5A BA C5 C4 level (0-3), the same one the ASUS hotkey service
    /// sends for Fn+F2/F3. The level it last set is kept in its registry key.
    /// </summary>
    static class KeyboardLight
    {
        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] static extern bool HidD_SetFeature(IntPtr h, byte[] b, int len);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr p);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, byte[] caps);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int req, IntPtr info);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int flags; public IntPtr reserved; }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFile(string n, uint a, uint s, IntPtr sec, uint d, uint f, IntPtr t);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        public static int StoredLevel()
        {
            var v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\ASUS\ASUS System Control Interface\AsusOptimization\ASUS Keyboard Hotkeys", "HidKeybdLightLevel", null);
            return v is int ? Math.Min(3, (int)v & 0x7F) : -1;
        }

        /// <summary>Sends the level to every ASUS keyboard interface that takes the report. True if one did.</summary>
        public static bool Set(int level)
        {
            bool any = false;
            Guid g; HidD_GetHidGuid(out g);
            IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);   // present, interfaces
            if (set == new IntPtr(-1)) return false;
            try
            {
                var d = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d); i++)
                {
                    int req;
                    SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    IntPtr buf = Marshal.AllocHGlobal(req);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(buf + 4);
                        if (path.IndexOf("vid_0b05&pid_19b6", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        any |= Send(path, level);
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return any;
        }

        static bool Send(string path, int level)
        {
            IntPtr h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) return false;
            try
            {
                IntPtr pre; int length = 0;
                if (HidD_GetPreparsedData(h, out pre)) { var caps = new byte[64]; HidP_GetCaps(pre, caps); length = BitConverter.ToUInt16(caps, 8); HidD_FreePreparsedData(pre); }
                if (length < 5) return false;
                var b = new byte[length];
                b[0] = 0x5A; b[1] = 0xBA; b[2] = 0xC5; b[3] = 0xC4; b[4] = (byte)Math.Max(0, Math.Min(3, level));
                return HidD_SetFeature(h, b, b.Length);
            }
            finally { CloseHandle(h); }
        }
    }
}
