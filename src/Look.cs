using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.FaceAnalysis;

namespace ThermalGuard
{
    /// <summary>
    /// One look through the webcam: is a face there? Runs in its own short-lived process
    /// (ThermalGuard.exe --look) so the camera and its memory are gone the moment it answers.
    /// The frame never leaves memory: nothing is saved, shown or sent.
    /// Exit code: 1 face, 0 no face, 2 too dark to tell, 3 camera busy or missing, 4 error.
    /// </summary>
    static class Glance
    {
        public const int Face = 1, NoFace = 0, Dark = 2, Busy = 3, Failed = 4;

        public static int Run(bool verbose)
        {
            var sw = Stopwatch.StartNew();
            var o = new Outcome();
            try { LookOnce(o).GetAwaiter().GetResult(); }
            catch (Exception e) { o.Code = Failed; o.Note = e.GetType().Name + ": " + e.Message; }
            int result = o.Code;
            string note = o.Note;
            if (verbose)
                Console.WriteLine("result={0} ({1}) ms={2} cpu_ms={3:0} peak_mb={4:0.0}", result, note, sw.ElapsedMilliseconds,
                    Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds,
                    Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0);
            return result;
        }

        sealed class Outcome { public int Code = Failed; public string Note = ""; }

        static async Task LookOnce(Outcome o)
        {
            // Only the laptop's own front webcam. Never a virtual camera: Phone Link lists the phone's camera
            // ("... (Windows Virtual Camera)") first, and opening it would switch on the phone's camera.
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            var group = groups.FirstOrDefault(g => IsBuiltIn(g, true)) ?? groups.FirstOrDefault(g => IsBuiltIn(g, false));
            if (group == null) { o.Note = "no built-in camera"; o.Code = Busy; return; }

            using (var capture = new MediaCapture())
            {
                try
                {
                    await capture.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group,
                        SharingMode = MediaCaptureSharingMode.SharedReadOnly,   // never take the camera from a call
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                        StreamingCaptureMode = StreamingCaptureMode.Video
                    });
                }
                catch (Exception e) { o.Note = "camera unavailable: " + e.Message.Trim(); o.Code = Busy; return; }

                var source = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
                if (source == null) { o.Note = "no color stream"; o.Code = Busy; return; }

                var reader = await capture.CreateFrameReaderAsync(source);
                SoftwareBitmap frame = null;
                int seen = 0;
                var got = new TaskCompletionSource<bool>();
                var started = DateTime.Now;
                reader.FrameArrived += (r, a) =>
                {
                    using (var f = r.TryAcquireLatestFrame())
                    {
                        var bmp = f == null || f.VideoMediaFrame == null ? null : f.VideoMediaFrame.SoftwareBitmap;
                        if (bmp == null) return;
                        // Let auto-exposure settle: skip the first frames (about half a second at this camera's 15 fps).
                        if (++seen < 8 && (DateTime.Now - started).TotalMilliseconds < 1500) return;
                        if (frame == null) { frame = SoftwareBitmap.Copy(bmp); got.TrySetResult(true); }
                    }
                };
                var status = await reader.StartAsync();
                if (status != MediaFrameReaderStartStatus.Success) { o.Note = "reader " + status; o.Code = Busy; return; }
                await Task.WhenAny(got.Task, Task.Delay(4000));
                await reader.StopAsync();
                reader.Dispose();
                if (frame == null) { o.Note = "no frame"; o.Code = Failed; return; }

                using (var gray = SoftwareBitmap.Convert(frame, BitmapPixelFormat.Gray8))
                {
                    frame.Dispose();
                    double light = MeanLight(gray);
                    var detector = await FaceDetector.CreateAsync();
                    var faces = await detector.DetectFacesAsync(gray);
                    o.Note = "faces " + faces.Count + ", light " + light.ToString("0") + ", " + gray.PixelWidth + "x" + gray.PixelHeight;
                    o.Code = faces.Count > 0 ? Face : light < 18 ? Dark : NoFace;
                }
            }
        }

        static bool IsBuiltIn(MediaFrameSourceGroup g, bool frontOnly)
        {
            if (g.DisplayName.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (!g.SourceInfos.Any(i => i.SourceKind == MediaFrameSourceKind.Color)) return false;
            var d = g.SourceInfos[0].DeviceInformation;
            var where = d == null ? null : d.EnclosureLocation;
            if (where == null) return false;   // unknown placement: not trusted as the laptop's camera
            return where.Panel == Windows.Devices.Enumeration.Panel.Front || (!frontOnly && where.InLid);
        }

        static double MeanLight(SoftwareBitmap gray)
        {
            var buf = new Windows.Storage.Streams.Buffer((uint)(gray.PixelWidth * gray.PixelHeight));
            gray.CopyToBuffer(buf);
            byte[] px = buf.ToArray();
            long sum = 0;
            for (int i = 0; i < px.Length; i += 7) sum += px[i];
            return px.Length == 0 ? 0 : sum / (px.Length / 7.0);
        }
    }
}
