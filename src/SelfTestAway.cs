using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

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

            float[] shortPrint = null; string shortErr = null;
            try { shortPrint = Fingerprint.Of(new byte[10], 640, 480); } catch (Exception x) { shortErr = x.GetType().Name; }
            Check("Fingerprint: a frame buffer shorter than its size = no fingerprint, never an error", shortErr == null && shortPrint != null
                && shortPrint.Length == 96 && shortPrint.All(v => v == 0), "   " + (shortErr ?? "zeros"));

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

            var noPointsA = MadeUp(0f, false, Fingerprint.Of(Room(true), 640, 480));
            double both = Memory.Distance(noPointsA, new Example { Here = false, Print = b.Print });
            double print = Fingerprint.Distance(noPointsA.Print, b.Print);
            Check("Memory: two glances without body points are as far apart as their fingerprints", Math.Abs(both - print) < 1e-6,
                "   distance " + both.ToString("0.000") + ", fingerprints " + print.ToString("0.000"));

            m = new Memory(null);
            m.LearnEmpty(b, "test");
            string refused = m.LearnHere(b, "test");
            Check("Memory: a 'here' lesson on what was taught as empty is refused", refused == null && m.HereCount == 0 && m.EmptyCount == 1,
                "   here " + m.HereCount + ", empty " + m.EmptyCount);
            string second = m.LearnHere(b, "test");
            Check("Memory: refused twice on the same empty example = that example goes, here is kept", second != null && m.HereCount == 1
                && m.EmptyCount == 0, "   here " + m.HereCount + ", empty " + m.EmptyCount);
            m = new Memory(null);
            m.LearnEmpty(b, "test");
            string told = m.LearnHere(b, "teach: No, I'm here", true);
            Check("Memory: his own 'No, I'm here' overrules an empty example at once", told != null && m.HereCount == 1 && m.EmptyCount == 0,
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

            q = new Day().Pass(21 * 60, Glance.NoFace, a);
            bool capped = q.P.Away;
            q.Touch().Pass(60, Glance.NoFace, a);
            Check("Lessons: switched off by the 15 min limit while he reads = no 'empty' lesson; touched, his pose is here again",
                capped && q.M.EmptyCount == 0 && !q.P.Away, q);
            q = new Day();
            q.M.LearnEmpty(b, "test");
            q.PassUntilAway(Glance.NoFace, b).Pass(2, Glance.NoFace, b).Touch();
            bool firstRefused = q.M.EmptyCount == 1 && q.M.HereCount == 0;
            q.PassUntilAway(Glance.NoFace, b).Pass(2, Glance.NoFace, b).Touch();
            Check("Lessons: two quick returns on a glance taught as empty = that example goes, here is kept", firstRefused
                && q.M.EmptyCount == 0 && q.M.HereCount == 1, q);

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

        static void PictureChecks()
        {
            var frame = Solid(640, 480, 90, 90, 90);
            var nobody = new BodySeen { Person = 0.02f, Points = new float[51] };
            var someone = new BodySeen { Person = 0.81f, Box = new[] { 0.3f, 0.2f, 0.7f, 0.95f }, Points = new float[51] };
            for (int k = 0; k < 17; k++) { someone.Points[k * 3] = 0.5f; someone.Points[k * 3 + 1] = 0.5f; someone.Points[k * 3 + 2] = 0.9f; }
            byte[] plain = Snapshot.Jpeg(frame, 640, 480, nobody);
            byte[] marked = Snapshot.Jpeg(frame, 640, 480, someone);
            int pw = 0, ph = 0;
            Color centrePlain = Color.Empty, centreMarked = Color.Empty;
            try
            {
                using (var a = new Bitmap(new MemoryStream(plain))) { pw = a.Width; ph = a.Height; centrePlain = a.GetPixel(160, 120); }
                using (var m = new Bitmap(new MemoryStream(marked))) centreMarked = m.GetPixel(160, 120);
            }
            catch { }
            Check("Picture: the judged frame becomes a small JPEG in memory, 320 x 240 and under 40 KB",
                plain != null && plain.Length > 2 && plain[0] == 0xFF && plain[1] == 0xD8 && pw == 320 && ph == 240 && plain.Length < 40000,
                "   " + (plain == null ? "none" : plain.Length + " bytes, " + pw + " x " + ph));
            Check("Picture: the body points it judged are drawn on it", marked != null && Math.Abs(centreMarked.G - centrePlain.G) > 60,
                "   centre without points " + centrePlain + ", with points " + centreMarked);
            byte[] none = null;
            string err = null;
            try { none = Snapshot.Jpeg(new byte[10], 640, 480, someone); } catch (Exception x) { err = x.GetType().Name; }
            Check("Picture: a frame buffer shorter than its size = no picture, never an error", none == null && err == null, "   " + (err ?? "none"));

            string said = "noise line\r\n" + Seen.PictureLine(plain) + "\r\n" + new Seen { Code = Glance.NoFace, Looked = 4, Light = 80 }.ToLine() + "\r\n";
            byte[] back = Seen.PictureIn(said);
            Seen parsed = Seen.Parse(said);
            Check("Picture: one PICTURE line on the glance's output, read back whole; the SEEN line still reads",
                back != null && plain != null && back.SequenceEqual(plain) && parsed != null && parsed.Code == Glance.NoFace
                && Seen.PictureIn("SEEN 1 0 4 0 80") == null && Seen.PictureIn("PICTURE not-base64!") == null,
                "   " + (back == null ? "nothing read" : back.Length + " bytes"));
        }

        /// <summary>A pretend bead: a test answers for him by setting State and Choice.</summary>
        sealed class FakeBead : IBead
        {
            public string State { get; set; }
            public string Choice { get; set; }
            public bool NapOn { get; set; }
            public bool Down;
            public int Asked, Withdrawn;
            public string Text;
            public byte[] Picture;
            public void Ask(string text, string[] choices, int ttl, byte[] picture = null)
            {
                Asked++; Text = text; Picture = picture; Choice = null; State = Down ? "failed" : "open";
            }
            public void Withdraw() { Withdrawn++; State = "gone"; }
            public void Reset() { State = null; Choice = null; }
            public void Says(string choice) { State = "answered"; Choice = choice; }
        }

        static void TeachChecks()
        {
            var b = MadeUp(0f, false, Fingerprint.Of(Room(false), 640, 480));
            Func<Day, Day> ask = d => { for (int i = 0; i < 1800 && d.B.Asked == 0 && !d.P.Away; i++) d.Pass(2, Glance.NoFace, b); return d; };
            Func<Day, string> story = d => d.Story() + "\r\n   bead: asked " + d.B.Asked + ", withdrawn " + d.B.Withdrawn + ", state " + (d.B.State ?? "-")
                + "; kept " + d.M.HereCount + " here / " + d.M.EmptyCount + " empty";

            var pic = new byte[] { 0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9 };
            var qp = new Day(teach: true);
            qp.Picture = pic;
            ask(qp);
            Check("Teach: in teach mode each glance brings its picture; the question carries it to the bead",
                qp.R.LookPicture && qp.B.Asked == 1 && qp.B.Picture == pic, story(qp));
            var qn = new Day();
            qn.Picture = pic;
            qn.PassUntilAway(Glance.NoFace, b);
            Check("Teach: without teach mode no glance brings a picture and nothing is asked",
                !qn.R.LookPicture && qn.B.Asked == 0 && qn.B.Picture == null && qn.P.Away, story(qn));
            var qo = new Day(teach: true);
            qo.S.AwayTeachPicture = false;
            ask(qo);
            Check("Teach: AwayTeachPicture=false = the question comes without a picture", !qo.R.LookPicture && qo.B.Asked == 1
                && qo.B.Picture == null, story(qo));
            Check("Settings: teach mode shows the picture unless switched off (AwayTeachPicture)", new Settings().AwayTeachPicture, "");

            var q = ask(new Day(teach: true));
            string live = q.P.Live();
            Check("Teach: an empty glance asks on the bead first, screen still on", q.B.Asked == 1 && q.P.Asking && !q.P.Away && !q.R.ScreenIsOff
                && q.B.Text == "I wanted to switch off the screen. Was I right?" && live.StartsWith("asking on the bead"), story(q) + "\r\n   hover: " + live);
            q.Pass(4, Glance.NoFace, b);
            Check("Teach: no glance while the question is open", q.R.Looks == 1 && q.B.Asked == 1, story(q));

            q = new Day(teach: true);
            q.M.LearnEmpty(b, "a wrong phone yes");
            ask(q);
            q.B.Says("No, I'm here");
            q.Pass(60, Glance.NoFace, b);
            Check("Teach: 'No, I'm here' on a glance taught as empty overrules it, no more questions", q.M.HereCount == 1 && q.M.EmptyCount == 0
                && q.B.Asked == 1 && !q.P.Away, story(q));

            q = ask(new Day(teach: true));
            q.B.Says("No, I'm here");
            q.Pass(2, Glance.NoFace, b);
            int looks = q.R.Looks;
            q.Pass(8, Glance.NoFace, b);
            bool waited = q.R.Looks == looks;
            q.Pass(4, Glance.NoFace, b);
            Check("Teach: 'No, I'm here' keeps it as here, no switch-off, next glance 10 s later", q.M.HereCount == 1 && !q.P.Away && waited
                && q.R.Looks == looks + 1 && q.B.Asked == 1, story(q));

            q = ask(new Day(teach: true));
            q.B.Says("Yes, switch off");
            q.Pass(2, Glance.NoFace, b);
            Check("Teach: 'Yes' with no touch (the phone) = switch off, kept as empty", q.P.Away && q.R.ScreenIsOff && q.M.EmptyCount == 1
                && q.M.HereCount == 0, story(q));

            q = ask(new Day(teach: true)).Pass(2, Glance.NoFace, b).Touch().Pass(2, Glance.NoFace, b);
            q.B.Says("Yes, switch off");
            q.Pass(2, Glance.NoFace, b);
            Check("Teach: 'Yes' clicked at the desk = switch off, nothing kept", q.P.Away && q.R.ScreenIsOff && q.M.EmptyCount == 0
                && q.M.HereCount == 0, story(q));

            q = ask(new Day(teach: true)).Pass(2, Glance.NoFace, b).Touch().Pass(6, Glance.NoFace, b);
            Check("Teach: a touch within 10 s and no answer in 5 s = question withdrawn, kept as here", !q.P.Asking && !q.P.Away
                && q.B.Withdrawn == 1 && q.M.HereCount == 1, story(q));
            q = ask(new Day(teach: true)).Pass(14, Glance.NoFace, b).Touch().Pass(6, Glance.NoFace, b);
            Check("Teach: a touch after 10 s and no answer = withdrawn, nothing kept", !q.P.Asking && !q.P.Away
                && q.B.Withdrawn == 1 && q.M.HereCount == 0, story(q));

            q = ask(new Day(teach: true)).Pass(20, Glance.NoFace, b);
            bool timedOut = q.P.Away && q.R.ScreenIsOff && q.B.Withdrawn == 1;
            q.Pass(2, Glance.NoFace, b).Touch();
            Check("Teach: no answer in 20 s = switched off as before; back 3 s later = kept as here", timedOut && q.M.HereCount == 1, story(q));

            q = new Day(teach: true);
            q.B.NapOn = true;
            q.PassUntilAway(Glance.NoFace, b);
            Check("Teach: during his nap no question, away at once", q.P.Away && q.B.Asked == 0, story(q));

            q = new Day(teach: true);
            q.B.Down = true;
            for (int i = 0; i < 3; i++) q.PassUntilAway(Glance.NoFace, b).Pass(30, Glance.NoFace, b).Touch();
            Check("Teach: bead refuses (wrong key, host down) = away as before, said once", q.B.Asked == 3
                && q.Events.Count(e => e.Contains("bead unreachable")) == 1 && q.Events.Count(e => e.StartsWith("away") || e.Contains("  away")) == 3, story(q));

            q = ask(new Day(teach: true));
            q.Note(q.P.SetLocked(true));
            Check("Teach: Windows locked while asking = withdrawn, nothing kept, away (locked)", !q.P.Asking && q.P.Away && q.B.Withdrawn == 1
                && q.M.HereCount == 0 && q.M.EmptyCount == 0 && q.Events.Any(e => e.Contains("away (locked)")), story(q));
            q = ask(new Day(teach: true));
            q.Note(q.P.SetTrueAway(true, "phone"));
            Check("Teach: true away while asking = withdrawn, nothing kept", !q.P.Asking && q.P.TrueAway && q.B.Withdrawn == 1
                && q.M.HereCount == 0 && q.M.EmptyCount == 0, story(q));

            q = ask(new Day(teach: true, pin: true));
            q.Note(q.P.LockNow());
            Check("Teach: Lock now while asking = withdrawn, the glass as before", !q.P.Asking && q.P.Glass && q.B.Withdrawn == 1, story(q));
            q = ask(new Day(teach: true));
            q.Note(q.P.Release());
            Check("Teach: the widget closing while asking = withdrawn", !q.P.Asking && q.B.Withdrawn == 1, story(q));

            q = new Day().PassUntilAway(Glance.NoFace, b);
            Check("Teach: off = never asks", q.P.Away && q.B.Asked == 0, story(q));

            var person = MadeUp(0.8f, true, Fingerprint.Of(Room(true), 640, 480));
            q = new Day(teach: true);
            q.M.LearnHere(b, "test");
            q.Pass(30, Glance.NoFace, person);
            string here = q.P.HereLine();
            var plain = new Day().Pass(30, Glance.Face);
            Check("Card: the Here row shows the score, how, teaching and what it kept", here == "80 % · body · teaching · kept 1 here, 0 empty"
                && plain.P.HereLine() == "face" && new Day().P.HereLine() == "no glance yet", "   '" + here + "', '" + plain.P.HereLine() + "'");
        }

        /// <summary>A pretend Bead host on a free local port: answers each request with what the handler returns.</summary>
        sealed class FakeHost : IDisposable
        {
            readonly System.Net.Sockets.TcpListener listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            public readonly List<string> Seen = new List<string>();   // "METHOD path | cookie | body"
            public readonly List<Tuple<string, string, byte[]>> Raw = new List<Tuple<string, string, byte[]>>();   // ("METHOD path", type, body)
            public Func<string, string, string, string> Answer;     // (method, path, cookie) -> "401", "404" or a JSON body
            public int Port { get { return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; } }

            public FakeHost()
            {
                listener.Start();
                new System.Threading.Thread(Serve) { IsBackground = true }.Start();
            }

            void Serve()
            {
                while (true)
                {
                    System.Net.Sockets.TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch { return; }
                    try
                    {
                        using (c)
                        {
                            var n = c.GetStream();
                            var head = new StringBuilder();
                            while (!head.ToString().EndsWith("\r\n\r\n")) { int x = n.ReadByte(); if (x < 0) break; head.Append((char)x); }
                            string[] lines = head.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None);
                            string[] first = lines[0].Split(' ');
                            string cookie = "", expect = "", type = "";
                            int length = 0;
                            foreach (string l in lines)
                            {
                                if (l.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) cookie = l.Substring(7).Trim();
                                if (l.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase)) expect = l.Substring(7).Trim();
                                if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(l.Substring(15).Trim());
                                if (l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)) type = l.Substring(13).Trim();
                            }
                            var body = new byte[length];
                            for (int got = 0; got < length; ) { int k = n.Read(body, got, length - got); if (k <= 0) break; got += k; }
                            string text = Encoding.UTF8.GetString(body);
                            lock (Seen)
                            {
                                Seen.Add(first[0] + " " + first[1] + " | " + cookie + " | " + (type == "image/jpeg" ? body.Length + " bytes of JPEG" : text));
                                Raw.Add(Tuple.Create(first[0] + " " + first[1], type, body));
                            }
                            string a = expect.Length > 0 ? "400" : Answer(first[0], first[1], cookie);
                            string status = a == "401" ? "401 Unauthorized" : a == "400" ? "400 Bad Request" : a == "404" ? "404 Not Found"
                                : a == "429" ? "429 Too Many Requests" : "200 OK";
                            string payload = a == "401" || a == "400" || a == "404" || a == "429" ? "{\"error\":\"no\"}" : a;
                            byte[] o = Encoding.UTF8.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: application/json\r\nContent-Length: "
                                + Encoding.UTF8.GetByteCount(payload) + "\r\nConnection: close\r\n\r\n" + payload);
                            n.Write(o, 0, o.Length);
                        }
                    }
                    catch { }
                }
            }

            public void Dispose() { try { listener.Stop(); } catch { } }
        }

        static bool WaitFor(Func<bool> done, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (!done() && sw.ElapsedMilliseconds < ms) System.Threading.Thread.Sleep(20);
            return done();
        }

        static void BeadHttpChecks()
        {
            string keyFile = Path.Combine(Path.GetDirectoryName(TempFile("beadkey")), "key.txt");
            File.WriteAllText(keyFile, "k3y\r\n");
            var noKey = new Settings();
            var withKey = new Settings { BeadKeyFile = keyFile };
            Check("Bead: no key file set (the default) = no bead, teach mode switches off as before", noKey.BeadKeyFile == ""
                && BeadHttp.For(noKey) == null && BeadHttp.For(withKey) != null, "   default '" + noKey.BeadKeyFile + "'");
            using (var host = new FakeHost())
            {
                host.Answer = (m, path, cookie) =>
                {
                    if (m == "POST" && path == "/api/bead/ask") return "{\"id\":\"q-7\"}";
                    if (m == "GET" && path.StartsWith("/api/bead/answer?id=q-7")) return "{\"id\":\"q-7\",\"state\":\"open\",\"choice\":null}";
                    return "{\"ok\":true}";
                };
                var pic = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 7, 7, 7, 0xFF, 0xD9 };
                var bead = new BeadHttp("http://127.0.0.1:" + host.Port, keyFile);
                bead.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60, pic);
                bool sent = WaitFor(() => { lock (host.Seen) return host.Raw.Any(r => r.Item1 == "POST /api/bead/picture?id=q-7"); }, 5000);
                Tuple<string, string, byte[]> got;
                string askBody;
                lock (host.Seen) { got = host.Raw.FirstOrDefault(r => r.Item1.StartsWith("POST /api/bead/picture")); askBody = host.Seen.Count > 0 ? host.Seen[0] : ""; }
                Check("Bead: the question's picture follows it as JPEG bytes on /api/bead/picture?id=, never inside the question",
                    sent && got != null && got.Item2 == "image/jpeg" && got.Item3.SequenceEqual(pic) && askBody.StartsWith("POST /api/bead/ask")
                    && !askBody.Contains("picture") && bead.State == "open", "   " + string.Join("\r\n   ", host.Seen));
                bead.Withdraw();
            }
            using (var host = new FakeHost())
            {
                host.Answer = (m, path, cookie) =>
                {
                    if (m == "POST" && path == "/api/bead/ask") return "{\"id\":\"q-8\"}";
                    if (m == "GET" && path.StartsWith("/api/bead/answer?id=q-8")) return "{\"id\":\"q-8\",\"state\":\"answered\",\"choice\":\"No, I'm here\"}";
                    if (path.StartsWith("/api/bead/picture")) return "404";
                    return "{\"ok\":true}";
                };
                var bead = new BeadHttp("http://127.0.0.1:" + host.Port, keyFile);
                bead.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60, new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 });
                bool answered = WaitFor(() => bead.State == "answered", 8000);
                Check("Bead: a host that takes no pictures (404) still gets the question and its answer", answered && bead.Choice == "No, I'm here",
                    "   state " + bead.State + "\r\n   " + string.Join("\r\n   ", host.Seen));
            }
            using (var host = new FakeHost())
            {
                host.Answer = (m, path, cookie) =>
                {
                    if (m == "POST" && path == "/api/bead/ask") return "{\"id\":\"q-9\"}";
                    if (m == "GET" && path.StartsWith("/api/bead/answer?id=q-9")) return "{\"id\":\"q-9\",\"state\":\"answered\",\"choice\":\"No, I'm here\"}";
                    if (path.StartsWith("/api/bead/picture")) return "429";
                    return "{\"ok\":true}";
                };
                var bead = new BeadHttp("http://127.0.0.1:" + host.Port, keyFile);
                var pic = new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 };
                bead.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60, pic);
                bool first = WaitFor(() => bead.State == "answered" || bead.State == "failed", 8000) && bead.State == "answered";
                bead.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60, pic);
                bool second = WaitFor(() => bead.State == "answered" || bead.State == "failed", 8000) && bead.State == "answered";
                Check("Bead: a picture the host refuses (429) costs nothing: this question and the next are still asked and answered",
                    first && second, "   first " + first + ", then state " + bead.State + "\r\n   " + string.Join("\r\n   ", host.Seen));
            }
            using (var host = new FakeHost())
            {
                int polls = 0;
                host.Answer = (m, path, cookie) =>
                {
                    if (cookie != "pr_key=k3y") return "401";
                    if (m == "POST" && path == "/api/bead/ask") return "{\"id\":\"q-1\"}";
                    if (m == "GET" && path.StartsWith("/api/bead/answer?id=q-1"))
                        return ++polls < 2 ? "{\"id\":\"q-1\",\"state\":\"open\",\"choice\":null}" : "{\"id\":\"q-1\",\"state\":\"answered\",\"choice\":\"No, I'm here\"}";
                    if (m == "GET" && path == "/api/bead/nap") return "{\"nap\":{\"id\":\"n-1\",\"left\":300,\"state\":\"on\"}}";
                    return "{\"ok\":true}";
                };
                var bead = new BeadHttp("http://127.0.0.1:" + host.Port, keyFile);
                bead.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
                bool answered = WaitFor(() => bead.State == "answered", 8000);
                string ask;
                lock (host.Seen) ask = host.Seen.Count > 0 ? host.Seen[0] : "";
                Check("Bead: asks with its key and the question, polls, reads the answer", answered && bead.Choice == "No, I'm here"
                    && ask.StartsWith("POST /api/bead/ask | pr_key=k3y | ") && ask.Contains("\"from\":\"Thermal Guard\"")
                    && ask.Contains("\"choices\":[\"No, I\\u0027m here\",\"Yes, switch off\"]") && ask.Contains("\"ttl\":60"),
                    "   state " + bead.State + ", choice " + bead.Choice + "\r\n   " + string.Join("\r\n   ", host.Seen));

                bool first = bead.NapOn;
                bool later = WaitFor(() => bead.NapOn, 3000);
                Check("Bead: reads his nap from the host (in the background)", !first && later, "   first " + first + ", later " + later);

                host.Answer = (m, path, cookie) => path.StartsWith("/api/bead/answer") ? "{\"id\":\"q-2\",\"state\":\"open\"}"
                    : m == "POST" && path == "/api/bead/ask" ? "{\"id\":\"q-2\"}" : "{\"ok\":true}";
                bead.Reset();
                bead.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
                WaitFor(() => bead.State == "open", 3000);
                bead.Withdraw();
                bool withdrawn = WaitFor(() => { lock (host.Seen) return host.Seen.Any(l => l.StartsWith("POST /api/bead/withdraw") && l.Contains("\"id\":\"q-2\"")); }, 3000);
                Check("Bead: a withdrawn question is withdrawn on the host", withdrawn && bead.State == "gone", "   state " + bead.State);

                host.Answer = (m, path, cookie) => "401";
                var refused = new BeadHttp("http://127.0.0.1:" + host.Port, keyFile);
                refused.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
                Check("Bead: a refused key = failed", WaitFor(() => refused.State == "failed", 5000), "   state " + refused.State);
                int before;
                lock (host.Seen) { host.Seen.Clear(); }
                bool napAfter = refused.NapOn;
                System.Threading.Thread.Sleep(500);
                refused.Reset();
                refused.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
                WaitFor(() => refused.State == "failed", 3000);
                System.Threading.Thread.Sleep(300);
                lock (host.Seen) before = host.Seen.Count;
                File.WriteAllText(keyFile, "k3y-new");
                File.SetLastWriteTimeUtc(keyFile, DateTime.UtcNow.AddSeconds(5));
                refused.Reset();
                refused.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
                bool retried = WaitFor(() => { lock (host.Seen) return host.Seen.Count > before; }, 3000);
                Check("Bead: after a refused key, no more knocking (the host locks everyone out) until the key file changes",
                    before == 0 && retried && refused.State == "failed", "   calls while refused " + before + ", after the key changed: " + (retried ? "tried again" : "nothing"));
            }
            var closed = new BeadHttp("http://127.0.0.1:1", keyFile);
            closed.Ask(Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
            Check("Bead: no host = failed", WaitFor(() => closed.State == "failed", 8000), "   state " + closed.State);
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
                // What a teach question shows, made from the sample: the judge's points must sit on her, not beside her.
                byte[] jpeg = b == null ? null : Snapshot.Jpeg(px, w, h, b);
                Color nose = Color.Empty;
                int nx = 0, ny = 0;
                try
                {
                    using (var m = new Bitmap(new MemoryStream(jpeg)))
                    {
                        nx = (int)(b.Points[0] * m.Width); ny = (int)(b.Points[1] * m.Height);
                        nose = m.GetPixel(nx, ny);
                    }
                    string beside = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reportPath)), "sample-picture.jpg");
                    File.WriteAllBytes(beside, jpeg);
                }
                catch { }
                Check("Picture: on the sample skier the nose point is drawn where the judge found her nose (sample-picture.jpg)",
                    jpeg != null && nose.G > 180 && nose.R < 140, "   " + (jpeg == null ? "none" : jpeg.Length + " bytes, nose at "
                    + nx + "," + ny + " = " + nose));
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
