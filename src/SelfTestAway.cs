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
