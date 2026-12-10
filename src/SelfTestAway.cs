using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace ThermalGuard
{
    /// <summary>The away check's judges, lessons and teach mode: checks with made-up glances (no camera).</summary>
    static partial class SelfTest
    {
        /// <summary>A picture file as BGRA bytes, the layout the glance hands to the body judge.</summary>
        static byte[] Bgra(string file, out int w, out int h)
        {
            using (var b = new Bitmap(file))
                return Bgra(b, out w, out h);
        }

        static byte[] Bgra(Bitmap b, out int w, out int h)
        {
            w = b.Width; h = b.Height;
            var d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var px = new byte[w * h * 4];
                for (int y = 0; y < h; y++) Marshal.Copy(d.Scan0 + y * d.Stride, px, y * w * 4, w * 4);
                return px;
            }
            finally { b.UnlockBits(d); }
        }

        static byte[] Solid(int w, int h, byte b, byte g, byte r)
        {
            var px = new byte[w * h * 4];
            for (int i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255; }
            return px;
        }

        /// <summary>A grey 640×480 "room": a lit wall, a door frame, a desk edge; optionally a dark person-size shape.</summary>
        static byte[] Room(bool person, double gain = 1)
        {
            int w = 640, h = 480;
            var g = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double v = 150 + 30 * Math.Sin(x / 40.0);                     // soft wall light
                    if (x > 80 && x < 100) v = 60;                                  // door frame
                    if (y > 400) v = 90;                                            // desk
                    if (person && x > 220 && x < 420 && y > 160 && y < 400) v = 40; // someone sitting there
                    g[y * w + x] = (byte)Math.Max(0, Math.Min(255, v * gain));
                }
            return g;
        }

        static void SeenChecks()
        {
            var empty = Fingerprint.Of(Room(false), 640, 480);
            var empty2 = Fingerprint.Of(Room(false), 640, 480);
            var dim = Fingerprint.Of(Room(false, 0.5), 640, 480);
            var someone = Fingerprint.Of(Room(true), 640, 480);
            Check("Fingerprint: 96 numbers; the same room twice is the same", empty.Length == 96 && Fingerprint.Distance(empty, empty2) < 1e-6,
                "   length " + empty.Length + ", distance " + Fingerprint.Distance(empty, empty2));
            Check("Fingerprint: half the light, still the same room", Fingerprint.Distance(empty, dim) < 0.02,
                "   distance " + Fingerprint.Distance(empty, dim).ToString("0.0000"));
            Check("Fingerprint: someone in the chair is far from the empty room", Fingerprint.Distance(empty, someone) > 0.2,
                "   distance " + Fingerprint.Distance(empty, someone).ToString("0.0000"));
            Check("Fingerprint: a black frame is all zeros, far from any room, near another black frame",
                Fingerprint.Of(new byte[640 * 480], 640, 480).All(v => v == 0)
                && Fingerprint.Distance(new float[96], empty) == 1 && Fingerprint.Distance(new float[96], new float[96]) == 0, "");

            var pts = new float[51];
            for (int i = 0; i < 51; i++) pts[i] = i / 51f;
            var s = new Seen { Code = Glance.NoFace, Looked = 4, Faces = 0, Light = 77.25f, Person = 0.8125f, Points = pts, Print = someone };
            var back = Seen.Parse(s.ToLine());
            bool same = back != null && back.Code == 0 && back.Looked == 4 && back.Faces == 0 && Math.Abs(back.Light - 77.25f) < 1e-3
                && Math.Abs(back.Person - 0.8125f) < 1e-3 && back.Points.Length == 51 && back.Print.Length == 96
                && Enumerable.Range(0, 51).All(i => Math.Abs(back.Points[i] - pts[i]) < 1e-3)
                && Enumerable.Range(0, 96).All(i => Math.Abs(back.Print[i] - someone[i]) < 1e-3);
            Check("Seen: the glance's line carries every number (3 decimals)", same, "   " + s.ToLine().Substring(0, 60) + "...");
            var face = Seen.Parse(new Seen { Code = Glance.Face, Looked = 1, Faces = 1, Light = 80 }.ToLine());
            Check("Seen: a face glance has no body or fingerprint", face != null && face.Code == 1 && face.Person < 0 && face.Points == null && face.Print == null, "");
            string noisy = "2026-12-10 15:59:29.97 [V:onnxruntime:Default, env.cc:885] Found total 20 core(s)\r\ncore 1 consist of logical processors: 1 2\r\n"
                + s.ToLine() + "\r\n";
            var amid = Seen.Parse(noisy);
            Check("Seen: found among ONNX Runtime's log lines", amid != null && Math.Abs(amid.Person - 0.8125f) < 1e-3, "");
            string line = s.ToLine();
            Check("Seen: a broken line is no data", Seen.Parse(line.Substring(0, line.Length / 2)) == null && Seen.Parse("") == null
                && Seen.Parse(null) == null && Seen.Parse("SEEN 1 x y") == null, "");
        }

        static Seen MadeUp(float person, bool points, float[] print, float light = 80)
        {
            var s = new Seen { Code = Glance.NoFace, Looked = 4, Faces = 0, Light = light, Person = person, Print = print };
            if (points)
            {
                s.Points = new float[51];
                for (int i = 0; i < 17; i++) { s.Points[i * 3] = 0.3f + i * 0.02f; s.Points[i * 3 + 1] = 0.2f + i * 0.04f; s.Points[i * 3 + 2] = 0.9f; }
            }
            return s;
        }

        static Seen With(Seen s, float person) { var c = Seen.Parse(s.ToLine()); c.Person = person; return c; }

        static float[] RandomPrint(int seed)
        {
            var r = new Random(seed);
            var f = new float[96];
            for (int i = 0; i < 96; i++) f[i] = (float)r.NextDouble();
            return f;
        }

        static string TempFile(string name)
        {
            string dir = Path.Combine(Path.GetTempPath(), "tg-teach-" + Process.GetCurrentProcess().Id + "-" + name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "away-examples.json");
        }

        static void MemoryChecks()
        {
            var st = new Settings();
            var a = MadeUp(0.8f, true, Fingerprint.Of(Room(true), 640, 480));
            var b = MadeUp(0f, false, Fingerprint.Of(Room(false), 640, 480));
            var a3 = With(a, 0.3f);
            double ab = Memory.Distance(a, new Example { Here = true, Person = b.Person, Points = b.Points, Print = b.Print });
            Check("Memory: the two made-up glances are far apart", ab > 0.5, "   distance " + ab.ToString("0.000"));

            Func<Verdict, string> show = v => "   here " + v.Here + " by " + v.By + ", " + v.Percent + " %, dHere "
                + v.DHere.ToString("0.000") + ", dEmpty " + v.DEmpty.ToString("0.000");
            var m = new Memory(null);
            var v1 = m.Judge(a, 60, st);
            Check("Memory: a person in the chair is here (body)", v1.Here && v1.By == "body" && v1.Percent == 80, show(v1));
            var v2 = m.Judge(a3, 60, st);
            Check("Memory: a weak person score alone is a miss", !v2.Here && v2.By == "none", show(v2));

            m = new Memory(null);
            string learned = m.LearnHere(a3, "test");
            var v3 = m.Judge(a3, 60, st);
            Check("Memory: a kept 'here' example makes the same glance here (example)", learned != null && v3.Here && v3.By == "example"
                && v3.Percent == 100, show(v3));
            var v3b = m.Judge(a3, 3 * 60 + 1, st);
            var v3c = m.Judge(a3, 179, st);
            Check("Memory: an example alone counts for 3 minutes since the last sure sign", !v3b.Here && v3b.By == "cap" && v3c.Here,
                show(v3b) + "\r\n" + show(v3c));

            m = new Memory(null);
            m.LearnEmpty(a, "test");
            var v4 = m.Judge(With(a, 0.9f), 60, st);
            Check("Memory: a kept 'empty' example vetoes even a strong person score", !v4.Here && v4.By == "veto", show(v4));
            var v5 = new Memory(null).Judge(a, 15 * 60 + 1, st);
            Check("Memory: the body counts for 15 minutes since the last sure sign", !v5.Here && v5.By == "cap", show(v5));

            m = new Memory(null);
            m.LearnEmpty(b, "test");
            string refused = m.LearnHere(b, "test");
            Check("Memory: a 'here' lesson on what was taught as empty is refused", refused == null && m.HereCount == 0 && m.EmptyCount == 1,
                "   here " + m.HereCount + ", empty " + m.EmptyCount);
            m = new Memory(null);
            string kept = m.LearnHere(b, "test");
            m.LearnEmpty(b, "test");
            Check("Memory: a long absence deletes the 'here' examples it matches", kept != null && m.HereCount == 0 && m.EmptyCount == 1,
                "   here " + m.HereCount + ", empty " + m.EmptyCount);

            m = new Memory(null);
            for (int i = 0; i < 205; i++) m.LearnHere(MadeUp(0.2f, false, RandomPrint(i)), "n" + i);
            var all = m.Snapshot();
            Check("Memory: keeps the newest 200 per label", m.HereCount == 200 && all[0].How == "n5" && all[all.Length - 1].How == "n204",
                "   here " + m.HereCount + ", oldest " + all[0].How);

            string file = TempFile("roundtrip");
            m = new Memory(file);
            m.LearnHere(a3, "quick return 4 s");
            m.LearnEmpty(b, "long away 6 min");
            m.WaitSaved();
            var back = new Memory(file);
            var e = back.Snapshot();
            bool same = back.HereCount == 1 && back.EmptyCount == 1 && e.Length == 2 && e[0].Here && e[0].How == "quick return 4 s"
                && Math.Abs(e[0].Person - 0.3f) < 1e-3 && e[0].Points.Length == 51 && Math.Abs(e[0].Points[3] - a3.Points[3]) < 1e-3
                && e[0].Print.Length == 96 && Math.Abs(e[0].Print[7] - a3.Print[7]) < 1e-3 && !e[1].Here && e[1].Points == null
                && Math.Abs((e[0].At - DateTime.Now).TotalMinutes) < 1;
            Check("Memory: saved and loaded again, the same examples", same, "   " + back.HereCount + " here, " + back.EmptyCount + " empty");

            string broken = TempFile("broken");
            File.WriteAllText(broken, "{\"examples\":[{\"here\":true,");
            Memory loaded = null; string err = null;
            try { loaded = new Memory(broken); } catch (Exception x) { err = x.Message; }
            bool rewritten = false;
            if (loaded != null)
            {
                loaded.LearnHere(a3, "test");
                loaded.WaitSaved();
                rewritten = new Memory(broken).HereCount == 1;
            }
            Check("Memory: a broken examples file starts empty and is rewritten on the next lesson",
                err == null && loaded != null && rewritten, "   " + (err ?? "rewritten " + rewritten));

            string forget = TempFile("forget");
            string folder = Path.GetDirectoryName(forget);
            File.WriteAllText(Path.Combine(folder, "glances-2026-12-10.csv"), "time,code\r\n");
            File.WriteAllText(Path.Combine(folder, "keep.txt"), "not ours");
            m = new Memory(forget);
            m.LearnHere(a3, "test");
            m.Forget();
            Check("Memory: Forget deletes the examples and the glance logs, nothing else", m.HereCount == 0 && !File.Exists(forget)
                && Directory.GetFiles(folder, "glances-*.csv").Length == 0 && File.Exists(Path.Combine(folder, "keep.txt")), "");
        }

        static void LessonChecks()
        {
            var a = MadeUp(0.8f, true, Fingerprint.Of(Room(true), 640, 480));
            var b = MadeUp(0f, false, Fingerprint.Of(Room(false), 640, 480));
            Func<Day, string> last = d => d.Events.Count == 0 ? "" : d.Events[d.Events.Count - 1];

            var q = new Day().PassUntilAway(Glance.NoFace, b).Pass(2, Glance.NoFace, b).Touch();
            Check("Lessons: back by input within 10 s of a switch-off = kept as here", q.M.HereCount == 1 && last(q).Contains("learned"), q);
            q = new Day().PassUntilAway(Glance.NoFace, b).Pass(6, Glance.NoFace, b).See();
            Check("Lessons: seen again within 10 s of a switch-off = kept as here", q.M.HereCount == 1 && last(q).Contains("learned"), q);
            q = new Day().PassUntilAway(Glance.NoFace, b).Pass(30, Glance.NoFace, b).Touch();
            Check("Lessons: back after 30 s = no lesson", q.M.HereCount == 0 && q.M.EmptyCount == 0, q);
            q = new Day().PassUntilAway(Glance.NoFace, b).Pass(5 * 60 + 2, Glance.NoFace, b);
            int once = q.Events.Count(e => e.Contains("kept as empty"));
            q.Pass(10 * 60, Glance.NoFace, b);
            Check("Lessons: away 5 min = kept as empty, once", q.M.EmptyCount == 1 && once == 1
                && q.Events.Count(e => e.Contains("kept as empty")) == 1 && q.M.HereCount == 0, q);
            q = new Day(pin: true, lockAfter: 20).PassUntilAway(Glance.NoFace, b).Pass(5 * 60 + 2, Glance.NoFace, b);
            Check("Lessons: away 5 min with the glass lock armed = still kept as empty", q.M.EmptyCount == 1, q);
            q = new Day(pin: true, lockAfter: 20).PassUntilAway(Glance.NoFace, b).Pass(60, Glance.NoFace, b).Touch().Pass(5 * 60, Glance.NoFace, b);
            Check("Lessons: back at the glass for the PIN is not an empty chair", q.M.EmptyCount == 0
                && q.Events.Any(e => e.Contains("glass lock (input)")), q);

            q = new Day().Pass(10 * 60, Glance.NoFace, a);
            if (q.R.Pending) { q.R.Pending = false; q.Note(q.P.Answer(Glance.NoFace, a)); }   // read the card between glances
            string live = q.P.Live();
            Check("Lessons: a person in the chair keeps the screen on (body)", q.Events.Count == 0 && !q.R.ScreenIsOff && live.Contains("body 80 %")
                && q.P.LastVerdict != null && q.P.LastVerdict.By == "body", q.Story() + "\r\n   hover: " + live);
            q = new Day().Pass(16 * 60, Glance.NoFace, a);
            Check("Lessons: the body alone holds for 15 min without input, then away", q.P.Away && q.Events.Count == 1
                && Near(q.Events[0], 15, 0.4) && q.P.LastVerdict.By == "cap", q);

            q = new Day();
            q.S.AwayMisses = 2;
            for (int i = 0; i < 30 && q.R.Looks == 0; i++) q.Pass(2, Glance.NoFace, b);
            q.Pass(2, Glance.NoFace, b);
            q.Note(q.P.SetLocked(true));
            q.Pass(4, Glance.NoFace, b);
            q.Note(q.P.SetLocked(false));
            Check("Lessons: away by Windows' lock, back in 4 s = no lesson", q.M.HereCount == 0 && q.Events.Count == 2, q);

            string folder = Path.GetDirectoryName(TempFile("glancelog"));
            q = new Day();
            q.P.LogFolder = folder;
            q.Pass(60, Glance.NoFace, a);
            string log = Path.Combine(folder, "glances-" + DateTime.Now.ToString("yyyy-MM-dd") + ".csv");
            string[] lines = File.Exists(log) ? File.ReadAllLines(log) : new string[0];
            Check("Lessons: every glance is one line of numbers in the teach folder, glances-<day>.csv", lines.Length >= 2
                && lines[0] == "time,code,looked,faces,light,person,dHere,dEmpty,by,here" && lines[1].Contains(",0,4,0,80,0.8,-,-,body,1"),
                "   " + string.Join("\r\n   ", lines.Take(3)));
        }

        static void BodyChecks()
        {
            // The pure parts first: they need no models.
            {
                float k;
                var t = Body.Letterbox(Solid(200, 100, 10, 20, 30), 200, 100, 416, out k);
                int plane = 416 * 416;
                bool ok = Math.Abs(k - 2.08f) < 1e-4 && t.Length == 3 * plane
                    && t[0] == 10 && t[plane] == 20 && t[2 * plane] == 30            // B, G, R of pixel (0,0)
                    && t[415 * 416 + 0] == 114 && t[2 * plane + 415 * 416] == 114;   // below the picture: padding
                Check("Body: letterbox keeps the ratio, BGR planes, pads with 114", ok,
                    "   k " + k + ", first B/G/R " + t[0] + "/" + t[plane] + "/" + t[2 * plane] + ", pad " + t[415 * 416]);
            }
            {
                var sx = new float[17 * 384];
                var sy = new float[17 * 512];
                sx[192] = 0.9f; sy[256] = 0.8f;   // keypoint 0: the middle of the crop
                var p = Body.DecodeSimcc(sx, sy, 320, 240, 150, 200, 640, 480);
                bool ok = p.Length == 51 && Math.Abs(p[0] - 0.5f) < 1e-4 && Math.Abs(p[1] - 0.5f) < 1e-4 && Math.Abs(p[2] - 0.8f) < 1e-4;
                Check("Body: a SimCC peak in the middle maps to the crop's centre, score = the lower peak", ok,
                    "   x " + p[0] + " y " + p[1] + " score " + p[2]);
            }
            {
                string empty = Path.Combine(Path.GetTempPath(), "tg-nomodels-" + Process.GetCurrentProcess().Id);
                Directory.CreateDirectory(empty);
                BodySeen none = null; string err = null;
                try { none = Body.RunIn(empty, Solid(64, 48, 1, 2, 3), 64, 48); } catch (Exception e) { err = e.Message; }
                Check("Body: no models = no body data, never an error", none == null && err == null, "   " + (err ?? "null"));
                File.WriteAllText(Path.Combine(empty, "person.onnx"), "not a model");
                File.WriteAllText(Path.Combine(empty, "body.onnx"), "not a model either");
                BodySeen corrupt = null; err = null;
                try { corrupt = Body.RunIn(empty, Solid(64, 48, 1, 2, 3), 64, 48); } catch (Exception e) { err = e.Message; }
                Check("Body: a corrupt model = no body data, never an error", corrupt == null && err == null, "   " + (err ?? "null"));
            }

            string sample = Path.Combine(Body.Folder, "sample_person.jpg");
            if (!File.Exists(Path.Combine(Body.Folder, "person.onnx")) || !File.Exists(sample))
            {
                report.AppendLine("SKIP  Body models: not in " + Body.Folder + " (run tools\\get_models.ps1)");
                return;
            }
            {
                int w, h;
                var px = Bgra(sample, out w, out h);
                var sw = Stopwatch.StartNew();
                var b = Body.Run(px, w, h);
                long ms = sw.ElapsedMilliseconds;
                int visible = 0;
                if (b != null && b.Points != null) for (int i = 0; i < 17; i++) if (b.Points[i * 3 + 2] >= 0.3f) visible++;
                bool ok = b != null && b.Person >= 0.8f && visible >= 10 && b.Points[1] < b.Points[11 * 3 + 1];
                Check("Body: the sample skier is a person with her body points (nose above hip)", ok, b == null ? "   null" :
                    "   person " + b.Person.ToString("0.00") + ", " + visible + " points seen, nose y " + b.Points[1].ToString("0.00")
                    + ", left hip y " + b.Points[34].ToString("0.00") + ", " + ms + " ms with loading");
            }
            {
                var sw = Stopwatch.StartNew();
                var b = Body.Run(Solid(640, 480, 114, 114, 114), 640, 480);
                long ms = sw.ElapsedMilliseconds;
                Check("Body: a flat grey frame has nobody in it", b != null && b.Person < 0.1f,
                    b == null ? "   null" : "   person " + b.Person.ToString("0.00") + ", " + ms + " ms");
            }
        }
    }
}
