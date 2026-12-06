using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ThermalGuard
{
    enum Level { Silent = 0, Performance = 1, Turbo = 2 }

    static class Levels
    {
        public static string Name(Level l) { return l == Level.Turbo ? "Turbo" : l == Level.Performance ? "Performance" : "Silent"; }

        // ASUS thermal policy values, as Armoury Crate writes them (its log: "SetThermalPolicy"):
        // Performance 0, Turbo 1, Silent 2.
        public static uint ToAsus(Level l) { return l == Level.Turbo ? 1u : l == Level.Silent ? 2u : 0u; }

        public static bool TryParse(string s, out Level l)
        {
            l = Level.Turbo;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim().ToLowerInvariant();
            if (s.StartsWith("t")) { l = Level.Turbo; return true; }
            if (s.StartsWith("p")) { l = Level.Performance; return true; }
            if (s.StartsWith("s")) { l = Level.Silent; return true; }
            return false;
        }
    }

    /// <summary>
    /// The ASUS System Control Interface driver (\\.\ATKACPI). The same calls Armoury Crate and G-Helper make:
    /// DSTS reads a device value, DEVS sets one. No admin rights needed.
    /// </summary>
    sealed class Asus : IDisposable
    {
        const uint DEVS = 0x53564544, DSTS = 0x53545344, IoctlCode = 0x0022240C;
        const uint ThermalPolicy = 0x00120075, CpuTemp = 0x00120094;
        const uint CpuFan = 0x00110013, GpuFan = 0x00110014, MidFan = 0x00110031;
        const uint GpuFanCurve = 0x00110025;   // 8 temperatures, then 8 speeds in %
        static readonly IntPtr Invalid = new IntPtr(-1);

        IntPtr handle = Invalid;
        readonly byte[] inBuf = new byte[16], outBuf = new byte[16];

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        public bool Ready { get { return handle != Invalid; } }

        bool Open()
        {
            if (Ready) return true;
            handle = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            return Ready;
        }

        static void Put(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }

        bool Call(uint method, uint device, uint value, out uint result)
        {
            result = 0;
            if (!Open()) return false;
            Put(inBuf, 0, method);
            Put(inBuf, 4, 8);          // argument length: device id + value
            Put(inBuf, 8, device);
            Put(inBuf, 12, value);
            Array.Clear(outBuf, 0, outBuf.Length);
            uint returned;
            if (!DeviceIoControl(handle, IoctlCode, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out returned, IntPtr.Zero))
            {
                Dispose();             // reopen on the next call (driver restarted, resume from sleep)
                return false;
            }
            result = BitConverter.ToUInt32(outBuf, 0);
            return true;
        }

        /// <summary>A device value, or -1. Bit 16 of the raw answer says the device exists.</summary>
        int Status(uint device)
        {
            uint r;
            if (!Call(DSTS, device, 0, out r)) return -1;
            if ((r & 0x10000) == 0 || r == 0xFFFFFFFE) return -1;
            return (int)(r & 0xFFFF);
        }

        public int CpuTemperature()
        {
            int t = Status(CpuTemp);
            return t > 0 && t < 130 ? t : -1;
        }

        /// <summary>Fan speed in rpm (the EC reports hundreds of rpm), or -1. which: 0 CPU, 1 GPU, 2 middle.</summary>
        public int FanRpm(int which)
        {
            int v = Status(which == 0 ? CpuFan : which == 1 ? GpuFan : MidFan);
            return v < 0 ? -1 : v * 100;
        }

        public bool ReadOnly;   // snapshot mode: never change the hardware

        public bool SetLevel(Level level)
        {
            if (ReadOnly) return true;
            uint r;
            return Call(DEVS, ThermalPolicy, Levels.ToAsus(level), out r) && r == 1;
        }

        bool WriteGpuCurve(byte[] curve)
        {
            if (!Open()) return false;
            var b = new byte[12 + 16];
            Put(b, 0, DEVS); Put(b, 4, 4 + 16); Put(b, 8, GpuFanCurve);
            Array.Copy(curve, 0, b, 12, 16);
            var o = new byte[16];
            uint returned;
            if (!DeviceIoControl(handle, IoctlCode, b, (uint)b.Length, o, 16, out returned, IntPtr.Zero)) { Dispose(); return false; }
            return BitConverter.ToUInt32(o, 0) == 1;
        }

        /// <summary>Holds the GPU fan at one speed (0 = stopped). A mode change can undo it: send it again after every SetLevel.</summary>
        public bool GpuFanAt(int percent)
        {
            if (ReadOnly) return true;
            byte p = (byte)Math.Max(0, Math.Min(100, percent));
            // Flat up to 90 degrees. The last point is the firmware's own way out if this program is gone and it gets that hot.
            return WriteGpuCurve(new byte[] { 30, 40, 50, 60, 70, 80, 90, 98, p, p, p, p, p, p, p, Math.Max(p, (byte)36) });
        }

        /// <summary>The GPU fan back on ASUS's own curve for this mode (the driver always reads back the stock curve, not ours).</summary>
        public bool GpuFanAuto(Level level)
        {
            if (ReadOnly) return true;
            uint first;
            uint which = level == Level.Silent ? 1u : level == Level.Turbo ? 2u : 0u;
            if (!Call(DSTS, GpuFanCurve, which, out first)) return false;
            var stock = (byte[])outBuf.Clone();
            bool sane = stock[7] >= 60 && stock[7] <= 110 && stock[15] >= 20 && stock[15] <= 100;
            if (!sane) stock = new byte[] { 50, 62, 66, 70, 74, 78, 82, 86, 1, 13, 20, 30, 36, 40, 48, 61 };   // this model's Performance curve
            return WriteGpuCurve(stock);
        }

        public void Dispose()
        {
            if (Ready) CloseHandle(handle);
            handle = Invalid;
        }
    }

    /// <summary>
    /// GPU temperature the way Task Manager reads it (D3DKMT adapter performance data). It does not wake a
    /// sleeping GPU the way nvidia-smi does; a sleeping GPU simply reads 0.
    /// </summary>
    static class GpuSensor
    {
        [StructLayout(LayoutKind.Sequential)] struct EnumAdapters2 { public uint Count; public IntPtr Adapters; }
        [StructLayout(LayoutKind.Sequential)] struct QueryInfo { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }

        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 e);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QueryInfo q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint adapter);

        const int MaxAdapters = 32, AdapterInfoSize = 20, PerfDataSize = 64;
        const int KmtAdapterPerfData = 62, TemperatureOffset = 56;   // D3DKMT_ADAPTER_PERFDATA.Temperature, deci-degrees
        static readonly IntPtr adapters = Marshal.AllocHGlobal(MaxAdapters * AdapterInfoSize);
        static readonly IntPtr perf = Marshal.AllocHGlobal(PerfDataSize);

        /// <summary>Hottest GPU in °C; 0 when asleep or unreadable.</summary>
        public static double Temperature()
        {
            var e = new EnumAdapters2 { Count = MaxAdapters, Adapters = adapters };
            if (D3DKMTEnumAdapters2(ref e) != 0) return 0;
            double best = 0;
            for (int i = 0; i < e.Count && i < MaxAdapters; i++)
            {
                uint h = (uint)Marshal.ReadInt32(adapters, i * AdapterInfoSize);
                for (int b = 0; b < PerfDataSize; b += 4) Marshal.WriteInt32(perf, b, 0);
                var q = new QueryInfo { Adapter = h, Type = KmtAdapterPerfData, Data = perf, Size = PerfDataSize };
                if (D3DKMTQueryAdapterInfo(ref q) == 0)
                {
                    double t = (uint)Marshal.ReadInt32(perf, TemperatureOffset) / 10.0;
                    if (t > best && t < 130) best = t;
                }
                D3DKMTCloseAdapter(ref h);
            }
            return best;
        }
    }

    /// <summary>
    /// Armoury Crate's own idea of the mode (set by Fn+F5 or its app). Its numbers differ from the driver's:
    /// 1 Silent, 2 Performance, 3 Turbo, 4 Manual. Armoury Crate does not notice our switches.
    /// </summary>
    static class ArmouryCrate
    {
        const string Key = @"SOFTWARE\ASUS\Armoury Crate Service\ThrottlePlugin\ROG ATKStatus";

        public static int Mode(bool onAc)
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(Key))
                {
                    object v = k == null ? null : k.GetValue(onAc ? "ThrottleModeOnAC" : "ThrottleModeOnDC");
                    return v is int ? (int)v : -1;
                }
            }
            catch { return -1; }
        }

        public static Level? ToLevel(int mode)
        {
            switch (mode)
            {
                case 1: return Level.Silent;
                case 2: return Level.Performance;
                case 3: case 4: return Level.Turbo;   // Manual runs on the Turbo policy
                default: return null;
            }
        }
    }
}
