using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Media.FaceAnalysis;

namespace ThermalGuard
{
    /// <summary>
    /// One look through the webcam: is a face there? Runs in its own short-lived process
    /// (ThermalGuard.exe --look) so the camera and its memory are gone the moment it answers.
    /// The frame never leaves memory: nothing is saved, shown or sent.
    /// Exit code: 1 face, 0 no face, 2 too dark to tell, 3 camera busy or missing, 4 error.
    /// Without a face (and light enough), the last frame also goes to the body judge and the desk fingerprint; the
    /// numbers alone leave the process, as one "SEEN" line on stdout (Seen.ToLine).
    /// </summary>
    static class Glance
    {
        public const int Face = 1, NoFace = 0, Dark = 2, Busy = 3, Failed = 4;

        /// <param name="picture">teach mode: a glance without a face also prints its picture (one PICTURE line, base64 JPEG)</param>
        public static int Run(bool verbose, bool picture = false)
        {
            var sw = Stopwatch.StartNew();
            var o = new Outcome { Verbose = verbose, WantPicture = picture };
            try { LookOnce(o).GetAwaiter().GetResult(); }
            catch (Exception e) { o.Code = Failed; o.Note = e.GetType().Name + ": " + e.Message; }
            int result = o.Code;
            string note = o.Note;
            o.Seen.Code = result;
            if (verbose)
                Console.WriteLine("result={0} ({1}) ms={2} cpu_ms={3:0} peak_mb={4:0.0} body_ms={5} print_ms={6}", result, note,
                    sw.ElapsedMilliseconds, Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds,
                    Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0, o.BodyMs, o.PrintMs);
            // The picture goes only to the widget that started this glance, through this pipe; nothing writes it to disk.
            if (o.Picture != null && result == NoFace) try { Console.WriteLine(Seen.PictureLine(o.Picture)); } catch { }
            o.Picture = null;
            try { Console.WriteLine(o.Seen.ToLine()); Console.Out.Flush(); } catch { }
            return result;
        }

        sealed class Outcome
        {
            public int Code = Failed; public string Note = ""; public readonly Seen Seen = new Seen(); public long BodyMs = -1, PrintMs = -1;
            public bool Verbose, WantPicture;
            public byte[] Picture;   // teach mode: the judged frame as a small JPEG, with what the body judge saw
        }

        /// <summary>A frame as the glance keeps it: grey for faces and the fingerprint, BGRA for the body judge.</summary>
        sealed class Frame : IDisposable
        {
            public SoftwareBitmap Gray, Color;
            public void Dispose() { if (Gray != null) Gray.Dispose(); if (Color != null) Color.Dispose(); }
        }

        static byte[] Bytes(SoftwareBitmap b, int perPixel)
        {
            var buf = new Windows.Storage.Streams.Buffer((uint)(b.PixelWidth * b.PixelHeight * perPixel));
            b.CopyToBuffer(buf);
            return buf.ToArray();
        }

        static async Task LookOnce(Outcome o)
        {
            var group = await BuiltInCamera();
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

                // Up to four frames about a quarter second apart, stopping at the first face: one frame can miss a
                // turned head or a blur, a second of video rarely does.
                var reader = await capture.CreateFrameReaderAsync(source);
                var gate = new object();
                TaskCompletionSource<Frame> want = null;
                int seen = 0;
                var started = DateTime.Now;
                reader.FrameArrived += (r, a) =>
                {
                    TaskCompletionSource<Frame> w;
                    lock (gate) { w = want; }
                    if (w == null) return;
                    using (var f = r.TryAcquireLatestFrame())
                    {
                        var bmp = f == null || f.VideoMediaFrame == null ? null : f.VideoMediaFrame.SoftwareBitmap;
                        if (bmp == null) return;
                        // Let auto-exposure settle: skip the first frames (about half a second at this camera's 15 fps).
                        if (++seen < 8 && (DateTime.Now - started).TotalMilliseconds < 1500) return;
                        lock (gate) { if (want != w) return; want = null; }
                        SoftwareBitmap color = null;
                        try { color = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8); } catch { }   // no colour = no body judge
                        w.TrySetResult(new Frame { Gray = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Gray8), Color = color });
                    }
                };
                var status = await reader.StartAsync();
                if (status != MediaFrameReaderStartStatus.Success) { o.Note = "reader " + status; o.Code = Busy; return; }

