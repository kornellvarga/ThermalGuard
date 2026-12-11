using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace ThermalGuard
{
    /// <summary>
    /// The picture of a teach question: the frame the judges looked at, small, with the body box and points they found
    /// drawn on it and the person score in a corner. Made in memory only, never written to a file; the glance hands it to
    /// the widget, the widget to the Bead with the question, and nothing keeps it after that.
    /// </summary>
    static class Snapshot
    {
        public const int Width = 320;
        const float PointBar = 0.3f;   // the same bar the examples use: a point under it was not really seen
        // COCO's 17 points: nose, eyes, ears, shoulders, elbows, wrists, hips, knees, ankles; the bones between them
        static readonly int[] Bones = { 0, 1, 0, 2, 1, 3, 2, 4, 5, 6, 5, 7, 7, 9, 6, 8, 8, 10, 5, 11, 6, 12, 11, 12, 11, 13, 13, 15, 12, 14, 14, 16 };

        /// <summary>A JPEG of the BGRA frame, 320 wide, with what the body judge saw; null if the frame cannot be read.</summary>
        public static byte[] Jpeg(byte[] bgra, int w, int h, BodySeen body)
        {
            if (bgra == null || w <= 0 || h <= 0 || bgra.Length < (long)w * h * 4) return null;
            try
            {
                using (var frame = new Bitmap(w, h, PixelFormat.Format32bppRgb))
                {
                    var data = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    try { for (int y = 0; y < h; y++) Marshal.Copy(bgra, y * w * 4, data.Scan0 + y * data.Stride, w * 4); }
                    finally { frame.UnlockBits(data); }
                    int ph = Math.Max(1, (int)Math.Round(Width * (double)h / w));
                    using (var small = new Bitmap(Width, ph, PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(small))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g.DrawImage(frame, 0, 0, Width, ph);
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            Overlay(g, body, Width, ph);
                        }
                        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                        using (var ms = new MemoryStream())
                        using (var ps = new EncoderParameters(1))
                        {
                            ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
                            small.Save(ms, codec, ps);
                            return ms.ToArray();
                        }
                    }
                }
            }
            catch { return null; }
        }

        static void Overlay(Graphics g, BodySeen body, int w, int h)
        {
            if (body != null && body.Box != null && body.Box.Length == 4)
                using (var pen = new Pen(Color.FromArgb(220, 255, 200, 0), 2))
                    g.DrawRectangle(pen, body.Box[0] * w, body.Box[1] * h, (body.Box[2] - body.Box[0]) * w, (body.Box[3] - body.Box[1]) * h);
            float[] p = body == null ? null : body.Points;
            if (p != null && p.Length == 51)
            {
                using (var bone = new Pen(Color.FromArgb(230, 0, 255, 120), 2))
                    for (int i = 0; i < Bones.Length; i += 2)
                    {
                        int a = Bones[i], b = Bones[i + 1];
                        if (p[a * 3 + 2] >= PointBar && p[b * 3 + 2] >= PointBar)
                            g.DrawLine(bone, p[a * 3] * w, p[a * 3 + 1] * h, p[b * 3] * w, p[b * 3 + 1] * h);
                    }
                using (var dot = new SolidBrush(Color.FromArgb(255, 0, 255, 0)))
                    for (int k = 0; k < 17; k++)
                        if (p[k * 3 + 2] >= PointBar) g.FillEllipse(dot, p[k * 3] * w - 3, p[k * 3 + 1] * h - 3, 6, 6);
            }
            string label = body == null ? "no body judge" : "person " + Math.Round(body.Person * 100) + " %";
            using (var font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Point))
            using (var back = new SolidBrush(Color.FromArgb(160, 0, 0, 0)))
            using (var fore = new SolidBrush(Color.White))
            {
                var size = g.MeasureString(label, font);
                g.FillRectangle(back, 4, 4, size.Width + 6, size.Height + 2);
                g.DrawString(label, font, fore, 7, 5);
            }
        }
    }
}
