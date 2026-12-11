using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ThermalGuard
{
    /// <summary>
    /// Runs the switching rules on made-up temperatures (no hardware is touched) and checks each switch happens
    /// when it should. ThermalGuard.exe --selftest report.txt; exit code 0 = all passed.
    /// </summary>
    static partial class SelfTest
    {
        sealed class Run
        {
            public readonly Governor G;
            public double T;                     // seconds since the scenario started
            public readonly List<string> Switches = new List<string>();
            readonly Settings s = new Settings();

            public readonly FakeSlow Slow;
            public Run Slowdown(bool on) { s.GpuSlowdown = on; return this; }
            public Run Fan(int percent) { s.GpuFan = percent; return this; }
            /// <summary>What the GPU fan reads from now on, in rpm (0 = still).</summary>
            public Run Rpm(int rpm) { G.FanGpu = rpm; return this; }

            public Run(Level start, Level max = Level.Turbo, bool afterCut = false, FakeSlow slow = null)
            {
                Slow = slow;
                s.Ceiling = max;
                var asus = new Asus { ReadOnly = true };
                G = new Governor(s, asus, slow);
                G.Start(start, false, afterCut);
            }

            /// <summary>Holds the given heat for the given seconds, 2 s steps; records every switch.</summary>
            public Run Hold(double seconds, int cpu, double gpu, bool battery = false)
            {
                for (double t = 0; t < seconds; t += 2)
                {
                    Level before = G.Current;
                    int slowBefore = G.Slow;
                    G.Feed(2, battery, cpu, gpu);
                    T += 2;
                    if (G.Current != before || G.Slow != slowBefore)
                        Switches.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0,6:0.0} min  {1}", T / 60, G.LastSwitch));
                }
                return this;
            }

            /// <summary>The same heavy load for the given seconds; the lower the mode, the cooler it runs.</summary>
            public Run Busy(double seconds)
            {
                for (double t = 0; t < seconds; t += 2)
                {
                    if (G.Current == Level.Turbo) Hold(2, 96, 81);
                    else if (G.Current == Level.Performance) Hold(2, 91, 78);
                    else Hold(2, 86, 74);
                }
                return this;
            }

            public string Story() { return Switches.Count == 0 ? "   (no switches)" : "   " + string.Join("\r\n   ", Switches); }
        }

        /// <summary>A pretend GPU clock limit: every request is answered at once.</summary>
        sealed class FakeSlow : IGpuSlow
        {
            public bool Yes = true, Broken;
            public readonly List<int> Sent = new List<int>();
            public bool Allowed { get { return Yes; } }
            public bool Failed { get { return Broken && Sent.Count > 0; } }
            public int Applied { get { return Broken || Sent.Count == 0 ? -1 : Sent[Sent.Count - 1]; } }
            public void Set(int step) { Sent.Add(step); }
            public string TakeNote() { return null; }
        }

        /// <summary>A pretend laptop for the away check.</summary>
        sealed class FakeRoom : IRoom
        {
            public double Idle;
            public bool Call, Pending, ScreenIsOff, Mute, Video, VideoPaused;
            public int Looks, Stored = 2, Lit = 2;
            public double IdleSeconds { get { return Idle; } }
            public bool CameraInUse { get { return Call; } }
            public bool Looking { get { return Pending; } }
            public bool LookPicture;   // the last glance was asked to bring its picture
            public void StartLook(bool picture) { Pending = true; Looks++; LookPicture = picture; }
            public bool Watching { get; set; }
            public void StartWatch() { Watching = true; }
            public void StopWatch() { Watching = false; }
            public void ScreenOff() { ScreenIsOff = true; LockShown = false; }
            public void ScreenOn() { ScreenIsOff = false; LockShown = false; Armed = false; }
            public bool Muted { get { return Mute; } }
            public void SetMuted(bool m) { Mute = m; }
            public int Backlight { get { return Stored; } }   // the ASUS service's level does not change when we switch it
            public void SetBacklight(int level) { Lit = level; }
            public bool VideoPlaying { get { return Video && !VideoPaused; } }
            public void PauseMedia() { if (Video) VideoPaused = true; }
            public void ResumeMedia() { VideoPaused = false; }
            public bool Pin, LockShown, Armed, Awake;
            public bool HasPin { get { return Pin; } }
            public void KeepAwake(bool on) { Awake = on; }
            public void ArmLock() { Armed = true; }
            public void ShowLock() { LockShown = true; ScreenIsOff = false; }
        }

        /// <summary>A stretch of time at the laptop: nobody touches it, every glance finds the same thing.</summary>
        sealed class Day
        {
            public readonly FakeRoom R = new FakeRoom();
            public readonly Presence P;
            public readonly Settings S;
            public readonly Memory M = new Memory(null);
            public readonly FakeBead B = new FakeBead();
            public readonly List<string> Events = new List<string>();
            public double T;
            public byte[] Picture;   // the picture each glance in Pass brings along (teach mode shows it on the bead)

            public Day(bool on = true, VideoAway video = VideoAway.Pause, bool pin = false, bool lockOn = true, double lockAfter = 20, bool teach = false)
            {
                R.Pin = pin;
                S = new Settings { PresenceOn = on, AwayVideo = video, LockOn = lockOn, LockAfterSeconds = lockAfter, AwayTeach = teach };
                P = new Presence(S, R, M, B);
                P.Step(0);
            }

            public Day Pass(double seconds, int sees) { return Pass(seconds, sees, null); }

            /// <summary>Every glance in this stretch finds code and, without a face, what the judges see.</summary>
            public Day Pass(double seconds, int sees, Seen seen)
            {
                for (double t = 0; t < seconds; t += 2)
                {
                    R.Idle += 2; T += 2;
                    if (R.Pending) { R.Pending = false; Note(seen == null ? P.Answer(sees) : P.Answer(sees, seen, Picture)); }   // a glance takes about 2 s
                    Note(P.Step(2));
                }
                return this;
            }

            /// <summary>Glances find code + seen until the away check says away (at most an hour).</summary>
            public Day PassUntilAway(int sees, Seen seen)
            {
                for (int i = 0; i < 1800 && !P.Away; i++) Pass(2, sees, seen);
                return this;
            }

            public Day Touch() { R.Idle = 0; Note(P.Step(0)); return this; }
            public Day See() { R.Watching = false; Note(P.Watched(Glance.Face)); return this; }          // the watch saw a face
            public Day WatchEnds() { R.Watching = false; Note(P.Watched(Glance.NoFace)); return this; }  // time ran out
            public void Note(string e) { if (e != null) Events.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0,6:0.0} min  {1}", T / 60, e)); }
            public string Story() { return Events.Count == 0 ? "   (nothing happened, " + R.Looks + " glances)" : "   " + string.Join("\r\n   ", Events) + "\r\n   (" + R.Looks + " glances)"; }
        }

        static void Check(string name, bool ok, string story)
        {
            if (!ok) failed++;
            report.AppendLine((ok ? "PASS  " : "FAIL  ") + name);
            report.AppendLine(story);
        }

        /// <summary>One raw request to a door on this machine; the whole answer, or "" when the door hung up.</summary>
        static string Ask(int port, string request)
        {
            try
            {
                using (var c = new System.Net.Sockets.TcpClient())
                {
                    c.Connect(System.Net.IPAddress.Loopback, port);
                    c.ReceiveTimeout = 3000;
                    var n = c.GetStream();
                    byte[] b = Encoding.ASCII.GetBytes(request);
                    n.Write(b, 0, b.Length);
                    var got = new MemoryStream();
                    var buf = new byte[4096];
                    for (int k; (k = n.Read(buf, 0, buf.Length)) > 0; ) got.Write(buf, 0, k);
                    return Encoding.UTF8.GetString(got.ToArray());
                }
            }
            catch (Exception) { return ""; }
        }

        static void Check(string name, bool ok, Day d)
        {
            if (!ok) failed++;
            report.AppendLine((ok ? "PASS  " : "FAIL  ") + name);
            report.AppendLine(d.Story());
        }

        static readonly StringBuilder report = new StringBuilder();
        static int failed;
        static string reportPath;   // the sample's teach picture goes beside the report (a stock photo, never the camera)

        static void Check(string name, bool ok, Run r)
        {
            if (!ok) failed++;
            report.AppendLine((ok ? "PASS  " : "FAIL  ") + name);
            report.AppendLine(r.Story());
        }

        public static int Main(string path)
        {
            Log.Enabled = false;
            reportPath = path;

            // 1. Heavy load, GPU just under its limit: the Turbo budget runs out after 20 min, then Performance for as
            //    long as it stays busy; Turbo again only once the load is gone.
            var r = new Run(Level.Turbo).Busy(60 * 60);
            bool stayedOut = r.Switches.Count == 1 && r.Switches[0].Contains("Turbo → Performance") && Near(r.Switches[0], 20, 0.5);
            r.Hold(10 * 60, 70, 60);
            Check("Hot Turbo leaves at 20 min, stays out while busy, returns once cool", stayedOut && r.G.Current == Level.Turbo, r);

            // 1b. 7 Dec 2026, the readings before the sudden shutdowns.
            r = new Run(Level.Performance).Hold(30 * 60, 95, 74);
            Check("7 Dec 22:00: a CPU at 95 is not cool, no Turbo", r.Switches.Count == 0, r);
            r = new Run(Level.Turbo).Hold(60, 85, 70).Hold(4 * 60, 95, 85.5);
            Check("7 Dec 22:04: GPU steady at 85.5 leaves Turbo within a minute", r.Switches.Count == 2
                && Near(r.Switches[0], 1.5, 0.5) && r.G.Current == Level.Silent, r);
            r = new Run(Level.Silent).Hold(60 * 60, 94, 86).Hold(10 * 60, 70, 60);
            bool noTurboYet = r.G.Current == Level.Performance;
            r.Hold(10 * 60, 70, 60);
            Check("7 Dec 10:09: an hour hot in Silent counts; Turbo waits 15 min of cool", noTurboYet && r.G.Current == Level.Turbo, r);
            r = new Run(Level.Turbo, Level.Turbo, true);
            bool low = r.G.Current == Level.Silent;
            r.Hold(10 * 60, 70, 60);
            bool waits10 = r.G.Current == Level.Performance;
            r.Hold(10 * 60, 70, 60);
            Check("After a sudden shutdown: starts in Silent, Turbo after 15 cool min", low && waits10 && r.G.Current == Level.Turbo, r);
            r = new Run(Level.Silent).Hold(5 * 60, 95, 57);
            Check("CPU work with a cool GPU: Silent still goes up to Performance", r.G.Current == Level.Performance, r);

            // 2. Light Turbo (CPU 90, GPU 70): not hot, no switches for an hour.
            r = new Run(Level.Turbo).Hold(60 * 60, 90, 70);
            Check("Light Turbo stays Turbo for an hour", r.Switches.Count == 0, r);

            // 3. GPU climbs to 88 and stays: one step down within a minute, then a second step 30 s or more later.
            r = new Run(Level.Turbo).Hold(60, 80, 70).Hold(5 * 60, 95, 88);
            Check("GPU 88 steps Turbo → Performance → Silent", r.Switches.Count == 2
                && r.Switches[0].Contains("Turbo → Performance") && r.Switches[1].Contains("Performance → Silent"), r);

            // 4. GPU spikes to 93: Silent within 20 s, skipping Performance.
            r = new Run(Level.Turbo).Hold(60, 80, 70).Hold(30, 95, 93);
            Check("GPU 93 goes straight to Silent", r.Switches.Count == 1 && r.Switches[0].Contains("Turbo → Silent")
                && r.Switches[0].Contains("emergency") && Near(r.Switches[0], 1.3, 0.05), r);

            // 5. Performance (max Performance) with the CPU pinned at 100: Silent within 3 min.
            r = new Run(Level.Performance, Level.Performance).Hold(60, 85, 60).Hold(4 * 60, 100, 75);
            Check("CPU pinned at 100 in Performance steps to Silent", r.Switches.Count == 1
                && r.Switches[0].Contains("Performance → Silent"), r);

            // 6. The same pinned CPU in Turbo is left to the budget (no early step down).
            r = new Run(Level.Turbo).Hold(10 * 60, 100, 75);
            Check("CPU at 100 in Turbo stays Turbo for 10 min (budget only)", r.Switches.Count == 0, r);

            // 7. After a GPU step down, it cools: back up one mode at a time, never sooner than 2 min after.
            r = new Run(Level.Turbo).Hold(60, 85, 70).Hold(3 * 60, 95, 88).Hold(10 * 60, 80, 65);
            Check("After cooling it climbs back to Turbo step by step", r.Switches.Count == 4
                && r.Switches[2].Contains("Silent → Performance") && r.Switches[3].Contains("Performance → Turbo"), r);

            // 8. Battery: Turbo is capped to Performance.
            r = new Run(Level.Turbo).Hold(10, 80, 60, true);
            Check("On battery Turbo drops to Performance", r.Switches.Count == 1
                && r.Switches[0].Contains("Turbo → Performance") && r.Switches[0].Contains("battery"), r);

            // 8b. GPU fan off or held: the modes keep following the heat, the fan setting stays through every switch.
            r = new Run(Level.Silent).Fan(0).Hold(5 * 60, 70, 55);
            Check("GPU fan off: still climbs to Turbo, fan stays off", r.G.Current == Level.Turbo && r.G.FanHeld == 0, r);
            r.Hold(3 * 60, 80, 88);
            Check("GPU fan off: GPU 88 steps down to Silent, fan stays off", r.G.Current == Level.Silent && r.G.FanHeld == 0, r);
            r = new Run(Level.Turbo).Fan(0).Hold(10, 70, 55).Hold(40, 80, 95);
            Check("GPU fan off: GPU 95 is an emergency, Silent at once", r.G.Current == Level.Silent
                && r.Switches[0].Contains("emergency") && r.G.FanHeld == 0, r);
            r.Fan(35).Hold(2, 70, 55);
            bool held35 = r.G.FanHeld == 35;
            r.Hold(2, -1, 55);
            bool blind = r.G.FanHeld == -1;
            r.Hold(2, 70, 55);
            Check("GPU fan held at 35 %: automatic without a CPU temperature, then held again", held35 && blind && r.G.FanHeld == 35, r);
            r.Fan(-1).Hold(2, 70, 55);
            Check("GPU fan back to automatic", r.G.FanHeld == -1, r);

            // 8c. GPU slowdown, the step below Silent.
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow()).Hold(3 * 60, 90, 86);
            Check("Slowdown: GPU 86 in Silent steps the clock down to the slowest, 30 s apart", r.G.Slow == GpuSlow.Slowest
                && r.G.Current == Level.Silent && string.Join(",", r.Slow.Sent) == "0,1,2,3" && r.Switches.Count == 3 && Near(r.Switches[2], 1.0, 0.1), r);
            r.Hold(5 * 60, 80, 78);
            bool keeps = r.G.Slow == GpuSlow.Slowest;
            r.Hold(100, 80, 70);
            bool notYet = r.G.Slow == GpuSlow.Slowest;
            r.Hold(5 * 60 + 30, 80, 70);
            bool fullFirst = r.G.Slow == 0 && r.G.Current == Level.Silent;
            r.Hold(2 * 60, 80, 70);
            Check("Slowdown: holds at 78, back step by step when cool, the mode only after full speed",
                keeps && notYet && fullFirst && r.G.Current == Level.Performance, r);
            r = new Run(Level.Performance, Level.Performance, false, new FakeSlow()).Hold(60, 80, 70).Hold(5 * 60, 90, 81);
            Check("Slowdown: below the limit nothing is slowed", r.G.Slow == 0 && r.Switches.Count == 0, r);
            r = new Run(Level.Performance, Level.Performance, false, new FakeSlow()).Hold(60, 90, 70).Hold(40, 90, 95);
            Check("Slowdown: an emergency goes to Silent, then to the slowest clock at once", r.Switches.Count == 2
                && r.G.Current == Level.Silent && r.G.Slow == GpuSlow.Slowest && Near(r.Switches[1], 1.3, 0.1), r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow { Yes = false }).Hold(10 * 60, 90, 93);
            Check("Slowdown not allowed yet: nothing is sent, no error", r.G.Slow == 0 && r.Slow.Sent.Count == 0 && r.G.Error == "", r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow()).Hold(3 * 60, 90, 86).Slowdown(false).Hold(2, 90, 86);
            Check("Slowdown switched off while slowed: full speed at once", r.G.Slow == 0 && string.Join(",", r.Slow.Sent) == "0,1,2,3,0", r);
            r.Hold(5 * 60, 90, 86);
            Check("Slowdown switched off: stays at full speed", r.G.Slow == 0, r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow { Broken = true }).Hold(5 * 60, 90, 86);
            Check("Slowdown refused: says so and tries again every 30 s", r.G.Error.Contains("slowdown") && r.Slow.Sent.Count >= 8 && r.Slow.Sent.Count <= 16, r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow()).Hold(3 * 60, 90, 86);
            int sent = r.Slow.Sent.Count;
            r.G.Reassert();
            Check("Slowdown: sent again after sleep or a power change", r.Slow.Sent.Count == sent + 1 && r.Slow.Sent[sent] == GpuSlow.Slowest, r);

            // 8d. The GPU fan still while the GPU is warm: switched off, or a fan that does not start. The laptop cut its
            // own power three times like this (7 Dec, 11 Dec twice): no Turbo, lower GPU limits, a word on the Bead.
            r = new Run(Level.Turbo).Rpm(0).Hold(60, 90, 66);
            Check("Fan still, GPU warm: Turbo drops to Performance", r.G.Current == Level.Performance && r.G.FanStill
                && r.Switches.Count == 1 && r.Switches[0].Contains("GPU fan still") && Near(r.Switches[0], 0.33, 0.05), r);
            r = new Run(Level.Turbo).Rpm(0).Hold(10, 90, 66);
            Check("Fan still for 10 s: nothing yet", r.G.Current == Level.Turbo && !r.G.FanStill, r);
            r = new Run(Level.Turbo).Rpm(0).Hold(5 * 60, 90, 50);
            Check("Fan still, GPU cool (the fan rests by design): Turbo stays", r.G.Current == Level.Turbo && !r.G.FanStill, r);
            r = new Run(Level.Performance).Rpm(0).Hold(3 * 60, 90, 76);
            Check("Fan still: GPU 76 steps down to Silent", r.G.Current == Level.Silent && r.Switches.Count == 1, r);
            r = new Run(Level.Performance).Rpm(3000).Hold(3 * 60, 90, 76);
            Check("Fan turning: GPU 76 keeps Performance", r.G.Current == Level.Performance && r.Switches.Count == 0, r);
            r = new Run(Level.Performance).Rpm(0).Hold(30, 90, 66).Hold(10, 90, 95);
            Check("Fan still: a GPU spike is an emergency from 80", r.G.Current == Level.Silent
                && r.Switches.Count == 1 && r.Switches[0].Contains("emergency"), r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow()).Rpm(0).Hold(3 * 60, 90, 76);
            Check("Fan still: GPU 76 in Silent slows the clock", r.G.Slow > 0, r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow()).Rpm(3000).Hold(3 * 60, 90, 76);
            Check("Fan turning: GPU 76 in Silent stays at full speed", r.G.Slow == 0, r);
            r = new Run(Level.Silent).Rpm(0).Hold(5 * 60, 85, 66);
            bool stillThen = r.G.FanStill;
            r.Rpm(2500).Hold(30, 85, 66);
            Check("Fan turning again: the usual limits", stillThen && !r.G.FanStill, r);
            r = new Run(Level.Silent, Level.Performance, false, new FakeSlow { Yes = false }).Fan(0).Rpm(0).Hold(3 * 60, 92, 84);
            string hot1 = r.G.TakeAlert(), hot2 = r.G.TakeAlert();
            r.Hold(10 * 60, 92, 84);
            Check("Fan still, GPU 84 in Silent, no slowdown: one word on the Bead, once", hot1 != null
                && hot1.Contains("switch itself off") && hot2 == null && r.G.TakeAlert() == null, r);
            r = new Run(Level.Performance).Fan(-1).Rpm(0).Hold(3 * 60, 85, 74);
            string start1 = r.G.TakeAlert();
            Check("Fan on Auto that does not start: says so once", start1 != null && start1.Contains("does not start")
                && r.G.TakeAlert() == null, r);
            r = new Run(Level.Performance).Fan(0).Rpm(0).Hold(3 * 60, 85, 74);
            Check("Fan switched off on purpose: no 'does not start'", r.G.TakeAlert() == null && r.G.FanStill, r);

            // 9. Sleeping GPU (reads 0) never blocks Turbo.
            r = new Run(Level.Silent).Hold(5 * 60, 80, 0);
            Check("Asleep GPU: climbs Silent → Performance → Turbo", r.Switches.Count == 2
                && r.Switches[1].Contains("Performance → Turbo"), r);

            // Away check (defaults: glances every 10 s after 10 s without input; the first empty one = away).
            // A. Walks away: the first glance (idle 0:10) finds nobody: sound, keyboard light and screen off at
            //    once, and the camera starts watching for the return. The first touch puts everything back.
            var d = new Day().Pass(5 * 60, Glance.NoFace);
            bool off = d.R.ScreenIsOff && d.R.Mute && d.R.Lit == 0 && d.R.Watching;
            d.Touch();
            Check("Away: all off after the first empty glance, back on the first touch", d.Events.Count == 2 && off
                && d.Events[0].Contains("away (no face 1x)") && Near(d.Events[0], 0.2, 0.03)
                && d.Events[1].Contains("back (input)") && !d.R.Mute && d.R.Lit == 2 && !d.R.ScreenIsOff
                && !d.R.Watching, d);

            // B. Seen coming back: everything back without a touch; the next glance one interval later, not at once.
            d = new Day().Pass(3 * 60, Glance.NoFace);
            int looks = d.R.Looks;
            d.See();
            bool backBySight = !d.R.ScreenIsOff && !d.R.Mute && d.R.Lit == 2 && !d.R.Watching;
            d.Pass(8, Glance.Face);
            bool noRushedGlance = d.R.Looks == looks;
            d.Pass(4, Glance.Face);
            Check("Seen coming back: all back without a touch, next glance 10 s later", d.Events.Count == 2
                && d.Events[1].Contains("back (seen)") && backBySight && noRushedGlance && d.R.Looks == looks + 1, d);

            // C. The watch runs out (30 min): stays away, a touch still brings everything back.
            d = new Day().Pass(3 * 60, Glance.NoFace);
            d.WatchEnds(); bool stillAway = d.P.Away && d.R.ScreenIsOff;
            d.Pass(60 * 60, Glance.NoFace).Touch();
            Check("Watch over: stays away without glancing, back on a touch", stillAway && d.Events.Count == 2
                && d.Events[1].Contains("back (input)") && d.R.Looks == 1, d);

            // D. Sitting still (reading, watching), face seen: nothing turns off.
            d = new Day().Pass(30 * 60, Glance.Face);
            Check("Face seen for 30 min: nothing turns off", d.Events.Count == 0 && d.R.Looks > 150 && !d.R.Mute, d);

            // E. Sound was already muted: it stays muted after coming back.
            d = new Day(); d.R.Mute = true; d.Pass(5 * 60, Glance.NoFace).Touch();
            Check("Muted before: stays muted after coming back", d.Events.Count == 2 && d.R.Mute
                && !d.Events[1].Contains("sound"), d);

            // F. A video playing when you leave, for each choice in the menu.
            d = new Day(true, VideoAway.Pause); d.R.Video = true; d.Pass(60, Glance.NoFace);
            bool pausedOff = d.R.VideoPaused && d.R.Mute && d.R.ScreenIsOff;
            d.Touch();
            Check("Video, Pause: paused, muted, black; plays again when back", pausedOff && !d.R.VideoPaused && !d.R.Mute
                && d.Events.Count == 2 && d.Events[0].Contains("video paused") && d.Events[1].Contains("video playing again"), d);
            d = new Day(true, VideoAway.Muted); d.R.Video = true; d.Pass(60, Glance.NoFace);
            Check("Video, Muted: keeps playing without sound, screen black", !d.R.VideoPaused && d.R.Mute && d.R.ScreenIsOff
                && d.Events.Count == 1 && d.Events[0].Contains("video keeps playing"), d);
            d = new Day(true, VideoAway.Sound); d.R.Video = true; d.Pass(60, Glance.NoFace);
            Check("Video, Sound: keeps playing with sound, screen black", !d.R.VideoPaused && !d.R.Mute && d.R.ScreenIsOff
                && d.Events.Count == 1 && d.Events[0].Contains("with sound"), d);
            d = new Day(true, VideoAway.StayOn); d.R.Video = true; d.Pass(30 * 60, Glance.NoFace);
            Check("Video, Leave everything on: no glances while it plays", d.Events.Count == 0 && d.R.Looks == 0, d);
            d = new Day(true, VideoAway.Sound); d.Pass(60, Glance.NoFace);
            Check("No video, Sound choice: sound muted as usual", d.R.Mute && d.Events.Count == 1, d);

            // G. Another app (a call) has the camera: no glances.
            d = new Day(); d.R.Call = true; d.Pass(30 * 60, Glance.NoFace);
            Check("Camera in a call: no glances, nothing off", d.Events.Count == 0 && d.R.Looks == 0, d);

            // H. Too dark to show a face: the screen lights whoever sits at it, so dark = empty, as fast as no face.
            d = new Day().Pass(5 * 60, Glance.Dark);
            bool darkOff = d.R.ScreenIsOff && d.R.Mute && d.R.Lit == 0 && d.R.Watching;
            d.Touch();
            Check("Dark room: empty on the first dark glance, back on a touch", d.Events.Count == 2 && darkOff
                && d.Events[0].Contains("away (dark, no face 1x)") && Near(d.Events[0], 0.2, 0.03)
                && d.Events[1].Contains("back (input)"), d);

            // I. Back during a glance: its empty answer does not count.
            d = new Day().Pass(10, Glance.NoFace);   // the first glance has just started
            d.R.Idle = 0; d.Note(d.P.Step(0)); d.R.Pending = false; d.Note(d.P.Answer(Glance.NoFace));
            d.Pass(8, Glance.NoFace);
            Check("Touched while a glance ran: no false away", d.Events.Count == 0, d);

            // J. Windows locked: sound and light off at once (Windows handles the screen, no camera), back on unlock.
            d = new Day(); d.Note(d.P.SetLocked(true)); bool lockedOff = d.R.Mute && d.R.Lit == 0 && !d.R.ScreenIsOff && !d.R.Watching;
            d.Pass(10 * 60, Glance.NoFace); d.Note(d.P.SetLocked(false));
            Check("Locked: sound and light off, back on unlock, no camera", lockedOff && d.Events.Count == 2
                && d.Events[1].Contains("back (unlocked)") && !d.R.Mute && d.R.Lit == 2 && d.R.Looks == 0, d);

            // K. Away check switched off: no glances.
            d = new Day(false).Pass(30 * 60, Glance.NoFace);
            Check("Away check off: no glances, nothing off", d.Events.Count == 0 && d.R.Looks == 0, d);

            // Glass lock (a PIN set, lock after 20 s away). Away at 0.2 min as in A.
            // L1. Back within 20 s: the usual return, no glass.
            d = new Day(pin: true).Pass(14, Glance.NoFace).Pass(10, Glance.NoFace).Touch();
            Check("Glass lock: back within 20 s, the usual return", d.Events.Count == 2 && d.Events[1].Contains("back (input)")
                && !d.R.LockShown && !d.R.Armed && !d.R.ScreenIsOff && !d.R.Mute, d);

            // L2. Away a minute with a video: armed at 20 s; a touch brings the glass, sound and video stay off,
            //     the keyboard light comes on; the PIN is the gate: everything back, the video plays on.
            d = new Day(pin: true); d.R.Video = true; d.Pass(60, Glance.NoFace);
            bool armed = d.R.Armed && d.R.ScreenIsOff && !d.R.LockShown;
            d.Touch();
            bool glass = d.R.LockShown && !d.R.ScreenIsOff && d.R.Mute && d.R.VideoPaused && d.R.Lit == 2 && !d.R.Watching;
            d.Pass(10, Glance.NoFace).Touch();
            bool stillGlass = d.R.LockShown && d.Events.Count == 3;
            d.Note(d.P.Unlocked("PIN"));
            Check("Glass lock: armed at 20 s, glass on return, the PIN brings everything back, video plays on", armed && glass && stillGlass
                && d.Events[1].Contains("armed") && Near(d.Events[1], 0.53, 0.04) && d.Events[2].Contains("glass lock (input)")
                && d.Events[3].Contains("unlocked (PIN)") && d.Events[3].Contains("video playing again") && !d.R.LockShown && !d.R.Armed && !d.R.Mute && !d.R.VideoPaused
                && d.R.Lit == 2 && !d.P.Away, d);

            // L3. Seen coming back after a long away: the glass, not the desktop.
            d = new Day(pin: true).Pass(3 * 60, Glance.NoFace).See();
            Check("Glass lock: seen after 3 min, the glass shows", d.R.LockShown && d.R.Mute && d.Events.Count == 3
                && d.Events[2].Contains("glass lock (seen)"), d);

            // L4. The glass untouched for a minute: dark again and watching; a touch brings it back.
            d = new Day(pin: true).Pass(60, Glance.NoFace).Touch().Pass(62, Glance.NoFace);
            bool dark = d.R.ScreenIsOff && !d.R.LockShown && d.R.Watching && d.R.Lit == 0 && d.R.Armed;
            d.Touch();
            Check("Glass lock: untouched 1 min goes dark, a touch brings it back", dark && d.R.LockShown && d.Events.Count == 5
                && d.Events[3].Contains("dark again") && d.Events[4].Contains("glass lock (input)"), d);

            // L5. Windows locked and unlocked while the glass is up (Ctrl+Alt+Del): Windows checked you, the glass goes.
            d = new Day(pin: true).Pass(60, Glance.NoFace).Touch();
            d.Note(d.P.SetLocked(true)); d.Note(d.P.SetLocked(false));
            Check("Glass lock: unlocking Windows removes it", !d.R.LockShown && !d.R.Mute && !d.P.Away
                && d.Events[d.Events.Count - 1].Contains("unlocked (Windows unlocked)"), d);

            // L6. Lock switched off, or no PIN: the usual return however long the away.
            d = new Day(pin: true, lockOn: false).Pass(5 * 60, Glance.NoFace).Touch();
            var d2 = new Day().Pass(5 * 60, Glance.NoFace).Touch();
            Check("Glass lock off or no PIN: the usual return", !d.R.LockShown && !d.R.Armed && d.Events[1].Contains("back (input)")
                && !d2.R.LockShown && !d2.R.Armed && d2.Events[1].Contains("back (input)"), d);

            // L8. Right away (0 s): armed the moment you are away; the first touch brings the glass, not the desktop.
            d = new Day(pin: true, lockAfter: 0).Pass(14, Glance.NoFace);
            bool armedAtOnce = d.R.Armed && d.Events.Count == 2 && d.Events[1].Contains("right away") && Near(d.Events[1], 0.2, 0.03);
            d.Touch();
            Check("Glass lock right away: armed with the away, glass on the first touch", armedAtOnce && d.R.LockShown && d.R.Mute
                && d.Events[2].Contains("glass lock (input)"), d);

            // L7. Lock now (even with the timed lock off): the glass at once, no camera; the face does not open it.
            d = new Day(pin: true, lockOn: false); d.Note(d.P.LockNow());
            bool now = d.R.LockShown && d.R.Mute && !d.R.Watching && d.R.Lit == 2;
            d.Pass(62, Glance.NoFace).See().Touch();
            bool needsPin = d.R.LockShown;
            d.Note(d.P.Unlocked("PIN"));
            Check("Lock now: glass at once; dark after a minute, face or touch never skips the PIN", now && needsPin
                && !d.R.LockShown && !d.R.Mute && d.Events[d.Events.Count - 1].Contains("unlocked (PIN)"), d);

            // True away (from the phone): camera checks off, the glass lock armed, the PC kept awake and working.
            // T1. From sitting at the PC: everything off at once, armed, no watch.
            d = new Day(pin: true); d.Note(d.P.SetTrueAway(true, "phone"));
            Check("True away from present: all off, armed, no watch, kept awake", d.P.TrueAway && d.R.ScreenIsOff && d.R.Mute
                && d.R.Lit == 0 && !d.R.Watching && d.R.Armed && d.P.Armed && d.R.Awake && d.P.Screen == "black"
                && d.Events.Count == 1 && d.Events[0].Contains("true away (phone)"), d);

            // T2. No glances; a touch brings the glass; untouched it goes dark without the camera watching.
            d = new Day(pin: true); d.Note(d.P.SetTrueAway(true, "phone")); d.Pass(10 * 60, Glance.Face);
            bool noLooks = d.R.Looks == 0 && d.R.ScreenIsOff;
            d.Touch(); bool glassUp = d.R.LockShown && d.P.Screen == "glass";
            d.Pass(70, Glance.Face);
            Check("True away: no glances, input shows the glass, untouched it goes dark without watching", noLooks && glassUp
                && d.R.ScreenIsOff && !d.R.LockShown && !d.R.Watching && d.P.TrueAway, d);

            // T3. The PIN ends it: everything back, no longer kept awake.
            d = new Day(pin: true); d.Note(d.P.SetTrueAway(true, "phone")); d.Pass(60, Glance.Face).Touch();
            d.Note(d.P.Unlocked("PIN"));
            Check("True away: the PIN ends it and everything comes back", !d.P.TrueAway && !d.P.Away && !d.R.Mute && !d.R.ScreenIsOff
                && !d.R.LockShown && d.R.Lit == 2 && !d.R.Awake && d.P.Screen == "on"
                && d.Events[d.Events.Count - 1].Contains("unlocked (PIN)"), d);

            // T4. Switched off from the phone: the camera watches again, the PIN gate stays.
            d = new Day(pin: true).Pass(60, Glance.NoFace); d.Note(d.P.SetTrueAway(true, "phone"));
            bool stopped = !d.R.Watching;
            d.Note(d.P.SetTrueAway(false, "phone"));
            bool watching = d.R.Watching && d.R.Armed && d.R.ScreenIsOff && !d.P.TrueAway && !d.R.Awake;
            d.Touch();
            Check("True away off from the phone: the glass gate stays, the watch comes back", stopped && watching && d.R.LockShown
                && d.Events[d.Events.Count - 2].Contains("true away off (phone)"), d);

            // T5. Switched off while the glass is up: the glass and the PIN gate stay.
            d = new Day(pin: true); d.Note(d.P.SetTrueAway(true, "phone")); d.Pass(10, Glance.Face).Touch();
            d.Note(d.P.SetTrueAway(false, "phone"));
            Check("True away off while the glass is up: the glass and the PIN gate stay", d.R.LockShown && d.R.Armed && d.P.Glass
                && !d.P.TrueAway, d);

            // T6. No PIN set: true away still mutes and blacks; the first touch brings everything back and ends it.
            d = new Day(pin: false); d.Note(d.P.SetTrueAway(true, "phone"));
            bool offNoPin = d.R.ScreenIsOff && d.R.Mute && !d.R.Armed;
            d.Pass(30, Glance.Face).Touch();
            Check("True away without a PIN: input brings everything back and ends it", offNoPin && !d.P.TrueAway && !d.R.ScreenIsOff
                && !d.R.Mute && !d.R.Awake && d.R.Looks == 0 && d.Events[d.Events.Count - 1].Contains("back (input)"), d);

            // T7. The away check switched off does not undo it.
            d = new Day(on: false); d.Note(d.P.SetTrueAway(true, "phone")); d.Pass(60, Glance.Face);
            Check("True away with the away check off stays on", d.P.TrueAway && d.R.ScreenIsOff && d.R.Mute && d.P.Away, d);

            // T8. Windows locked with the away check off: true away mutes; unlocking Windows ends it, no glances after.
            d = new Day(on: false, pin: true); d.Note(d.P.SetLocked(true)); d.Note(d.P.SetTrueAway(true, "phone"));
            bool mutedLocked = d.R.Mute && d.R.Lit == 0 && d.R.Awake;
            d.Pass(60, Glance.NoFace); d.Note(d.P.SetLocked(false)); d.Pass(5 * 60, Glance.NoFace);
            Check("True away while locked, away check off: muted; Windows unlock ends it, no glances", mutedLocked
                && !d.P.TrueAway && !d.R.Awake && !d.R.Mute && d.R.Lit == 2 && d.R.Looks == 0 && !d.P.Away, d);

            // T9. The same, with the away check switched on while locked: the unlock still ends it.
            d = new Day(on: false, pin: true); d.Note(d.P.SetLocked(true)); d.Note(d.P.SetTrueAway(true, "phone"));
            d.S.PresenceOn = true; d.Pass(60, Glance.NoFace); d.Note(d.P.SetLocked(false)); d.Touch();
            Check("True away while locked, away check switched on: Windows unlock ends it", !d.P.TrueAway && !d.R.Awake
                && !d.R.Mute && !d.P.Away, d);

            // T10. Away check on, locked, then true away: the unlock ends it and everything comes back.
            d = new Day(pin: true); d.Note(d.P.SetLocked(true)); d.Note(d.P.SetTrueAway(true, "phone")); d.Pass(60, Glance.NoFace);
            d.Note(d.P.SetLocked(false));
            Check("True away while locked, away check on: Windows unlock ends it", !d.P.TrueAway && !d.R.Awake && !d.R.Mute
                && d.R.Lit == 2 && !d.P.Away && d.R.Looks == 0, d);

            // P1. Unlocked from the phone while away: the phone watching means no glances; once it closes, away again.
            d = new Day(pin: true); d.Note(d.P.SetTrueAway(true, "phone")); d.Pass(60, Glance.NoFace);
            d.P.PhoneWatches(10); d.Note(d.P.Unlocked("PIN on the phone"));
            bool opened = !d.P.Away && !d.R.ScreenIsOff && !d.R.Mute;
            for (int i = 0; i < 60; i++) { d.P.PhoneWatches(10); d.Pass(4, Glance.NoFace); }
            bool stayed = !d.P.Away && d.R.Looks == 0;
            d.Pass(60, Glance.NoFace);
            Check("Phone unlocks and watches: no glances meanwhile; closed, the PC goes dark and locks again", opened && stayed
                && d.P.Away && d.R.ScreenIsOff && d.R.Armed, d);

            // P2. The phone watching never opens or holds up the lock itself.
            d = new Day(pin: true); d.Note(d.P.SetTrueAway(true, "phone"));
            for (int i = 0; i < 10; i++) { d.P.PhoneWatches(10); d.Pass(4, Glance.Face); }
            Check("Phone watching a locked PC: stays locked and dark", d.P.Armed && d.R.ScreenIsOff && d.P.TrueAway, d);

            // P3. Wrong PINs: phone and pad count together, 30 s after every fifth, one check at a time.
            {
                double t = 0;
                var tries = new Tries(() => t);
                var pad = new Pad(Pad.Step.Lock, 4, () => t, a => a(), tries);
                for (int i = 0; i < 3; i++) { tries.Begin(); tries.End(false); }
                bool one = tries.Begin() && !tries.Begin();
                tries.End(false);
                bool four = pad.Wrong == 4 && !pad.Waiting;
                tries.Miss();
                var later = new Pad(Pad.Step.Lock, 4, () => t, a => a(), tries);   // the glass went dark and came back
                bool waits = pad.Waiting && later.Waiting && Math.Abs(tries.WaitSeconds - 30) < 0.01;
                t = 31;
                bool over = !later.Waiting && later.Wrong == 5;
                tries.Begin(); tries.End(true);
                Check("Wrong PINs: phone and PC count together, wait after the fifth, the right one clears", one && four && waits && over
                    && tries.Wrong == 0, "   one at a time " + one + ", four " + four + ", waits " + waits + ", over " + over);
            }

            // The door: the phone's way in (through host.py). A door on a free port with a stand-in widget behind it.
            {
                int calls = 0;
                using (var door = new Door(0, "k3y", (meth, where, q, pin) =>
                {
                    calls++;
                    if (where == "/status") return new DoorReply(200, "{\"ok\":true}");
                    if (where == "/unlock") return new DoorReply(200, "{\"pin\":\"" + (pin ?? "none") + "\"}");
                    if (where == "/ceiling") return new DoorReply(Door.Param(q, "to") == "turbo" ? 200 : 400, "{\"to\":\"" + Door.Param(q, "to") + "\"}");
                    return new DoorReply(404, "{\"error\":\"not found\"}");
                }))
                {
                    string noKey = Ask(door.Port, "GET /status HTTP/1.1\r\nHost: x\r\n\r\n");
                    string wrongKey = Ask(door.Port, "GET /status HTTP/1.1\r\nX-Door-Key: nope\r\n\r\n");
                    int before = calls;
                    string ok = Ask(door.Port, "GET /status HTTP/1.1\r\nX-Door-Key: k3y\r\n\r\n");
                    string bad = Ask(door.Port, "POST /ceiling?to=nonsense HTTP/1.1\r\nX-Door-Key: k3y\r\nContent-Length: 0\r\n\r\n");
                    string good = Ask(door.Port, "POST /ceiling?a=1&to=turbo HTTP/1.1\r\nx-door-key: k3y\r\n\r\n");
                    string huge = Ask(door.Port, "GET /" + new string('x', 9000) + " HTTP/1.1\r\nX-Door-Key: k3y\r\n\r\n");
                    string other = Ask(door.Port, "GET /x HTTP/1.1\r\nX-Door-Key: k3y\r\n\r\n");
                    string again = Ask(door.Port, "GET /status HTTP/1.1\r\nX-Door-Key: k3y\r\n\r\n");
                    string pinned = Ask(door.Port, "POST /unlock HTTP/1.1\r\nX-Door-Key: k3y\r\nX-Pin: 2580\r\n\r\n");
                    string pinNoKey = Ask(door.Port, "POST /unlock HTTP/1.1\r\nX-Pin: 2580\r\n\r\n");
                    calls -= 1;
                    Check("Door: a PIN from the phone arrives, only with the key", pinned.EndsWith("{\"pin\":\"2580\"}")
                        && pinNoKey.StartsWith("HTTP/1.1 401"), "   with key " + pinned.Split('\r')[0] + ", without " + pinNoKey.Split('\r')[0]);
                    var story = new StringBuilder();
                    foreach (var ans in new[] { noKey, wrongKey, ok, bad, good, huge, other, again })
                        story.AppendLine("   " + (ans.Length == 0 ? "(hung up)" : ans.Split('\r')[0] + " ... " + ans.Substring(ans.LastIndexOf('\n') + 1)));
                    Check("Door: needs its key, passes requests on, refuses junk, keeps serving",
                        noKey.StartsWith("HTTP/1.1 401") && wrongKey.StartsWith("HTTP/1.1 401") && before == 0
                        && ok.StartsWith("HTTP/1.1 200") && ok.EndsWith("{\"ok\":true}") && ok.Contains("Content-Type: application/json")
                        && bad.StartsWith("HTTP/1.1 400") && good.StartsWith("HTTP/1.1 200") && good.EndsWith("{\"to\":\"turbo\"}")
                        && huge.StartsWith("HTTP/1.1 400") && other.StartsWith("HTTP/1.1 404") && again.StartsWith("HTTP/1.1 200")
                        && calls == 5 && Door.Json(new SortedDictionary<string, object> { { "a", "x\"y" }, { "b", 3 }, { "c", true } }) == "{\"a\":\"x\\\"y\",\"b\":3,\"c\":true}",
                        story.ToString().TrimEnd());
                }
            }

            // The door's hand-over to the widget's thread: done in time = its answer; not started in time = 503 busy, and
            // then it never runs late (the phone said "not done", so it must not happen anyway).
            {
                int ran = 0;
                Func<DoorReply> work = () => { ran++; return new DoorReply(200, "{}"); };
                DoorReply inTime = Door.Handoff(a => a(), work, 200);
                Action later = null;
                DoorReply late = Door.Handoff(a => later = a, work, 50);
                if (later != null) later();
                DoorReply gone = Door.Handoff(a => { throw new InvalidOperationException(); }, work, 50);
                Check("Door: a command not started in time is dropped, never run late", inTime.Code == 200 && late.Code == 503
                    && gone.Code == 503 && ran == 1, "   in time " + inTime.Code + ", late " + late.Code + ", gone " + gone.Code + ", ran " + ran + " time(s)");
            }

            BodyChecks();
            SeenChecks();
            PictureChecks();
            MemoryChecks();
            LessonChecks();
            TeachChecks();
            BeadHttpChecks();

            report.Insert(0, (failed == 0 ? "ALL PASSED" : failed + " FAILED") + "\r\n\r\n");
            File.WriteAllText(path, report.ToString(), new UTF8Encoding(false));
            return failed == 0 ? 0 : 1;
        }

        static bool Near(string line, double minutes, double tolerance)
        {
            double m;
            return double.TryParse(line.Trim().Split(' ')[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out m) && Math.Abs(m - minutes) <= tolerance;
        }
    }
}
