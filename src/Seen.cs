using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ThermalGuard
{
    /// <summary>
    /// What one glance saw, as numbers only: the glance process prints it as one "SEEN" line on stdout and the widget
    /// reads it back. Never a picture. Person -1 and no Points = no body data (a face, too dark, or no models).
    /// </summary>
    sealed class Seen
    {
        public int Code;            // Glance codes: 1 face, 0 no face, 2 too dark, 3 busy, 4 failed
        public int Looked, Faces;   // frames looked at, faces found: why a glance missed a face shows here
        public float Light;         // mean grey of the last frame, 0..255
        public float Person = -1;   // the body judge's person score, 0..1
        public float[] Points;      // 17 × (x, y, score), fractions of the frame
        public float[] Print;       // the 96-number fingerprint

        const string Head = "SEEN 1 ";
        static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

        public string ToLine()
        {
            var b = new StringBuilder(Head);
            b.Append(Code.ToString(Ci)).Append(' ').Append(Looked.ToString(Ci)).Append(' ').Append(Faces.ToString(Ci)).Append(' ')
             .Append(F(Light)).Append(' ').Append(F(Person)).Append(' ')
             .Append(Points == null ? "-" : string.Join(",", Points.Select(F))).Append(' ')
             .Append(Print == null ? "-" : string.Join(",", Print.Select(F)));
            return b.ToString();
        }

        static string F(float v) { return v.ToString("0.###", Ci); }

        const string PictureHead = "PICTURE ";

        /// <summary>The glance's picture as one line of its output (a base64 JPEG); "" without one.</summary>
        public static string PictureLine(byte[] jpeg)
        {
            return jpeg == null || jpeg.Length == 0 ? "" : PictureHead + Convert.ToBase64String(jpeg);
        }

        /// <summary>The picture in a glance's output (its last PICTURE line); null when there is none or it is not a JPEG.</summary>
        public static byte[] PictureIn(string output)
        {
            if (string.IsNullOrEmpty(output)) return null;
            string line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(PictureHead, StringComparison.Ordinal));
            if (line == null) return null;
            try
            {
                byte[] b = Convert.FromBase64String(line.Substring(PictureHead.Length));
                return b.Length > 2 && b[0] == 0xFF && b[1] == 0xD8 ? b : null;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>The last SEEN line in a glance's output; null when there is none or it is broken.</summary>
        public static Seen Parse(string output)
        {
            if (string.IsNullOrEmpty(output)) return null;
            string line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(Head, StringComparison.Ordinal));
            if (line == null) return null;
            string[] t = line.Split(' ');
            if (t.Length != 9) return null;
            try
            {
                var s = new Seen
                {
                    Code = int.Parse(t[2], Ci), Looked = int.Parse(t[3], Ci), Faces = int.Parse(t[4], Ci),
                    Light = float.Parse(t[5], Ci), Person = float.Parse(t[6], Ci)
                };
                s.Points = Numbers(t[7], 51);
                s.Print = Numbers(t[8], 96);
                if ((t[7] != "-" && s.Points == null) || (t[8] != "-" && s.Print == null)) return null;
                return s;
            }
            catch (FormatException) { return null; }
            catch (OverflowException) { return null; }
        }

        static float[] Numbers(string t, int count)
        {
            if (t == "-") return null;
            string[] p = t.Split(',');
            if (p.Length != count) return null;
            return p.Select(x => float.Parse(x, Ci)).ToArray();
        }
    }

    /// <summary>
    /// The desk fingerprint: the shapes in a grey frame as 96 numbers. The frame is averaged down to 64×48; each of
    /// 4×3 cells (16×16) counts its edges in 8 directions, weighted by strength; the whole is scaled to length 1, so
    /// the same room in half the light gives the same numbers. A picture cannot be rebuilt from it.
    /// </summary>
    static class Fingerprint
    {
        public const int W = 64, H = 48, Cell = 16, Bins = 8, Length = (W / Cell) * (H / Cell) * Bins;
        const double CellFloor = 100;   // summed edge strength below which a cell counts as mostly flat

        public static float[] Of(byte[] gray, int w, int h)
        {
            if (gray == null || w <= 0 || h <= 0 || gray.Length < (long)w * h) return new float[Length];   // padded or short buffer
            var small = new float[W * H];
            for (int y = 0; y < H; y++)
            {
                int y0 = y * h / H, y1 = Math.Max(y0 + 1, (y + 1) * h / H);
                for (int x = 0; x < W; x++)
                {
                    int x0 = x * w / W, x1 = Math.Max(x0 + 1, (x + 1) * w / W);
                    double sum = 0;
                    for (int yy = y0; yy < y1; yy++)
                        for (int xx = x0; xx < x1; xx++) sum += gray[yy * w + xx];
                    small[y * W + x] = (float)(sum / ((y1 - y0) * (x1 - x0)));
                }
            }
            var f = new float[Length];
            for (int y = 1; y < H - 1; y++)
                for (int x = 1; x < W - 1; x++)
                {
                    float gx = small[y * W + x + 1] - small[y * W + x - 1];
                    float gy = small[(y + 1) * W + x] - small[(y - 1) * W + x];
                    float mag = (float)Math.Sqrt(gx * gx + gy * gy);
                    if (mag <= 0) continue;
                    double angle = Math.Atan2(gy, gx);   // -pi..pi; an edge's direction regardless of which side is dark
                    if (angle < 0) angle += Math.PI;
                    int bin = Math.Min(Bins - 1, (int)(angle / Math.PI * Bins));
                    int cell = (y / Cell) * (W / Cell) + x / Cell;
                    f[cell * Bins + bin] += mag;
                }
            // Each cell counts on its own (as in HOG): a door frame's strong edges must not drown the cells where a
            // person sits. The floor keeps a flat, empty cell from blowing its faint noise up to full weight.
            for (int c = 0; c < f.Length; c += Bins)
            {
                double cell = 0;
                for (int i = 0; i < Bins; i++) cell += (double)f[c + i] * f[c + i];
                double scale = 1 / Math.Sqrt(cell + CellFloor * CellFloor);
                for (int i = 0; i < Bins; i++) f[c + i] = (float)(f[c + i] * scale);
            }
            double norm = Math.Sqrt(f.Sum(v => (double)v * v));
            if (norm < 1e-6) return new float[Length];
            for (int i = 0; i < f.Length; i++) f[i] = (float)(f[i] / norm);
            return f;
        }

        /// <summary>1 − cosine similarity: 0 the same, 1 nothing in common; two blank prints are the same.</summary>
        public static float Distance(float[] a, float[] b)
        {
            double ab = 0, aa = 0, bb = 0;
            for (int i = 0; i < a.Length && i < b.Length; i++) { ab += a[i] * b[i]; aa += a[i] * a[i]; bb += b[i] * b[i]; }
            if (aa < 1e-12 && bb < 1e-12) return 0;
            if (aa < 1e-12 || bb < 1e-12) return 1;
            return (float)Math.Max(0, Math.Min(1, 1 - ab / Math.Sqrt(aa * bb)));
        }
    }
}
