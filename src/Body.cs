using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.AI.MachineLearning;

namespace ThermalGuard
{
    /// <summary>What the body judge saw in one frame. Numbers only.</summary>
    sealed class BodySeen
    {
        public float Person;     // the best person score, 0..1
        public float[] Box;      // x1, y1, x2, y2 as fractions of the frame; null with nobody
        public float[] Points;   // 17 × (x, y, score), x and y as fractions of the frame; scores 0 with nobody
    }

    [ComImport, Guid("c71e953f-37b4-4564-8658-d8396866db0d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessionOptionsNative { void SetIntraOpNumThreadsOverride(uint threads); }

    [ComImport, Guid("5da37a26-0526-414b-91e4-2a0fa3ddba40"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessionOptionsNative1 { void SetIntraOpThreadSpinning([MarshalAs(UnmanagedType.U1)] bool spin); }

    /// <summary>
    /// The body judge, run inside the short glance process only: a person finder (YOLOX-nano, HumanArt) and 17 body
    /// points (RTMPose-t), both OpenMMLab ONNX models from models\ (tools\get_models.ps1), run by Windows' own
    /// Windows.AI.MachineLearning on the CPU with one thread and no spinning (its default spun 24 threads: 5.8 s of
    /// CPU for one glance instead of 0.3 s). Missing or broken models: null, never an error.
    /// </summary>
    static class Body
    {
        public const int Size = 416, CropW = 192, CropH = 256;

        /// <summary>models\ beside bin\ (the repository folder); THERMALGUARD_MODELS overrides it.</summary>
        public static string Folder
        {
            get
            {
                string env = Environment.GetEnvironmentVariable("THERMALGUARD_MODELS");
                if (!string.IsNullOrEmpty(env)) return env;
                return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "..", "models"));
            }
        }

        static string loadedFrom;
        static LearningModelSession person, body;

        public static BodySeen Run(byte[] bgra, int w, int h) { return RunIn(Folder, bgra, w, h); }

        internal static BodySeen RunIn(string folder, byte[] bgra, int w, int h)
        {
            try
            {
                if (!Load(folder)) return null;
                var seen = new BodySeen { Points = new float[51] };
                float k;
                var input = Letterbox(bgra, w, h, Size, out k);
                var dets = Evaluate(person, input, new long[] { 1, 3, Size, Size }, "dets");
                // dets: N × (x1, y1, x2, y2, score) in letterbox pixels, best first after the model's own NMS.
                int best = -1;
                for (int i = 0; i + 4 < dets.Length; i += 5)
                    if (best < 0 || dets[i + 4] > dets[best + 4]) best = i;
                if (best < 0) return seen;
                seen.Person = Math.Max(0, Math.Min(1, dets[best + 4]));
                if (seen.Person < 0.1f) return seen;
                float x1 = Clamp(dets[best] / k, 0, w), y1 = Clamp(dets[best + 1] / k, 0, h);
                float x2 = Clamp(dets[best + 2] / k, 0, w), y2 = Clamp(dets[best + 3] / k, 0, h);
                seen.Box = new[] { x1 / w, y1 / h, x2 / w, y2 / h };
                float cx, cy, bw, bh;
                var crop = Crop(bgra, w, h, new[] { x1, y1, x2, y2 }, out cx, out cy, out bw, out bh);
                var outs = EvaluateTwo(body, crop, new long[] { 1, 3, CropH, CropW }, "simcc_x", "simcc_y");
                seen.Points = DecodeSimcc(outs[0], outs[1], cx, cy, bw, bh, w, h);
                return seen;
            }
            catch { return null; }
        }

        static float Clamp(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }

        static bool Load(string folder)
        {
            if (loadedFrom == folder) return person != null && body != null;
            loadedFrom = folder;
            person = body = null;
            string p = Path.Combine(folder, "person.onnx"), b = Path.Combine(folder, "body.onnx");
            if (!File.Exists(p) || !File.Exists(b)) return false;
            person = Session(p);
            body = Session(b);
            return true;
        }

        static LearningModelSession Session(string file)
        {
            var options = new LearningModelSessionOptions();
            ((ISessionOptionsNative)(object)options).SetIntraOpNumThreadsOverride(1);
            try { ((ISessionOptionsNative1)(object)options).SetIntraOpThreadSpinning(false); } catch { }
            return new LearningModelSession(LearningModel.LoadFromFilePath(file),
                new LearningModelDevice(LearningModelDeviceKind.Cpu), options);
        }

        static float[] Evaluate(LearningModelSession s, float[] input, long[] shape, string output)
        {
            var bind = new LearningModelBinding(s);
            bind.Bind(s.Model.InputFeatures.First().Name, TensorFloat.CreateFromArray(shape, input));
            var r = s.Evaluate(bind, "tg");
            return ((TensorFloat)r.Outputs[output]).GetAsVectorView().ToArray();
        }

        static float[][] EvaluateTwo(LearningModelSession s, float[] input, long[] shape, string a, string b)
        {
            var bind = new LearningModelBinding(s);
            bind.Bind(s.Model.InputFeatures.First().Name, TensorFloat.CreateFromArray(shape, input));
            var r = s.Evaluate(bind, "tg");
            return new[] { ((TensorFloat)r.Outputs[a]).GetAsVectorView().ToArray(), ((TensorFloat)r.Outputs[b]).GetAsVectorView().ToArray() };
        }

        /// <summary>Keep-ratio resize into a size×size square, the rest 114; planes B, G, R; values 0..255.</summary>
        internal static float[] Letterbox(byte[] bgra, int w, int h, int size, out float k)
        {
            k = Math.Min((float)size / w, (float)size / h);
            int nw = Math.Max(1, (int)(w * k)), nh = Math.Max(1, (int)(h * k));
            int plane = size * size;
            var t = new float[3 * plane];
            for (int i = 0; i < t.Length; i++) t[i] = 114f;
            for (int y = 0; y < nh; y++)
            {
                int sy = Math.Min(h - 1, (int)(y / k));
                for (int x = 0; x < nw; x++)
                {
                    int sx = Math.Min(w - 1, (int)(x / k));
                    int s = (sy * w + sx) * 4, d = y * size + x;
                    t[d] = bgra[s]; t[plane + d] = bgra[s + 1]; t[2 * plane + d] = bgra[s + 2];
                }
            }
            return t;
        }

        static readonly float[] Mean = { 123.675f, 116.28f, 103.53f }, Std = { 58.395f, 57.12f, 57.375f };

        /// <summary>
        /// The person's box as the body model wants it: centred, widened to 192:256, 1.25 times larger, sampled
        /// (nearest pixel) into planes R, G, B normalized with ImageNet's mean and spread. Outside the frame = black.
        /// </summary>
        internal static float[] Crop(byte[] bgra, int w, int h, float[] box, out float cx, out float cy, out float bw, out float bh)
        {
            cx = (box[0] + box[2]) / 2; cy = (box[1] + box[3]) / 2;
            bw = Math.Max(1, box[2] - box[0]); bh = Math.Max(1, box[3] - box[1]);
            const float aspect = (float)CropW / CropH;
            if (bw > bh * aspect) bh = bw / aspect; else bw = bh * aspect;
            bw *= 1.25f; bh *= 1.25f;
            int plane = CropW * CropH;
            var t = new float[3 * plane];
            for (int y = 0; y < CropH; y++)
            {
                int sy = (int)Math.Floor(cy + ((y + 0.5f) / CropH - 0.5f) * bh);
                for (int x = 0; x < CropW; x++)
                {
                    int sx = (int)Math.Floor(cx + ((x + 0.5f) / CropW - 0.5f) * bw);
                    int d = y * CropW + x;
                    if (sx < 0 || sy < 0 || sx >= w || sy >= h)
                    {
                        for (int c = 0; c < 3; c++) t[c * plane + d] = -Mean[c] / Std[c];
                        continue;
                    }
                    int s = (sy * w + sx) * 4;
                    t[d] = (bgra[s + 2] - Mean[0]) / Std[0];
                    t[plane + d] = (bgra[s + 1] - Mean[1]) / Std[1];
                    t[2 * plane + d] = (bgra[s] - Mean[2]) / Std[2];
                }
            }
            return t;
        }

        /// <summary>
        /// SimCC: per point, the best x bin of 384 and y bin of 512 (half-pixel bins of the 192×256 crop); the score is
        /// the lower of the two peaks. Back into the frame, then as fractions of it.
        /// </summary>
        internal static float[] DecodeSimcc(float[] sx, float[] sy, float cx, float cy, float bw, float bh, int w, int h)
        {
            int nx = sx.Length / 17, ny = sy.Length / 17;
            var p = new float[51];
            for (int j = 0; j < 17; j++)
            {
                int bx = 0, by = 0;
                for (int i = 1; i < nx; i++) if (sx[j * nx + i] > sx[j * nx + bx]) bx = i;
                for (int i = 1; i < ny; i++) if (sy[j * ny + i] > sy[j * ny + by]) by = i;
                float xc = bx / 2f, yc = by / 2f;
                float x = cx + (xc / CropW - 0.5f) * bw, y = cy + (yc / CropH - 0.5f) * bh;
                p[j * 3] = x / w;
                p[j * 3 + 1] = y / h;
                p[j * 3 + 2] = Math.Max(0, Math.Min(sx[j * nx + bx], sy[j * ny + by]));
            }
            return p;
        }
    }
}
