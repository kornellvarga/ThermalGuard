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
    static class SelfTest
    {
        sealed class Run
        {
            public readonly Governor G;
            public double T;                     // seconds since the scenario started
            public readonly List<string> Switches = new List<string>();
            readonly Settings s = new Settings();

            public Run(Level start, Level max = Level.Turbo)
            {
                s.Ceiling = max;
                var asus = new Asus { ReadOnly = true };
                G = new Governor(s, asus);
                G.Start(start, false);
            }

            /// <summary>Holds the given heat for the given seconds, 2 s steps; records every switch.</summary>
            public Run Hold(double seconds, int cpu, double gpu, bool battery = false)
            {
                for (double t = 0; t < seconds; t += 2)
                {
                    Level before = G.Current;
                    G.Feed(2, battery, cpu, gpu);
                    T += 2;
                    if (G.Current != before)
                        Switches.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0,6:0.0} min  {1}", T / 60, G.LastSwitch));
                }
                return this;
            }

            /// <summary>The same heavy load for the given seconds; the lower the mode, the cooler it runs.</summary>
            public Run Busy(double seconds)
            {
                for (double t = 0; t < seconds; t += 2)
                {
                    if (G.Current == Level.Turbo) Hold(2, 96, 82);
                    else if (G.Current == Level.Performance) Hold(2, 91, 78);
                    else Hold(2, 86, 74);
                }
                return this;
            }

            public string Story() { return Switches.Count == 0 ? "   (no switches)" : "   " + string.Join("\r\n   ", Switches); }
        }

        /// <summary>A pretend laptop for the away check.</summary>
        sealed class FakeRoom : IRoom
        {
            public double Idle;
            public bool Video, Call, Pending, ScreenIsOff, Mute;
            public int Looks, Stored = 2, Lit = 2;
            public double IdleSeconds { get { return Idle; } }
            public bool DisplayWanted { get { return Video; } }
            public bool CameraInUse { get { return Call; } }
            public bool Looking { get { return Pending; } }
            public void StartLook() { Pending = true; Looks++; }
            public void ScreenOff() { ScreenIsOff = true; }
            public void ScreenOn() { ScreenIsOff = false; }
            public bool Muted { get { return Mute; } }
            public void SetMuted(bool m) { Mute = m; }
            public int Backlight { get { return Stored; } }   // the ASUS service's level does not change when we switch it
            public void SetBacklight(int level) { Lit = level; }
        }

        /// <summary>A stretch of time at the laptop: nobody touches it, every glance finds the same thing.</summary>
        sealed class Day
        {
            public readonly FakeRoom R = new FakeRoom();
            public readonly Presence P;
            public readonly List<string> Events = new List<string>();
            public double T;

            public Day(bool on = true) { P = new Presence(new Settings { PresenceOn = on }, R); P.Step(0); }

            public Day Pass(double seconds, int sees)
            {
                for (double t = 0; t < seconds; t += 2)
                {
                    R.Idle += 2; T += 2;
                    if (R.Pending) { R.Pending = false; Note(P.Answer(sees)); }   // a glance takes about 2 s
                    Note(P.Step(2));
                }
                return this;
            }

            public Day Touch() { R.Idle = 0; Note(P.Step(0)); return this; }
            public void Note(string e) { if (e != null) Events.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0,6:0.0} min  {1}", T / 60, e)); }
            public string Story() { return Events.Count == 0 ? "   (nothing happened, " + R.Looks + " glances)" : "   " + string.Join("\r\n   ", Events) + "\r\n   (" + R.Looks + " glances)"; }
        }

        static void Check(string name, bool ok, Day d)
        {
            if (!ok) failed++;
            report.AppendLine((ok ? "PASS  " : "FAIL  ") + name);
            report.AppendLine(d.Story());
        }

        static readonly StringBuilder report = new StringBuilder();
        static int failed;

        static void Check(string name, bool ok, Run r)
        {
            if (!ok) failed++;
            report.AppendLine((ok ? "PASS  " : "FAIL  ") + name);
            report.AppendLine(r.Story());
        }

        public static int Main(string path)
        {
            Log.Enabled = false;

            // 1. Heavy load, GPU under its limits: the Turbo budget runs out after 20 min, Performance, then
            //    Turbo again once the budget is back under 25 % (about 7.5 min later), while still busy.
            var r = new Run(Level.Turbo).Busy(40 * 60);
            Check("Hot Turbo leaves at 20 min and returns about 8 min later", r.Switches.Count >= 2
                && r.Switches[0].Contains("Turbo → Performance") && Near(r.Switches[0], 20, 0.2)
                && r.Switches[1].Contains("Performance → Turbo") && Near(r.Switches[1], 27.5, 1.2), r);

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

            // 9. Sleeping GPU (reads 0) never blocks Turbo.
            r = new Run(Level.Silent).Hold(5 * 60, 80, 0);
            Check("Asleep GPU: climbs Silent → Performance → Turbo", r.Switches.Count == 2
                && r.Switches[1].Contains("Performance → Turbo"), r);

            // Away check.
            // A. Walks away: two empty glances (idle 2:00 and 2:20), then sound, keyboard light and screen off;
            //    the first touch puts sound and light back.
            var d = new Day().Pass(5 * 60, Glance.NoFace);
            bool off = d.R.ScreenIsOff && d.R.Mute && d.R.Lit == 0;
            d.Touch();
            Check("Away: all off after two empty glances, back on the first touch", d.Events.Count == 2 && off
                && d.Events[0].Contains("away (no face 2x)") && Near(d.Events[0], 2.4, 0.1)
                && d.Events[1].Contains("back (input)") && !d.R.Mute && d.R.Lit == 2 && !d.R.ScreenIsOff, d);

            // B. Sitting still (reading, watching), face seen: nothing turns off.
            d = new Day().Pass(30 * 60, Glance.Face);
            Check("Face seen for 30 min: nothing turns off", d.Events.Count == 0 && d.R.Looks > 50 && !d.R.Mute, d);

            // C. Sound was already muted: it stays muted after coming back.
            d = new Day(); d.R.Mute = true; d.Pass(5 * 60, Glance.NoFace).Touch();
            Check("Muted before: stays muted after coming back", d.Events.Count == 2 && d.R.Mute
                && !d.Events[1].Contains("sound"), d);

            // D. A video keeps the screen on: no glances at all.
            d = new Day(); d.R.Video = true; d.Pass(30 * 60, Glance.NoFace);
            Check("Video playing: no glances, nothing off", d.Events.Count == 0 && d.R.Looks == 0, d);

            // E. Another app (a call) has the camera: no glances.
            d = new Day(); d.R.Call = true; d.Pass(30 * 60, Glance.NoFace);
            Check("Camera in a call: no glances, nothing off", d.Events.Count == 0 && d.R.Looks == 0, d);

            // F. Too dark to see: dark glances count only after 5 min without input, so away after the second one (5:22).
            d = new Day().Pass(10 * 60, Glance.Dark);
            Check("Dark room: away after 5 min idle and two dark glances, not before", d.Events.Count == 1
                && d.Events[0].Contains("dark") && Near(d.Events[0], 5.4, 0.1), d);

            // G. One empty glance, then a face again: stays.
            d = new Day().Pass(122, Glance.NoFace).Pass(10 * 60, Glance.Face);
            Check("One empty glance then a face: nothing off", d.Events.Count == 0, d);

            // H. Back during a glance: its empty answer does not count.
            d = new Day().Pass(140, Glance.NoFace);
            d.R.Idle = 0; d.Note(d.P.Step(0)); d.R.Pending = false; d.Note(d.P.Answer(Glance.NoFace));
            d.Pass(100, Glance.NoFace);
            Check("Touched while a glance ran: no false away", d.Events.Count == 0, d);

            // I. Windows locked: sound and light off at once (Windows handles the screen), back on unlock.
            d = new Day(); d.Note(d.P.SetLocked(true)); bool lockedOff = d.R.Mute && d.R.Lit == 0 && !d.R.ScreenIsOff;
            d.Pass(10 * 60, Glance.NoFace); d.Note(d.P.SetLocked(false));
            Check("Locked: sound and light off, back on unlock, no glances", lockedOff && d.Events.Count == 2
                && d.Events[1].Contains("back (unlocked)") && !d.R.Mute && d.R.Lit == 2 && d.R.Looks == 0, d);

            // J. Away check switched off: no glances.
            d = new Day(false).Pass(30 * 60, Glance.NoFace);
            Check("Away check off: no glances, nothing off", d.Events.Count == 0 && d.R.Looks == 0, d);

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
