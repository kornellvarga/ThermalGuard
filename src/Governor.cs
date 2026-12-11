using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace ThermalGuard
{
    /// <summary>
    /// Picks the ASUS mode from the temperatures. Turbo runs while it is safe; a Turbo budget stops long hot
    /// Turbo runs (the crashes came after 55 and 110 minutes of Turbo); GPU limits step down at once.
    /// </summary>
    sealed class Governor
    {
        readonly Settings s;
        readonly Asus asus;
        readonly IGpuSlow slow;              // null: no step below Silent

        public Level Current { get; private set; }
        public bool OnBattery { get; private set; }
        public int Cpu = -1;                 // latest readings
        public double Gpu;
        public int FanCpu = -1, FanGpu = -1, FanMid = -1;
        public double BudgetUsed;            // seconds of hot Turbo in the bucket
        public string LastSwitch = "";
        public DateTime LastSwitchTime;
        public string Error = "";

        double cpu8, cpu30, cpu60, gpu8, gpu30;
        bool primed, gpuAwake;

        /// <summary>The speed the GPU fan is held at now, in % (0 = stopped), or -1: automatic.</summary>
        public int FanHeld { get; private set; } = -1;
        bool fanTouched;                     // we wrote a curve: after a mode change write the right one again
        double sinceFan;
        double sinceDown, calm, sinceAssert = 0;
        double gpuCalm, sinceSlow;

        public Governor(Settings settings, Asus asus, IGpuSlow slow = null) { s = settings; this.asus = asus; this.slow = slow; }

        /// <summary>
        /// The GPU fan reads 0 rpm while the GPU is warm: switched off on purpose, or a fan that does not start. The
        /// heat it would carry stays in the laptop, which cut its own power three times this way (7 Dec, 11 Dec twice,
        /// all at GPU 81-87 with this fan still). Then no Turbo, and the lower Still limits.
        /// </summary>
        public bool FanStill { get; private set; }
        double stillFor, turningFor, coolFor, wontStartFor, hotStillFor;
        bool toldWontStart, toldHot;
        readonly System.Collections.Generic.Queue<string> alerts = new System.Collections.Generic.Queue<string>();

        /// <summary>The next thing to say on the Bead, once, or null.</summary>
        public string TakeAlert() { return alerts.Count > 0 ? alerts.Dequeue() : null; }

        double StepDownGpu { get { return FanStill ? s.StillStepDownGpu : s.StepDownGpu; } }
        double EmergencyGpu { get { return FanStill ? s.StillEmergencyGpu : s.EmergencyGpu; } }
        double CalmGpu { get { return FanStill ? s.StillCalmGpu : s.CalmGpu; } }

        /// <summary>Follows the GPU fan's rpm: still after 20 s at 0 with the GPU warm, turning again after 10 s.</summary>
        void WatchFan(double dt)
        {
            bool still = FanGpu == 0 || (FanGpu < 0 && s.GpuFan == 0);   // no reading: trust the setting
            if (still) { stillFor += dt; turningFor = 0; }
            else if (FanGpu > 0) { turningFor += dt; stillFor = 0; }
            bool warm = gpuAwake && gpu30 >= s.StillGpu;
            coolFor = !gpuAwake || gpu30 <= s.StillGpu - 5 ? coolFor + dt : 0;
            if (!FanStill && stillFor >= 20 && warm)
            {
                FanStill = true;
                Log.Event(this, "gpu fan still (" + (s.GpuFan == 0 ? "off" : "not turning") + ", GPU " + gpu30.ToString("0")
                    + "°): no Turbo, GPU limits " + s.StillStepDownGpu.ToString("0") + "/" + s.StillEmergencyGpu.ToString("0"));
            }
            else if (FanStill && (turningFor >= 10 || coolFor >= 60))
            {
                FanStill = false;
                Log.Event(this, turningFor >= 10 ? "gpu fan turning: usual limits" : "gpu cool: usual limits");
            }
            if (turningFor >= 10) toldWontStart = false;

            // A fan that should turn and does not: said once, until it turns again.
            wontStartFor = FanStill && s.GpuFan != 0 && gpu30 >= 70 ? wontStartFor + dt : 0;
            if (wontStartFor >= 60 && !toldWontStart)
            {
                toldWontStart = true;
                Say("The GPU fan does not start: GPU " + gpu30.ToString("0") + "°, fan 0 rpm"
                    + (s.GpuFan > 0 ? " though held at " + s.GpuFan + " %" : " on Auto")
                    + ". I keep the GPU under the lower limits (no Turbo, Silent from " + s.StillStepDownGpu.ToString("0")
                    + "°) until it turns.");
            }

            // Still too hot with nothing left to lower: the laptop may cut its power. Said once per hot spell.
            bool nothingLeft = Current == Level.Silent && (!SlowOn || Slow == GpuSlow.Slowest);
            hotStillFor = FanStill && nothingLeft && gpu8 >= s.StillEmergencyGpu ? hotStillFor + dt : 0;
            if (hotStillFor >= 60 && !toldHot)
            {
                toldHot = true;
                Say("GPU " + gpu8.ToString("0") + "° with its fan still, already in Silent"
                    + (SlowOn ? " at the slowest clock" : " (the GPU slowdown is not allowed yet)")
                    + ". The PC may switch itself off: pause the GPU job, or let the fan run.");
            }
            if (!FanStill || gpu30 <= s.StillCalmGpu) toldHot = false;
        }

        void Say(string text)
        {
            alerts.Enqueue(text);
            Log.Event(this, "bead: " + text);
        }

        /// <summary>The GPU clock step wanted now: 0 full speed, up to GpuSlow.Slowest.</summary>
        public int Slow { get; private set; }
        /// <summary>Windows confirmed the step, so it can be shown as a fact.</summary>
        public bool SlowConfirmed { get { return slow != null && slow.Applied == Slow && !slow.Failed; } }
        bool SlowOn { get { return slow != null && s.GpuSlowdown && slow.Allowed; } }

        void SetSlow(int step, string reason, bool down)
        {
            Slow = step;
            slow.Set(step);
            sinceSlow = 0;
            calm = gpuCalm = 0;
            if (down) sinceDown = 0;
            LastSwitchTime = DateTime.Now;
            LastSwitch = "GPU " + (step == 0 ? "at full speed" : (down ? "slowed to " : "back up to ") + GpuSlow.Name(step)) + " · " + reason;
            Log.Event(this, "gpu -> " + GpuSlow.Name(step) + " (" + reason + ")");
        }

        /// <summary>Full speed, sent even when nothing is slowed: a widget that ended suddenly may have left a limit behind.</summary>
        public void ClearSlow()
        {
            if (slow == null || !slow.Allowed) return;
            Slow = 0;
            slow.Set(0);
            sinceSlow = 0;
        }

        /// <summary>Reports what Windows answered, and asks again every 30 s after a refusal.</summary>
        void KeepSlow()
        {
            if (slow == null || !slow.Allowed) return;
            string note = slow.TakeNote();
            if (note != null) Log.Event(this, note);
            if (!s.GpuSlowdown && Slow > 0) SetSlow(0, "switched off", false);
            if (!slow.Failed) return;
            Error = "The GPU slowdown did not work";
            if (sinceSlow >= 30) { slow.Set(Slow); sinceSlow = 0; }
        }

        public double BudgetSeconds { get { return s.BudgetMinutes * 60; } }
        public double Hottest { get { return Math.Max(Cpu, Gpu); } }

        public Level Top
        {
            get { return OnBattery && s.Ceiling > Level.Performance ? Level.Performance : s.Ceiling; }
        }

        /// <summary>Minutes until Turbo is allowed again, or 0.</summary>
        public double TurboWaitMinutes
        {
            get
            {
                double over = BudgetUsed - BudgetSeconds * s.BudgetResumeShare;
                if (over <= 0) return 0;
                double rate = Current == Level.Turbo ? 1 : s.BudgetRecoverySpeed;
                return over / rate / 60;
            }
        }

        public void Start(Level level, bool onBattery, bool afterCut = false)
        {
            OnBattery = onBattery;
            if (afterCut) { level = Level.Silent; BudgetUsed = BudgetSeconds; }   // the laptop just cut out: cool down first
            Current = level;
            asus.SetLevel(level);
            ClearSlow();
            sinceDown = s.StepUpDelaySeconds;
            LastSwitchTime = DateTime.Now;
            LastSwitch = "started in " + Levels.Name(level);
            Log.Event(this, "start " + Levels.Name(level) + (afterCut ? " (after a sudden end)" : ""));
        }

        /// <summary>Fn+F5 or the Armoury Crate app changed the mode: it is applied already, and it becomes the new max.</summary>
        public void Adopt(Level level)
        {
            Level from = Current;
            Current = level;
            s.Ceiling = level;
            calm = 0;
            sinceAssert = 0;
            LastSwitchTime = DateTime.Now;
            LastSwitch = Levels.Name(from) + " → " + Levels.Name(level) + " · Fn+F5, new max";
            Log.Event(this, "fn+f5 " + Levels.Name(level));
        }

        public void Reassert() { asus.SetLevel(Current); HoldFan(); if (Slow > 0) slow.Set(Slow); sinceAssert = 0; }

        /// <summary>After a mode change: the fan setting again, or ASUS's curve for the new mode.</summary>
        void HoldFan()
        {
            if (!fanTouched) return;
            sinceFan = 0;
            if (!(FanHeld >= 0 ? asus.GpuFanAt(FanHeld) : asus.GpuFanAuto(Current))) Error = "The ASUS driver refused the GPU fan speed";
        }

        /// <summary>The GPU fan back to automatic (chosen, no temperature, closing).</summary>
        public void ReleaseFan(string why)
        {
            if (FanHeld < 0) return;
            if (!asus.GpuFanAuto(Current)) { Error = "The ASUS driver refused the GPU fan speed"; return; }   // again next tick
            FanHeld = -1;
            Log.Event(this, "gpu fan automatic (" + why + ")");
        }

        /// <summary>Puts the GPU fan setting in force, in every mode. The heat rules switch modes as always.</summary>
        public void ApplyFan()
        {
            if (s.GpuFan < 0) { ReleaseFan("chosen"); return; }
            if (FanHeld != s.GpuFan)
            {
                if (!asus.GpuFanAt(s.GpuFan)) { Error = "The ASUS driver refused the GPU fan speed"; return; }
                FanHeld = s.GpuFan;
                fanTouched = true;
                sinceFan = 0;
                Log.Event(this, FanHeld == 0 ? "gpu fan off" : "gpu fan held at " + FanHeld + " %");
            }
            else if (FanHeld == 0 && FanGpu > 0 && sinceFan >= 60) HoldFan();   // something put the curve back (Armoury Crate, Fn+F5)
        }

        /// <summary>Snapshot mode only: show a state without reaching it.</summary>
        public void Pretend(Level level, double budgetSeconds) { Current = level; BudgetUsed = budgetSeconds; }

        static double Ema(double prev, double x, double dt, double tau) { return prev + (x - prev) * (1 - Math.Exp(-dt / tau)); }

        public void Tick(double dt, bool onBattery)
        {
            FanCpu = asus.FanRpm(0); FanGpu = asus.FanRpm(1); FanMid = asus.FanRpm(2);
            Feed(dt, onBattery, asus.CpuTemperature(), ReadGpu());
        }

        /// <summary>One decision step from given readings (Tick reads the hardware; the self-test feeds made-up heat).</summary>
        public void Feed(double dt, bool onBattery, int cpu, double gpu)
        {
            OnBattery = onBattery;
            Cpu = cpu;
            Gpu = gpu;

            if (Cpu <= 0)
            {
                Error = asus.Ready ? "No CPU temperature from the ASUS driver" : "ASUS driver not reachable";
                ReleaseFan("no temperature");
                return;                         // never switch blind
            }
            Error = "";
            if (!primed) { cpu8 = cpu30 = cpu60 = Cpu; primed = true; }
            else { cpu8 = Ema(cpu8, Cpu, dt, 8); cpu30 = Ema(cpu30, Cpu, dt, 30); cpu60 = Ema(cpu60, Cpu, dt, 60); }
            if (Gpu > 0)
            {
                if (!gpuAwake) { gpu8 = gpu30 = Gpu; gpuAwake = true; }
                else { gpu8 = Ema(gpu8, Gpu, dt, 8); gpu30 = Ema(gpu30, Gpu, dt, 30); }
            }
            else { gpuAwake = false; gpu8 = gpu30 = 0; }   // asleep GPU makes no heat

            // Turbo budget: fills while Turbo runs hot or the GPU is hot in any mode (the heat stays in the laptop),
            // holds while only the CPU is hot in a lower mode, drains while it is cool.
            bool gpuHot = gpu30 >= s.HotGpu, cpuHot = cpu30 >= s.HotCpu;
            if (gpuHot || (cpuHot && Current == Level.Turbo)) BudgetUsed += dt;
            else if (!cpuHot) BudgetUsed -= dt * (Current == Level.Turbo ? 1 : s.BudgetRecoverySpeed);
            BudgetUsed = Math.Max(0, Math.Min(BudgetSeconds, BudgetUsed));
            sinceDown += dt;
            sinceAssert += dt;
            sinceFan += dt;
            sinceSlow += dt;
            ApplyFan();
            KeepSlow();
            WatchFan(dt);

            Level top = Top;
            bool stillCaps = FanStill && top > Level.Performance;
            if (stillCaps) top = Level.Performance;
            if (gpu8 >= EmergencyGpu && Current != Level.Silent)
            {
                Switch(Level.Silent, "GPU " + gpu8.ToString("0") + "°, emergency" + (FanStill ? ", fan still" : ""), true);
                return;
            }
            if (gpu8 >= EmergencyGpu && SlowOn && Slow < GpuSlow.Slowest)
            {
                SetSlow(GpuSlow.Slowest, "GPU " + gpu8.ToString("0") + "°, emergency" + (FanStill ? ", fan still" : ""), true);
                return;
            }
            if (Current > top)
            {
                Switch(top, OnBattery ? "on battery" : stillCaps ? "GPU fan still" : "max lowered", false);
                return;
            }
            if (Current == Level.Turbo && BudgetUsed >= BudgetSeconds)
            {
                Switch(Level.Performance, "Turbo ran hot " + s.BudgetMinutes.ToString("0") + " min", true);
                return;
            }
            bool gpuHigh = gpu30 >= StepDownGpu;
            bool cpuHigh = Current != Level.Turbo && cpu60 >= s.StepDownCpu;
            if ((gpuHigh || cpuHigh) && Current > Level.Silent)
            {
                calm = 0;
                if (sinceDown >= 30)    // give the last step half a minute to work
                    Switch(Current - 1, gpuHigh ? "GPU " + gpu30.ToString("0") + "°" : "CPU " + cpu60.ToString("0") + "°", true);
                return;
            }
            if (gpuHigh && SlowOn && Slow < GpuSlow.Slowest && sinceDown >= 30)   // already Silent: slow the GPU itself
            {
                SetSlow(Slow + 1, "GPU " + gpu30.ToString("0") + "°", true);
                return;
            }
            gpuCalm = gpu30 <= CalmGpu ? gpuCalm + dt : 0;
            if (Slow > 0 && gpuCalm >= s.CalmSeconds && sinceDown >= s.StepUpDelaySeconds)
            {
                SetSlow(Slow - 1, "cool again", false);
                return;
            }
            bool calmNow = cpu60 <= s.CalmCpu && gpu30 <= CalmGpu;
            calm = calmNow ? calm + dt : 0;
            if (Slow == 0 && Current < top && calm >= s.CalmSeconds && sinceDown >= s.StepUpDelaySeconds)
            {
                Level next = Current + 1;
                if (next != Level.Turbo || (cpu60 <= s.TurboCalmCpu && BudgetUsed <= BudgetSeconds * s.BudgetResumeShare))
                {
                    Switch(next, "cool again", false);
                    calm = 0;
                    return;
                }
            }
            // Armoury Crate re-applies its own mode after sleep or a power change; keep ours in force.
            if (sinceAssert >= 300) Reassert();
        }

        static double ReadGpu() { try { return GpuSensor.Temperature(); } catch { return 0; } }

        void Switch(Level to, string reason, bool down)
        {
            Level from = Current;
            if (!asus.SetLevel(to))
            {
                Error = "The ASUS driver refused " + Levels.Name(to);
                return;                                  // try again next tick
            }
            Current = to;
            HoldFan();
            sinceAssert = 0;
            if (down) sinceDown = 0;
            LastSwitchTime = DateTime.Now;
            LastSwitch = Levels.Name(from) + " → " + Levels.Name(to) + " · " + reason;
            Log.Event(this, Levels.Name(from) + " -> " + Levels.Name(to) + " (" + reason + ")");
        }
    }

    /// <summary>
    /// A CSV row every 5 seconds, written straight through to disk, so the last minutes before a sudden
    /// shutdown survive it. Kept 14 days in %LOCALAPPDATA%\ThermalGuard\logs.
    /// </summary>
    static class Log
    {
        public static string Folder { get { return Path.Combine(Settings.Folder, "logs"); } }
        static DateTime lastRow = DateTime.MinValue;
        public static bool Enabled = true;

        public static void Prune()
        {
            try
            {
                if (!Enabled) return;
                if (!Directory.Exists(Folder)) return;
                foreach (string f in Directory.GetFiles(Folder, "*.csv"))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)) File.Delete(f);
            }
            catch { }
        }

        public static void Row(Governor g)
        {
            if ((DateTime.Now - lastRow).TotalSeconds < 4.5) return;
            Write(g, "");
        }

        public static void Event(Governor g, string what) { Write(g, what); }

        static void Write(Governor g, string evt)
        {
            try
            {
                if (!Enabled) return;
                lastRow = DateTime.Now;
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, DateTime.Now.ToString("yyyy-MM-dd") + ".csv");
                bool fresh = !File.Exists(path);
                var ci = CultureInfo.InvariantCulture;
                var b = new StringBuilder();
                if (fresh) b.Append("time,cpu,gpu,fan_cpu,fan_gpu,fan_mid,mode,max,battery,turbo_budget_min,event\r\n");
                b.Append(DateTime.Now.ToString("HH:mm:ss", ci)).Append(',')
                 .Append(g.Cpu).Append(',')
                 .Append(g.Gpu.ToString("0.0", ci)).Append(',')
                 .Append(g.FanCpu).Append(',').Append(g.FanGpu).Append(',').Append(g.FanMid).Append(',')
                 .Append(Levels.Name(g.Current)).Append(',')
                 .Append(Levels.Name(g.Top)).Append(',')
                 .Append(g.OnBattery ? "1" : "0").Append(',')
                 .Append((g.BudgetUsed / 60).ToString("0.0", ci)).Append(',')
                 .Append(evt.Replace(',', ';')).Append("\r\n");
                byte[] bytes = Encoding.UTF8.GetBytes(b.ToString());
                using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough))
                    fs.Write(bytes, 0, bytes.Length);
            }
            catch { }
        }
    }
}
