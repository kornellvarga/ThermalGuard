using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Threading;

namespace ThermalGuard
{
    /// <summary>The step below Silent: a limit on the GPU's clock. Step 0 = full speed.</summary>
    interface IGpuSlow
    {
        bool Allowed { get; }       // the one-time admin Yes was given
        bool Failed { get; }        // the last request was refused, or the clock did not follow
        int Applied { get; }        // the step Windows confirmed, -1 = none yet
        void Set(int step);         // returns at once; also sends the same step again
        string TakeNote();          // a line for the log, once, or null
    }

    /// <summary>
    /// Limiting the GPU clock (nvidia-smi -lgc) needs admin rights, and the widget has none. One admin Yes sets up four
    /// scheduled tasks, one fixed nvidia-smi command each; the widget can only start them, not change them.
    /// </summary>
    sealed class GpuSlow : IGpuSlow
    {
        public static readonly int[] MHz = { 0, 1500, 1050, 600 };
        public static int Slowest { get { return MHz.Length - 1; } }
        public static string Name(int step) { return step == 0 ? "full speed" : MHz[step] + " MHz"; }

        const int Ready = 3, CreateOrUpdate = 6, ServiceAccount = 5;
        static string Smi { get { return Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"); } }
        static string TaskName(int step) { return step == 0 ? "GPU full speed" : "GPU " + MHz[step] + " MHz"; }
        static string Arguments(int step) { return step == 0 ? "-rgc" : "-lgc 210," + MHz[step]; }

        readonly string folder;
        readonly Func<double> clock;
        readonly object gate = new object();
        int wanted, applied = -1;
        bool asked, running, failed, allowed;
        string note;

        public GpuSlow() : this(@"\ThermalGuard", Clock) { }
        public GpuSlow(string folder, Func<double> clock) { this.folder = folder; this.clock = clock; }

        public bool Allowed { get { lock (gate) return allowed; } }
        public bool Failed { get { lock (gate) return failed; } }
        public int Applied { get { lock (gate) return applied; } }
        public string TakeNote() { lock (gate) { string n = note; note = null; return n; } }

        static dynamic Service()
        {
            dynamic t = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            t.Connect();
            return t;
        }

        /// <summary>Looks whether the tasks are there and may be opened.</summary>
        public bool Check()
        {
            bool ok = true;
            try
            {
                dynamic f = Service().GetFolder(folder);
                for (int i = 0; i <= Slowest; i++) f.GetTask(TaskName(i));
            }
            catch { ok = false; }
            lock (gate) allowed = ok;
            return ok;
        }

        public void Set(int step)
        {
            lock (gate)
            {
                wanted = step; asked = true;
                if (running) return;             // the worker takes the newest step next
                running = true;
            }
            new Thread(Work) { IsBackground = true }.Start();
        }

        void Work()
        {
            for (;;)
            {
                int step;
                lock (gate)
                {
                    if (!asked) { running = false; return; }
                    asked = false; step = wanted;
                }
                string problem = null;
                double now = 0;
                try
                {
                    problem = Start(step, true);
                    if (problem == null && step > 0)
                    {
                        Thread.Sleep(1500);
                        now = clock();
                        if (now > MHz[step] + 45) problem = "the clock is still " + now.ToString("0", CultureInfo.InvariantCulture) + " MHz";
                    }
                }
                catch (Exception e) { problem = e.Message; }
                lock (gate)
                {
                    failed = problem != null;
                    if (problem == null) applied = step;
                    note = problem != null ? "gpu " + Name(step) + " failed: " + problem
                        : "gpu " + Name(step) + " confirmed" + (now > 0 ? "; clock " + now.ToString("0", CultureInfo.InvariantCulture) + " MHz" : "");
                }
            }
        }

        /// <summary>Starts the task for a step; null = it worked, else what went wrong.</summary>
        string Start(int step, bool wait)
        {
            dynamic task = Service().GetFolder(folder).GetTask(TaskName(step));
            DateTime from = DateTime.Now.AddSeconds(-1);
            task.Run(null);
            if (!wait) return null;
            for (int i = 0; i < 75; i++)         // 15 s
            {
                Thread.Sleep(200);
                if ((int)task.State != Ready || (DateTime)task.LastRunTime < from) continue;
                int code = (int)task.LastTaskResult;
                return code == 0 ? null : "nvidia-smi answered " + code;
            }
            return "no answer within 15 s";
        }

        /// <summary>Closing: full speed again, without waiting for the answer.</summary>
        public void Release() { try { Start(0, false); } catch { } }

        /// <summary>The GPU's clock now in MHz (reading needs no admin rights), or 0.</summary>
        static double Clock()
        {
            var i = new ProcessStartInfo(Smi, "--query-gpu=clocks.gr --format=csv,noheader,nounits")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(i))
            {
                if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } return 0; }
                double v;
                return double.TryParse(p.StandardOutput.ReadLine(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
            }
        }

        public static string Sddl(string sid)
        {
            return "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;" + new SecurityIdentifier(sid).Value + ")";   // the user: read and start only
        }

        public static string TaskXml(int step)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>"
                + "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                + "<RegistrationInfo><Description>Thermal Guard: GPU clock, " + Name(step) + "</Description></RegistrationInfo>"
                + "<Principals><Principal id=\"A\"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>"
                + "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
                + "<ExecutionTimeLimit>PT1M</ExecutionTimeLimit><Priority>4</Priority></Settings>"
                + "<Actions Context=\"A\"><Exec><Command>" + Smi + "</Command><Arguments>" + Arguments(step) + "</Arguments></Exec></Actions></Task>";
        }

        /// <summary>Runs as admin, once: --gpu-slowdown allow SID, or remove. Exit code 0 = done.</summary>
        public static int Setup(string verb, string sid)
        {
            const string name = "ThermalGuard";
            try
            {
                dynamic root = Service().GetFolder(@"\");
                dynamic f = null;
                try { f = root.GetFolder(name); } catch { }
                if (verb == "remove")
                {
                    if (f == null) return 0;
                    f.GetTask(TaskName(0)).Run(null);       // full speed before the way back is gone
                    Thread.Sleep(3000);
                    for (int i = 0; i <= Slowest; i++) try { f.DeleteTask(TaskName(i), 0); } catch { }
                    root.DeleteFolder(name, 0);
                    return 0;
                }
                if (verb != "allow") return 2;
                string sddl = Sddl(sid);
                if (!File.Exists(Smi)) return 3;
                if (f == null) f = root.CreateFolder(name, sddl); else f.SetSecurityDescriptor(sddl, 0);
                for (int i = 0; i <= Slowest; i++)
                    f.RegisterTask(TaskName(i), TaskXml(i), CreateOrUpdate, "SYSTEM", null, ServiceAccount, sddl);
                return 0;
            }
            catch (Exception e) { Program.Crash(e); return 1; }
        }
    }
}