                var detector = await FaceDetector.CreateAsync();
                int looked = 0, faces = 0;
                double light = 0;
                Frame last = null;
                try
                {
                    for (int i = 0; i < 4 && faces == 0; i++)
                    {
                        if (i > 0) await Task.Delay(250);
                        var w = new TaskCompletionSource<Frame>();
                        lock (gate) want = w;
                        if (await Task.WhenAny(w.Task, Task.Delay(4000)) != w.Task) break;
                        if (last != null) last.Dispose();
                        last = w.Task.Result;
                        looked++;
                        light = MeanLight(last.Gray);
                        faces = (await detector.DetectFacesAsync(last.Gray)).Count;
                    }
                    await reader.StopAsync();
                    reader.Dispose();
                    if (looked == 0) { o.Note = "no frame"; o.Code = Failed; return; }
                    o.Note = "faces " + faces + " in " + looked + " frames, light " + light.ToString("0");
                    o.Code = faces > 0 ? Face : light < 18 ? Dark : NoFace;
                    o.Seen.Looked = looked;
                    o.Seen.Faces = faces;
                    o.Seen.Light = (float)light;
                    // -v: measure the judges live too. A judge that fails leaves a plain "no face" glance, never a failed one.
                    if (o.Code == NoFace || (o.Verbose && o.Code == Face))
                        try { Judge(last, o); } catch { o.Seen.Print = null; o.Seen.Points = null; o.Seen.Person = -1; o.Picture = null; }
                }
                finally { if (last != null) last.Dispose(); }
            }
        }

        /// <summary>No face in the last frame: its fingerprint and what the body judge sees, numbers only.</summary>
        static void Judge(Frame f, Outcome o)
        {
            var t = Stopwatch.StartNew();
            int w = f.Gray.PixelWidth, h = f.Gray.PixelHeight;
            o.Seen.Print = Fingerprint.Of(Bytes(f.Gray, 1), w, h);
            o.PrintMs = t.ElapsedMilliseconds;
            if (f.Color == null) return;
            t.Restart();
            byte[] color = Bytes(f.Color, 4);
            int cw = f.Color.PixelWidth, ch = f.Color.PixelHeight;
            var body = Body.Run(color, cw, ch);
            o.BodyMs = t.ElapsedMilliseconds;
            if (o.WantPicture && o.Code == NoFace) o.Picture = Snapshot.Jpeg(color, cw, ch, body);
            if (body == null) return;
            o.Seen.Person = body.Person;
            o.Seen.Points = body.Points;
        }

        /// <summary>
        /// While away: keeps the camera open and looks twice a second; exits 1 the moment a face appears, 0 after
        /// the given minutes (or when the widget that started it is gone), 3 if the camera is busy or missing.
        /// </summary>
        public static int Watch(double minutes, int parent)
        {
            var o = new Outcome();
            try { WatchLoop(o, TimeSpan.FromMinutes(minutes), parent).GetAwaiter().GetResult(); }
            catch (Exception e) { o.Code = Failed; o.Note = e.Message; }
            return o.Code;
        }

        static async Task WatchLoop(Outcome o, TimeSpan limit, int parent)
        {
            var group = await BuiltInCamera();
            if (group == null) { o.Code = Busy; return; }
            using (var capture = new MediaCapture())
            {
                try
                {
                    await capture.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group,
                        SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                        StreamingCaptureMode = StreamingCaptureMode.Video
                    });
                }
                catch { o.Code = Busy; return; }
                var source = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
                if (source == null) { o.Code = Busy; return; }

                // NV12 straight from the camera: no per-frame conversion; only the frames looked at are touched.
                var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Nv12);
                reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                var detector = await FaceDetector.CreateAsync();
                // Someone sitting at the laptop is far bigger than this; skipping tiny faces makes each look cheap.
                detector.MinDetectableFaceSize = new BitmapSize { Width = 80, Height = 80 };
                bool direct = FaceDetector.IsBitmapPixelFormatSupported(BitmapPixelFormat.Nv12);
                var seen = new TaskCompletionSource<bool>();
                int busy = 0;
                var next = DateTime.Now.AddMilliseconds(700);   // let exposure settle
                reader.FrameArrived += async (r, a) =>
                {
                    if (DateTime.Now < next || Interlocked.Exchange(ref busy, 1) == 1) return;
                    try
                    {
                        SoftwareBitmap look = null;
                        using (var f = r.TryAcquireLatestFrame())
                        {
                            var b = f == null || f.VideoMediaFrame == null ? null : f.VideoMediaFrame.SoftwareBitmap;
                            if (b != null) look = direct ? SoftwareBitmap.Copy(b) : SoftwareBitmap.Convert(b, BitmapPixelFormat.Gray8);
                        }
                        if (look != null)
                            using (look)
                                if ((await detector.DetectFacesAsync(look)).Count > 0) seen.TrySetResult(true);
                        next = DateTime.Now.AddMilliseconds(500);
                    }
                    catch { }
                    finally { busy = 0; }
                };
                if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success) { o.Code = Busy; return; }

                var end = DateTime.Now + limit;
                o.Code = NoFace;
                while (DateTime.Now < end)
                {
                    if (await Task.WhenAny(seen.Task, Task.Delay(2000)) == seen.Task) { o.Code = Face; break; }
                    if (!Alive(parent)) break;
                }
                await reader.StopAsync();
                reader.Dispose();
            }
        }

        static bool Alive(int pid)
        {
            if (pid <= 0) return true;
            try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; }
            catch { return false; }
        }

        // Only the laptop's own front webcam. Never a virtual camera: Phone Link lists the phone's camera
        // ("... (Windows Virtual Camera)") first, and opening it would switch on the phone's camera.
        static async Task<MediaFrameSourceGroup> BuiltInCamera()
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            return groups.FirstOrDefault(g => IsBuiltIn(g, true)) ?? groups.FirstOrDefault(g => IsBuiltIn(g, false));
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
