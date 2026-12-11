using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ThermalGuard
{
    /// <summary>What happens to a video playing when you leave.</summary>
    enum VideoAway { Pause, Muted, Sound, StayOn }

    /// <summary>Widget state and the switching rules, kept in %LOCALAPPDATA%\ThermalGuard\settings.ini.</summary>
    sealed class Settings
    {
        // Widget
        public int X = int.MinValue, Y = int.MinValue;
        public bool TopMost = true;
        public Level Ceiling = Level.Turbo;
        public double DoorPort = 8296;            // the phone's way in, on 127.0.0.1 only; 0 = closed

        // Turbo budget: Turbo may run hot this long in one go, then Performance until the budget has recovered.
        public double BudgetMinutes = 20;
        public double BudgetResumeShare = 0.25;
        public double BudgetRecoverySpeed = 1;
        public double HotCpu = 93, HotGpu = 80;

        // Temperature limits
        public double StepDownGpu = 82;      // 30 s average: one mode down
        public double EmergencyGpu = 90;     // 8 s average: Silent at once
        public double StepDownCpu = 99;      // 60 s average, outside Turbo: one mode down
        public double CalmCpu = 95, CalmGpu = 75, CalmSeconds = 120;
        public double TurboCalmCpu = 88;     // and into Turbo only with the CPU this cool
        public double StepUpDelaySeconds = 120;
        public bool GpuSlowdown = true;      // below Silent: limit the GPU clock (works once allowed, see GpuSlow)

        // GPU fan: -1 automatic, 0 off, else held at this % (a failing fan, or one that is too loud).
        public int GpuFan = -1;

        // GPU fan still (off, or not starting) while the GPU is at least StillGpu: no Turbo, and these GPU limits instead.
        public double StillGpu = 60, StillStepDownGpu = 72, StillEmergencyGpu = 80, StillCalmGpu = 65;

        // Away detection: screen, sound and keyboard light off while nobody is at the laptop.
        public bool PresenceOn = true;
        public double AwayIdleSeconds = 10;       // no input this long before the first glance
        public double AwayLookSeconds = 10;       // then a glance this often
        public double AwayMisses = 1;             // glances in a row without a face = away
        public double AwayWatchMinutes = 30;      // once away, the camera watches for your return this long
        public VideoAway AwayVideo = VideoAway.Pause;

        // The away check's judges and lessons.
        public bool AwayTeach;                     // ask on the bead before switching the screen off; answers teach it
        public bool AwayTeachPicture = true;       // teach mode also shows the bead the glance the question is about
        public double AwayBodyBar = 0.6;           // a person score at or above this keeps you here without a face
        public double AwayBodyMaxMinutes = 15;     // ... but only this long after your last input or face
        public double AwayExampleMaxMinutes = 3;   // a kept "here" example alone keeps you here this long
        public double QuickReturnSeconds = 10;     // back this soon after a switch-off = it was wrong: kept as "here"
        public double LongAwayMinutes = 5;         // away this long = it was right: kept as "empty"
        public double AwayTeachAskSeconds = 20;    // how long the bead question waits before acting as before
        public string BeadHost = "http://127.0.0.1:8291";
        public string BeadKeyFile = "";

        /// <summary>teach\ beside bin\ (the repository folder): kept examples and glance logs. THERMALGUARD_TEACH overrides it.</summary>
        public static string TeachFolder
        {
            get
            {
                string env = Environment.GetEnvironmentVariable("THERMALGUARD_TEACH");
                if (!string.IsNullOrEmpty(env)) return env;
                return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath), "..", "teach"));
            }
        }

        // Glass lock: away this long, and coming back shows the glass with your PIN pad (needs a PIN set).
        public bool LockOn = true;
        public double LockAfterSeconds = 20;

        public static string Folder
        {
            get
            {
                string test = Environment.GetEnvironmentVariable("THERMALGUARD_FOLDER");   // tests only (--lock-demo)
                return string.IsNullOrEmpty(test) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThermalGuard") : test;
            }
        }
        public static string FilePath { get { return Path.Combine(Folder, "settings.ini"); } }
        /// <summary>There while the widget runs; still there at the next start = the laptop (or the widget) ended suddenly.</summary>
        public static string RunningFile { get { return Path.Combine(Folder, "running"); } }
        public static string PausedMediaFile { get { return Path.Combine(Folder, "paused-media.txt"); } }

        public DateTime LoadedStamp;
        public bool FirstRun;

        public static Settings Load(bool createIfMissing)
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath))
                {
                    if (!createIfMissing) return s;
                    s.FirstRun = true;
                    s.Save();
                    return s;
                }
                s.Read();
            }
            catch { }
            return s;
        }

        public bool ReloadIfChanged()
        {
            try
            {
                if (!File.Exists(FilePath) || File.GetLastWriteTimeUtc(FilePath) == LoadedStamp) return false;
                Read();
                return true;
            }
            catch { return false; }
        }

        void Read()
        {
            var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(FilePath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq > 0) v[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            Int(v, "X", ref X); Int(v, "Y", ref Y);
            string t;
            if (v.TryGetValue("TopMost", out t)) TopMost = t.Trim().ToLowerInvariant() != "false";
            Level l;
            if (v.TryGetValue("Max", out t) && Levels.TryParse(t, out l)) Ceiling = l;
            Num(v, "TurboBudgetMinutes", ref BudgetMinutes, 1, 240);
            Num(v, "TurboResumeShare", ref BudgetResumeShare, 0, 1);
            Num(v, "BudgetRecoverySpeed", ref BudgetRecoverySpeed, 0.1, 20);
            Num(v, "HotCpu", ref HotCpu, 40, 110); Num(v, "HotGpu", ref HotGpu, 40, 110);
            Num(v, "StepDownGpu", ref StepDownGpu, 40, 110);
            Num(v, "EmergencyGpu", ref EmergencyGpu, 40, 110);
            Num(v, "StepDownCpu", ref StepDownCpu, 40, 110);
            Num(v, "CalmCpu", ref CalmCpu, 30, 110); Num(v, "CalmGpu", ref CalmGpu, 30, 110);
            Num(v, "TurboCalmCpu", ref TurboCalmCpu, 30, 110);
            Num(v, "CalmSeconds", ref CalmSeconds, 5, 3600);
            Num(v, "StepUpDelaySeconds", ref StepUpDelaySeconds, 0, 3600);
            if (v.TryGetValue("GpuSlowdown", out t)) GpuSlowdown = t.Trim().ToLowerInvariant() != "false";
            Num(v, "StillGpu", ref StillGpu, 30, 110);
            Num(v, "StillStepDownGpu", ref StillStepDownGpu, 40, 110);
            Num(v, "StillEmergencyGpu", ref StillEmergencyGpu, 40, 110);
            Num(v, "StillCalmGpu", ref StillCalmGpu, 30, 110);
            if (v.TryGetValue("GpuFan", out t))
            {
                int fan;
                if (t.Trim().ToLowerInvariant() == "auto") GpuFan = -1;
                else if (int.TryParse(t.Trim(), out fan) && fan >= 0 && fan <= 100) GpuFan = fan;
            }
            if (v.TryGetValue("AwayCheck", out t)) PresenceOn = t.Trim().ToLowerInvariant() != "false";
            Num(v, "AwayIdleSeconds", ref AwayIdleSeconds, 5, 7200);
            Num(v, "AwayLookSeconds", ref AwayLookSeconds, 5, 600);
            Num(v, "AwayMisses", ref AwayMisses, 1, 10);
            Num(v, "AwayWatchMinutes", ref AwayWatchMinutes, 0, 1440);
            if (v.TryGetValue("AwayTeach", out t)) AwayTeach = t.Trim().ToLowerInvariant() == "true";
            if (v.TryGetValue("AwayTeachPicture", out t)) AwayTeachPicture = t.Trim().ToLowerInvariant() != "false";
            Num(v, "AwayBodyBar", ref AwayBodyBar, 0.05, 1.01);
            Num(v, "AwayBodyMaxMinutes", ref AwayBodyMaxMinutes, 0, 1440);
            Num(v, "AwayExampleMaxMinutes", ref AwayExampleMaxMinutes, 0, 1440);
            Num(v, "QuickReturnSeconds", ref QuickReturnSeconds, 0, 120);
            Num(v, "LongAwayMinutes", ref LongAwayMinutes, 1, 1440);
            Num(v, "AwayTeachAskSeconds", ref AwayTeachAskSeconds, 5, 120);
            if (v.TryGetValue("BeadHost", out t) && t.Trim().StartsWith("http://127.0.0.1:")) BeadHost = t.Trim().TrimEnd('/');
            if (v.TryGetValue("BeadKeyFile", out t) && t.Trim().Length > 0) BeadKeyFile = t.Trim();
            Num(v, "DoorPort", ref DoorPort, 0, 65535);
            if (v.TryGetValue("GlassLock", out t)) LockOn = t.Trim().ToLowerInvariant() != "false";
            Num(v, "GlassLockAfterSeconds", ref LockAfterSeconds, 0, 86400);
            VideoAway va;
            if (v.TryGetValue("AwayVideo", out t) && Enum.TryParse(t.Trim(), true, out va) && Enum.IsDefined(typeof(VideoAway), va)) AwayVideo = va;
            LoadedStamp = File.GetLastWriteTimeUtc(FilePath);
        }

        static void Int(Dictionary<string, string> v, string key, ref int field)
        {
            string t; int n;
            if (v.TryGetValue(key, out t) && int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) field = n;
        }

        static void Num(Dictionary<string, string> v, string key, ref double field, double min, double max)
        {
            string t; double n;
            if (v.TryGetValue(key, out t) && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                field = Math.Max(min, Math.Min(max, n));
        }

        public void Save()
        {
            var ci = CultureInfo.InvariantCulture;
            var b = new StringBuilder();
            b.AppendLine("# Thermal Guard settings. Save this file and the widget picks the change up within 2 seconds.");
            b.AppendLine("# Temperatures are in degrees C.");
            b.AppendLine();
            b.AppendLine("# Widget");
            b.AppendLine("X=" + X.ToString(ci));
            b.AppendLine("Y=" + Y.ToString(ci));
            b.AppendLine("TopMost=" + (TopMost ? "true" : "false"));
            b.AppendLine("# Highest mode Auto may use: Turbo, Performance or Silent (Fn+F5 also sets this)");
            b.AppendLine("Max=" + Levels.Name(Ceiling));
            b.AppendLine("# The phone's way in (the Bead): a port on 127.0.0.1 only, key in door.key beside this file; 0 = closed.");
            b.AppendLine("DoorPort=" + DoorPort.ToString(ci));
            b.AppendLine();
            b.AppendLine("# Turbo budget: Turbo may run hot (CPU >= HotCpu or GPU >= HotGpu) for this many minutes in a row,");
            b.AppendLine("# then Performance until the budget is back under TurboResumeShare. A hot GPU fills it in every mode; it");
            b.AppendLine("# recovers only while cool, outside Turbo at BudgetRecoverySpeed. After a sudden shutdown it starts full.");
            b.AppendLine("TurboBudgetMinutes=" + BudgetMinutes.ToString(ci));
            b.AppendLine("TurboResumeShare=" + BudgetResumeShare.ToString(ci));
            b.AppendLine("BudgetRecoverySpeed=" + BudgetRecoverySpeed.ToString(ci));
            b.AppendLine("HotCpu=" + HotCpu.ToString(ci));
            b.AppendLine("HotGpu=" + HotGpu.ToString(ci));
            b.AppendLine();
            b.AppendLine("# Limits. GPU 30 s average >= StepDownGpu: one mode down. GPU 8 s average >= EmergencyGpu: Silent at once.");
            b.AppendLine("# CPU 60 s average >= StepDownCpu outside Turbo: one mode down (in Turbo this CPU sits near 100 by design;");
            b.AppendLine("# the Turbo budget covers it there).");
            b.AppendLine("StepDownGpu=" + StepDownGpu.ToString(ci));
            b.AppendLine("EmergencyGpu=" + EmergencyGpu.ToString(ci));
            b.AppendLine("StepDownCpu=" + StepDownCpu.ToString(ci));
            b.AppendLine();
            b.AppendLine("# Back up one mode when CPU <= CalmCpu and GPU <= CalmGpu for CalmSeconds,");
            b.AppendLine("# and at least StepUpDelaySeconds after the last step down. Into Turbo only with CPU <= TurboCalmCpu.");
            b.AppendLine("CalmCpu=" + CalmCpu.ToString(ci));
            b.AppendLine("TurboCalmCpu=" + TurboCalmCpu.ToString(ci));
            b.AppendLine("CalmGpu=" + CalmGpu.ToString(ci));
            b.AppendLine("CalmSeconds=" + CalmSeconds.ToString(ci));
            b.AppendLine("StepUpDelaySeconds=" + StepUpDelaySeconds.ToString(ci));
            b.AppendLine();
            b.AppendLine("# GPU slowdown: still >= StepDownGpu in Silent, the GPU clock is limited to 1500, then 1050, then 600 MHz;");
            b.AppendLine("# at EmergencyGpu to 600 at once. One step back at GPU <= CalmGpu for CalmSeconds. Needs one admin Yes first:");
            b.AppendLine("# right-click the widget, Allow GPU slowdown.");
            b.AppendLine("GpuSlowdown=" + (GpuSlowdown ? "true" : "false"));
            b.AppendLine();
            b.AppendLine("# GPU fan: Auto, or held at this speed in % in every mode (0 = off). The limits above still switch modes.");
            b.AppendLine("GpuFan=" + (GpuFan < 0 ? "Auto" : GpuFan.ToString(ci)));
            b.AppendLine();
            b.AppendLine("# GPU fan still: it reads 0 rpm for 20 s (switched off above, or a fan that does not start) while the GPU");
            b.AppendLine("# 30 s average is at least StillGpu. Then the heat that fan carries stays in the laptop: no Turbo, and");
            b.AppendLine("# StillStepDownGpu, StillEmergencyGpu and StillCalmGpu replace the GPU limits above (the slowdown too).");
            b.AppendLine("# A fan that should turn but does not, or a GPU at StillEmergencyGpu even in Silent, is said on the Bead.");
            b.AppendLine("StillGpu=" + StillGpu.ToString(ci));
            b.AppendLine("StillStepDownGpu=" + StillStepDownGpu.ToString(ci));
            b.AppendLine("StillEmergencyGpu=" + StillEmergencyGpu.ToString(ci));
            b.AppendLine("StillCalmGpu=" + StillCalmGpu.ToString(ci));
            b.AppendLine();
            b.AppendLine("# Away check: after AwayIdleSeconds without keyboard or mouse input, one webcam glance every AwayLookSeconds");
            b.AppendLine("# (the picture is never saved or sent). AwayMisses glances in a row without a face: sound muted, keyboard");
            b.AppendLine("# light off, screen black. Then the camera watches for your face for AwayWatchMinutes (camera light on);");
            b.AppendLine("# your face or any input brings everything back. A call using the camera pauses it; a playing video");
            b.AppendLine("# follows AwayVideo below.");
            b.AppendLine("# A frame too dark to show a face counts as empty: at the laptop the screen lights your face.");
            b.AppendLine("AwayCheck=" + (PresenceOn ? "true" : "false"));
            b.AppendLine("AwayIdleSeconds=" + AwayIdleSeconds.ToString(ci));
            b.AppendLine("AwayLookSeconds=" + AwayLookSeconds.ToString(ci));
            b.AppendLine("AwayMisses=" + AwayMisses.ToString(ci));
            b.AppendLine("AwayWatchMinutes=" + AwayWatchMinutes.ToString(ci));
            b.AppendLine("# A video playing when you leave: Pause (and play again when you are back), Muted (keeps playing, no");
            b.AppendLine("# sound), Sound (keeps playing with sound, screen still black), StayOn (nothing turns off while it plays).");
            b.AppendLine("AwayVideo=" + AwayVideo);
            b.AppendLine("# Without a face, the glance also asks two small models (in the models folder) whether a person is in the chair, and");
            b.AppendLine("# compares the shapes on the desk with kept examples (teach folder, numbers only, never a picture). A person");
            b.AppendLine("# score at or above AwayBodyBar keeps you here for up to AwayBodyMaxMinutes after your last input or face;");
            b.AppendLine("# a kept \"here\" example for up to AwayExampleMaxMinutes; a kept \"empty\" one always means away.");
            b.AppendLine("# Lessons: back within QuickReturnSeconds of a switch-off = it was wrong, kept as \"here\"; away for");
            b.AppendLine("# LongAwayMinutes = it was right, kept as \"empty\". AwayTeach=true: the bead asks before the screen goes");
            b.AppendLine("# off (waits AwayTeachAskSeconds) and your answer is a lesson. Right-click, Away check, Forget lessons.");
            b.AppendLine("AwayTeach=" + (AwayTeach ? "true" : "false"));
            b.AppendLine("# AwayTeachPicture=true: the question also shows you the glance it is about (small, with the body points it");
            b.AppendLine("# found), only on your Bead and only in memory: gone when the question ends, never saved. false = no picture.");
            b.AppendLine("AwayTeachPicture=" + (AwayTeachPicture ? "true" : "false"));
            b.AppendLine("AwayBodyBar=" + AwayBodyBar.ToString(ci));
            b.AppendLine("AwayBodyMaxMinutes=" + AwayBodyMaxMinutes.ToString(ci));
            b.AppendLine("AwayExampleMaxMinutes=" + AwayExampleMaxMinutes.ToString(ci));
            b.AppendLine("QuickReturnSeconds=" + QuickReturnSeconds.ToString(ci));
            b.AppendLine("LongAwayMinutes=" + LongAwayMinutes.ToString(ci));
            b.AppendLine("AwayTeachAskSeconds=" + AwayTeachAskSeconds.ToString(ci));
            b.AppendLine("BeadHost=" + BeadHost);
            b.AppendLine("# The Bead host's key file (its key goes nowhere else). Empty = teach mode asks nothing.");
            b.AppendLine("BeadKeyFile=" + BeadKeyFile);
            b.AppendLine();
            b.AppendLine("# Glass lock: away (screen black) for GlassLockAfterSeconds, and your return brings up a blurred glass over");
            b.AppendLine("# every screen with your PIN pad instead of your desktop. Sound stays off and a paused video stays paused");
            b.AppendLine("# until the PIN; then everything comes back and the video plays on. GlassLockAfterSeconds=0: the lock");
            b.AppendLine("# arms the moment you are away. Needs a PIN: right-click the");
            b.AppendLine("# widget, Glass lock, Set PIN. Ctrl+Alt+Del while it is up locks Windows; unlocking Windows removes it.");
            b.AppendLine("GlassLock=" + (LockOn ? "true" : "false"));
            b.AppendLine("GlassLockAfterSeconds=" + LockAfterSeconds.ToString(ci));
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FilePath, b.ToString(), new UTF8Encoding(false));
                LoadedStamp = File.GetLastWriteTimeUtc(FilePath);
            }
            catch { }
        }
    }
}
