using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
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
