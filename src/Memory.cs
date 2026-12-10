using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ThermalGuard
{
    /// <summary>One kept glance: numbers only (body points and the desk fingerprint), never a picture.</summary>
    sealed class Example
    {
        public DateTime At;
        public bool Here;          // true: he was here; false: the place was empty
        public string How;         // which lesson kept it ("quick return 4 s", "teach: No, I'm here", ...)
        public int Doubts;         // "empty" only: quick returns it refused; the second one deletes it
        public float Person, Light;
        public float[] Points;     // 51 or null
        public float[] Print;      // 96
    }

    /// <summary>What the judges made of one glance without a face.</summary>
    sealed class Verdict
    {
        public bool Here;
        public string By = "none";   // "body" | "example" | "veto" | "cap" | "none"
        public int Percent;          // how sure it is that he is here, 0..100
        public double DHere = double.PositiveInfinity, DEmpty = double.PositiveInfinity;
    }

    /// <summary>
    /// The kept examples and the judge that uses them. A glance near an "empty" example is a miss whatever the body
    /// says (veto); a person score at or above the bar is here (body); a glance near a "here" example is here
    /// (example). Body and example alone hold the screen on only so long after the last sure sign (input or a face).
    /// Kept in teach\away-examples.json: local, never sent, deleted by Forget.
    /// </summary>
    sealed class Memory
    {
        public const int MaxPerLabel = 200;
        const double KeypointSeen = 0.3, PointScale = 0.25, NewRadius = 0.15, MinRadius = 0.05, MaxRadius = 0.30;

        readonly string file;
        readonly object gate = new object();
        readonly List<Example> examples = new List<Example>();
        double? radiusHere, radiusEmpty;
        Task lastSave = Task.FromResult(0);

        public Memory(string file)
        {
            this.file = file;
            if (file != null) Load();
        }

        public int HereCount { get { lock (gate) return examples.Count(e => e.Here); } }
        public int EmptyCount { get { lock (gate) return examples.Count(e => !e.Here); } }

        public Example[] Snapshot() { lock (gate) return examples.ToArray(); }

        public Verdict Judge(Seen s, double sinceSure, Settings st)
        {
            var v = new Verdict();
            double rHere, rEmpty;
            lock (gate)
            {
                foreach (var e in examples)
                {
                    double d = Distance(s, e);
                    if (e.Here) v.DHere = Math.Min(v.DHere, d); else v.DEmpty = Math.Min(v.DEmpty, d);
                }
                rHere = RadiusLocked(true);
                rEmpty = RadiusLocked(false);
            }
            v.Percent = (int)Math.Round(100 * Math.Max(Math.Max(s.Person, 0), Math.Max(0, 1 - v.DHere / (2 * rHere))));
            if (v.DEmpty <= rEmpty && v.DEmpty < v.DHere) { v.By = "veto"; return v; }
            if (s.Person >= st.AwayBodyBar)
            {
                if (sinceSure >= st.AwayBodyMaxMinutes * 60) { v.By = "cap"; return v; }
                v.Here = true; v.By = "body"; return v;
            }
            if (v.DHere <= rHere && v.DHere < v.DEmpty)
            {
                if (sinceSure >= st.AwayExampleMaxMinutes * 60) { v.By = "cap"; return v; }
                v.Here = true; v.By = "example"; return v;
            }
            return v;
        }

        /// <summary>
        /// Keeps the glance as "he was here". When it matches kept "empty" examples: his own answer (overrule) deletes
        /// them; a quick return only doubts them and keeps nothing (null), and an example doubted twice is deleted.
        /// No wrong "empty" example lasts beyond his saying so, or beyond two quick returns.
        /// </summary>
        public string LearnHere(Seen s, string how, bool overrule = false)
        {
            if (s == null || s.Print == null) return null;
            int dropped;
            bool kept;
            lock (gate)
            {
                double rEmpty = RadiusLocked(false);
                var near = examples.Where(e => !e.Here && Distance(s, e) <= rEmpty).ToList();
                if (!overrule) foreach (var e in near) e.Doubts++;
                var gone = overrule ? near : near.Where(e => e.Doubts >= 2).ToList();
                foreach (var e in gone) examples.Remove(e);
                dropped = gone.Count;
                if (dropped > 0) radiusHere = radiusEmpty = null;
                kept = gone.Count == near.Count;
                if (kept) Add(s, true, how);
            }
            SaveSoon();
            if (!kept) return null;
            return "kept as here (" + how + ")" + (dropped > 0 ? ", " + dropped + " empty example(s) it matched deleted" : "")
                + ", " + HereCount + " here / " + EmptyCount + " empty";
        }

        /// <summary>Keeps the glance as "the place was empty", deleting every "here" example it matches.</summary>
        public string LearnEmpty(Seen s, string how)
        {
            if (s == null || s.Print == null) return null;
            int dropped;
            lock (gate)
            {
                double rHere = RadiusLocked(true);
                dropped = examples.RemoveAll(e => e.Here && Distance(s, e) <= rHere);
                Add(s, false, how);
            }
            SaveSoon();
            return "kept as empty (" + how + ")" + (dropped > 0 ? ", " + dropped + " here example(s) it matched deleted" : "")
                + ", " + HereCount + " here / " + EmptyCount + " empty";
        }

        /// <summary>Deletes every kept example, the file, and the glance logs beside it.</summary>
        public void Forget()
        {
            lock (gate) { examples.Clear(); radiusHere = radiusEmpty = null; }
            WaitSaved();
            if (file == null) return;
            try { if (File.Exists(file)) File.Delete(file); } catch { }
            try
            {
                string dir = Path.GetDirectoryName(file);
                if (Directory.Exists(dir))
                    foreach (string f in Directory.GetFiles(dir, "glances-*.csv")) try { File.Delete(f); } catch { }
            }
            catch { }
        }

        public void WaitSaved()
        {
            Task t;
            lock (gate) t = lastSave;
            try { t.Wait(5000); } catch { }
        }

        public double Radius(bool here) { lock (gate) return RadiusLocked(here); }

        void Add(Seen s, bool here, string how)
        {
            examples.Add(new Example
            {
                At = DateTime.Now, Here = here, How = how ?? "", Person = Math.Max(0, s.Person), Light = s.Light,
                Points = s.Points == null ? null : (float[])s.Points.Clone(), Print = (float[])s.Print.Clone()
            });
            int over = examples.Count(e => e.Here == here) - MaxPerLabel;
            for (int i = 0; over > 0 && i < examples.Count; )
                if (examples[i].Here == here) { examples.RemoveAt(i); over--; } else i++;
            radiusHere = radiusEmpty = null;
        }

        double RadiusLocked(bool here)
        {
            double? cached = here ? radiusHere : radiusEmpty;
            if (cached.HasValue) return cached.Value;
            var same = examples.Where(e => e.Here == here).ToList();
            double r = NewRadius;
            if (same.Count >= 2)
            {
                var nearest = new double[same.Count];
                for (int i = 0; i < same.Count; i++)
                {
                    double best = double.PositiveInfinity;
                    for (int j = 0; j < same.Count; j++)
                        if (i != j) best = Math.Min(best, Distance(same[i].Print, same[i].Points, same[j].Print, same[j].Points));
                    nearest[i] = best;
                }
                Array.Sort(nearest);
                double median = nearest.Length % 2 == 1 ? nearest[nearest.Length / 2]
                    : (nearest[nearest.Length / 2 - 1] + nearest[nearest.Length / 2]) / 2;
                r = Math.Max(MinRadius, Math.Min(MaxRadius, 1.5 * median));
            }
            if (here) radiusHere = r; else radiusEmpty = r;
            return r;
        }

        public static double Distance(Seen s, Example e) { return Distance(s.Print, s.Points, e.Print, e.Points); }

        /// <summary>
        /// Half the fingerprint distance, half how far the body points moved; 0 the same, 1 nothing alike. With no body
        /// points on either side, the fingerprint alone (else two point-less glances would look twice as alike).
        /// </summary>
        static double Distance(float[] printA, float[] pointsA, float[] printB, float[] pointsB)
        {
            double print = printA == null || printB == null ? 1 : Fingerprint.Distance(printA, printB);
            if (!Visible(pointsA) && !Visible(pointsB)) return print;
            return 0.5 * print + 0.5 * PointsDistance(pointsA, pointsB);
        }

        static double PointsDistance(float[] a, float[] b)
        {
            bool anyA = Visible(a), anyB = Visible(b);
            if (!anyA && !anyB) return 0;
            if (!anyA || !anyB) return 1;
            double sum = 0; int n = 0;
            for (int j = 0; j < 17; j++)
            {
                if (a[j * 3 + 2] < KeypointSeen || b[j * 3 + 2] < KeypointSeen) continue;
                double dx = a[j * 3] - b[j * 3], dy = a[j * 3 + 1] - b[j * 3 + 1];
                sum += Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / PointScale);
                n++;
            }
            return n == 0 ? 1 : sum / n;
        }

        static bool Visible(float[] p)
        {
            if (p == null || p.Length != 51) return false;
            for (int j = 0; j < 17; j++) if (p[j * 3 + 2] >= KeypointSeen) return true;
            return false;
        }

        // --- the file -------------------------------------------------------------------------------------------

        void SaveSoon()
        {
            if (file == null) return;
            lock (gate)
            {
                var copy = examples.ToArray();
                var previous = lastSave;
                lastSave = previous.ContinueWith(_ => Write(copy), TaskScheduler.Default);
            }
        }

        void Write(Example[] all)
        {
            try
            {
                var list = all.Select(e => (object)new Dictionary<string, object>
                {
                    { "at", e.At.ToString("o", CultureInfo.InvariantCulture) }, { "here", e.Here }, { "how", e.How }, { "doubts", e.Doubts },
                    { "person", Round(e.Person) }, { "light", Round(e.Light) },
                    { "points", e.Points == null ? null : e.Points.Select(Round).ToArray() },
                    { "print", e.Print.Select(Round).ToArray() }
                }).ToList();
                string json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(
                    new Dictionary<string, object> { { "version", 1 }, { "examples", list } });
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                string tmp = file + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            }
            catch { }
        }

        static double Round(float v) { return Math.Round(v, 4); }

        void Load()
        {
            try
            {
                if (!File.Exists(file)) return;
                var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(file))
                    as Dictionary<string, object>;
                object list;
                if (root == null || !root.TryGetValue("examples", out list) || !(list is object[])) return;
                foreach (var o in (object[])list)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    try
                    {
                        var e = new Example
                        {
                            At = DateTime.Parse((string)d["at"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                            Here = (bool)d["here"], How = d.ContainsKey("how") ? (string)d["how"] ?? "" : "",
                            Doubts = d.ContainsKey("doubts") ? Convert.ToInt32(d["doubts"], CultureInfo.InvariantCulture) : 0,
                            Person = Convert.ToSingle(d["person"], CultureInfo.InvariantCulture),
                            Light = Convert.ToSingle(d["light"], CultureInfo.InvariantCulture),
                            Points = Floats(d.ContainsKey("points") ? d["points"] : null, 51),
                            Print = Floats(d["print"], 96)
                        };
                        if (e.Print != null) examples.Add(e);
                    }
                    catch { }   // a hand-edited example that does not read is skipped
                }
                foreach (bool label in new[] { true, false })
                {
                    int over = examples.Count(e => e.Here == label) - MaxPerLabel;
                    for (int i = 0; over > 0 && i < examples.Count; )
                        if (examples[i].Here == label) { examples.RemoveAt(i); over--; } else i++;
                }
            }
            catch { examples.Clear(); }   // broken or truncated: start empty; the next lesson rewrites it
        }

        static float[] Floats(object o, int count)
        {
            var a = o as object[];
            if (a == null || a.Length != count) return null;
            return a.Select(x => Convert.ToSingle(x, CultureInfo.InvariantCulture)).ToArray();
        }
    }
}
