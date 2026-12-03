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
