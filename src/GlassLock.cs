using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThermalGuard
{
    /// <summary>
    /// One window over every display: black while you are away; on your return after the lock time, the glass:
    /// your screens as they were, blurred behind frosted glass, the time and date, and your PIN pad on the main
    /// display. While the lock is armed no key reaches your apps, and Ctrl+Alt+Del locks Windows itself.
    /// Of the screens only a tiny blurred copy is kept, in memory, and it goes with the glass.
    /// </summary>
    sealed class Shades
    {
        public enum Mode { Black, Lock, Setup }

        [DllImport("user32.dll")] static extern bool LockWorkStation();
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(int flags, bool inherit, uint access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder info, int length, out int needed);

        const double FadeIn = 0.34, FadeOut = 0.2, PressFade = 0.22, Shake = 0.45;

        readonly List<GlassScreen> screens = new List<GlassScreen>();
        readonly Dictionary<string, Bitmap> tiny = new Dictionary<string, Bitmap>();   // per display
        readonly Timer anim = new Timer { Interval = 15 }, tick = new Timer { Interval = 250 };
        readonly Stopwatch clock = Stopwatch.StartNew();
        KeyGuard guard;
        bool guardForLock, cursorHidden, unlocked, closeWhenFaded, sasPending;
        volatile bool windowsLocked;
        double glassAt = -1, fadeOutAt = -1, windowInAt = -1, lastKey = -1e9, pressAt = -1;
        int pressKey = -1, hoverKey = -1, build, ticks;
        string shownMinute;
        Action<string> setupDone;

        public readonly Tries Tries;
        public Pad Pad { get; private set; }
        public Mode Now { get; private set; }
        public bool Open { get { return screens.Count > 0; } }
        public bool InSetup { get { return Open && Now == Mode.Setup; } }
        double T { get { return clock.Elapsed.TotalSeconds; } }
        /// <summary>Since the last key the guard swallowed (Windows may not count those as input).</summary>
        public double KeyIdleSeconds { get { return T - lastKey; } }

        public Shades()
        {
            Tries = new Tries(() => T);
            anim.Tick += (o, e) => Animate();
            tick.Tick += (o, e) => Tick();
            SystemEvents.SessionSwitch += (o, e) =>
            {
                if (e.Reason == SessionSwitchReason.SessionLock) { windowsLocked = true; sasPending = false; }
                else if (e.Reason == SessionSwitchReason.SessionUnlock) windowsLocked = false;
            };
        }

        /// <summary>A tiny blurred copy of every screen as it is now, for the glass. Never saved; only the main screen's goes,
        /// blurred further, to your own phone while it shows the glass (Backdrop).</summary>
        public void Capture()
        {
            DropCaptures();
            foreach (var s in Screen.AllScreens)
                try { tiny[s.DeviceName] = GlassArt.Tiny(s.Bounds); } catch { }
        }

        void DropCaptures()
        {
            foreach (var b in tiny.Values) b.Dispose();
            tiny.Clear();
        }

        /// <summary>Black over every screen: opens them, or turns the glass dark (keeping the capture and the guard).</summary>
        public void Black()
        {
            if (InSetup) Shut();
            build++;
            if (!Open) OpenScreens(255);
            Now = Mode.Black;
            glassAt = windowInAt = fadeOutAt = -1;
            Pad = null;
            foreach (var w in screens) { w.SetLayer(null); w.SetAlpha(255); w.Visible = true; w.Invalidate(); }
            if (!cursorHidden) { Cursor.Hide(); cursorHidden = true; }
            tick.Start();
        }

        /// <summary>From now on every key is swallowed, and Ctrl+Alt+Del makes Windows lock itself.</summary>
        public void Arm()
        {
            if (guard == null) guard = new KeyGuard(OnKey);
            guardForLock = true;
            tick.Start();
        }

        /// <summary>The glass with the PIN pad, over every screen.</summary>
        public void Glass()
        {
            int length = LockPin.Length;
            if (length == 0) { unlocked = true; return; }   // no readable PIN: never shut you out
            bool fromBlack = Open && Now == Mode.Black;
            if (!Open) OpenScreens(0);
            Arm();
            Now = Mode.Lock;
            Pad = new Pad(Pad.Step.Lock, length, () => T, a => Post(a), Tries);
            Wire(Pad);
            if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
            Build(fromBlack);
        }

        /// <summary>Set or change the PIN, on the glass itself. done gets a line for the log.</summary>
        public void Setup(Action<string> done)
        {
            if (Open) return;
            setupDone = done;
            Capture();
            Now = Mode.Setup;
            bool has = LockPin.Length > 0;
            Pad = new Pad(has ? Pad.Step.Current : Pad.Step.Choose, has ? LockPin.Length : 0, () => T, a => Post(a));
            Wire(Pad);
            OpenScreens(0);
            if (guard == null) guard = new KeyGuard(OnKey);
            guardForLock = false;
            Build(false);
            tick.Start();
        }

        /// <summary>The main screen's blurred copy as a small JPEG for the glass on the phone, or null when there is none.</summary>
        public byte[] Backdrop()
        {
            Bitmap b;
            if (!tiny.TryGetValue(Screen.PrimaryScreen.DeviceName, out b)) return null;
            using (var copy = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppArgb))
            using (var m = new System.IO.MemoryStream())
            {
                using (var g = Graphics.FromImage(copy)) g.DrawImage(b, new Rectangle(0, 0, b.Width, b.Height));
                GlassArt.Blur(copy, 4, 3);
                copy.Save(m, ImageFormat.Jpeg);
                return m.ToArray();
            }
        }

        /// <summary>The phone's PIN was checked. Right: the glass fades as after the pad (the caller brings the rest back).</summary>
        public void PhoneTried(bool right)
        {
            Tries.End(right);
            if (right) { if (Open && Now == Mode.Lock && fadeOutAt < 0) { fadeOutAt = T; anim.Start(); } }
            else if (Pad != null) { Pad.PhoneWrong(); anim.Start(); }
        }

        /// <summary>The right PIN was entered since the last call.</summary>
        public bool CollectUnlock() { bool u = unlocked; unlocked = false; return u; }

        /// <summary>Everything off: the glass fades out if it is fading, then the windows and the copy are gone.</summary>
        public void Close()
        {
            StopGuard();
            if (fadeOutAt >= 0) { closeWhenFaded = true; return; }
            Shut();
        }

        void Shut()
        {
            build++;
            anim.Stop();
            tick.Stop();
            StopGuard();
            foreach (var w in screens) { w.Close(); w.Dispose(); }
            screens.Clear();
            DropCaptures();
            if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
            Pad = null;
            glassAt = fadeOutAt = windowInAt = pressAt = -1;
            pressKey = hoverKey = -1;
            closeWhenFaded = sasPending = false;
            Now = Mode.Black;
            setupDone = null;
        }

        void StopGuard()
        {
            if (guard != null) { guard.Dispose(); guard = null; }
            guardForLock = false;
        }

        void OpenScreens(byte alpha)
        {
            float s;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) s = g.DpiX / 96f;
            foreach (var screen in Screen.AllScreens)
            {
                var w = new GlassScreen(this, screen, s, alpha);
                screens.Add(w);
                w.Show();
            }
        }

        GlassScreen MainScreen
        {
            get { foreach (var w in screens) if (w.Main) return w; return screens.Count > 0 ? screens[0] : null; }
        }

        bool Post(Action a)
        {
            var w = MainScreen;
            if (w == null || !w.IsHandleCreated) return false;
            try { w.BeginInvoke(a); return true; } catch { return false; }
        }

        void Wire(Pad pad)
        {
            pad.Changed += () => { var w = MainScreen; if (w != null) w.Invalidate(); };
            pad.Finished += ok =>
            {
                if (pad != Pad) return;
                if (Now == Mode.Lock) { if (ok) { unlocked = true; fadeOutAt = T; anim.Start(); } return; }
                if (setupDone != null) setupDone(ok ? (pad.Changing ? "glass lock: PIN changed" : "glass lock: PIN set") : null);
                fadeOutAt = T + (ok ? 0.75 : 0);   // "PIN saved" stays a moment
                anim.Start();
            };
        }

        /// <summary>Draws the glass for every screen off the UI thread (the key guard must never wait), then shows it.</summary>
        void Build(bool fromBlack)
        {
            int id = ++build;
            Mode mode = Now;
            var jobs = new List<KeyValuePair<GlassScreen, Bitmap>>();
            foreach (var w in screens)
            {
                Bitmap t; tiny.TryGetValue(w.Device, out t);
                jobs.Add(new KeyValuePair<GlassScreen, Bitmap>(w, t == null ? null : (Bitmap)t.Clone()));
            }
            var sizes = new List<Size>();
            foreach (var w in screens) sizes.Add(w.ClientSize);
            Task.Run(() =>
            {
                var layers = new List<Bitmap>();
                for (int i = 0; i < jobs.Count; i++)
                {
                    var w = jobs[i].Key;
                    Bitmap layer;
                    try { layer = GlassArt.Layer(jobs[i].Value, sizes[i], w.S, w.Main, mode == Mode.Setup); }
                    catch (Exception e)
                    {
                        Program.Crash(e);
                        try { layer = GlassArt.Layer(null, sizes[i], w.S, w.Main, mode == Mode.Setup); }   // plain glass, never a blank lock
                        catch { layer = null; }
                    }
                    layers.Add(layer);
                    if (jobs[i].Value != null) jobs[i].Value.Dispose();
                }
                return layers;
            }).ContinueWith(t =>
            {
                if (t.IsFaulted) return;
                if (!Post(() => Show(id, jobs, t.Result, fromBlack))) foreach (var b in t.Result) if (b != null) b.Dispose();
            });
        }

        void Show(int id, List<KeyValuePair<GlassScreen, Bitmap>> jobs, List<Bitmap> layers, bool fromBlack)
        {
            if (id != build || jobs.Exists(j => j.Key.IsDisposed)) { foreach (var b in layers) if (b != null) b.Dispose(); return; }
            for (int i = 0; i < jobs.Count; i++) jobs[i].Key.SetLayer(layers[i]);
            if (fromBlack) glassAt = T; else { glassAt = -1; windowInAt = T; }
            shownMinute = null;
            foreach (var w in screens) { w.Visible = true; w.Invalidate(); }
            anim.Start();
            tick.Start();
        }

        // ---- input ----

        void OnKey(int vk)
        {
            lastKey = T;
            if (Pad == null || Now == Mode.Black || fadeOutAt >= 0) return;
            if (vk >= 0x30 && vk <= 0x39) Press(vk == 0x30 ? 10 : vk - 0x31);
            else if (vk >= 0x60 && vk <= 0x69) Press(vk == 0x60 ? 10 : vk - 0x61);
            else if (vk == 0x08) Press(11);
            else if (vk == 0x2E) Pad.Clear();
            else if (vk == 0x0D) { if (Pad.CanOk) Press(9); }
            else if (vk == 0x1B) { if (Now == Mode.Setup) Pad.Cancel(); else Pad.Clear(); }
        }

        /// <summary>Key 0-8 = digits 1-9, 9 = OK (bottom left), 10 = 0, 11 = delete.</summary>
        public void Press(int key)
        {
            if (Pad == null || fadeOutAt >= 0) return;
            if (key == 9 && !Pad.CanOk) return;
            if (key == 11 && Pad.Count == 0) return;
            pressKey = key;
            pressAt = T;
            anim.Start();
            if (key < 9) Pad.Digit((char)('1' + key));
            else if (key == 10) Pad.Digit('0');
            else if (key == 11) Pad.Back();
            else Pad.Ok();
            var w = MainScreen;
            if (w != null) w.Invalidate();
        }

        public void Mouse(GlassScreen w, Point at, bool down)
        {
            if (!w.Main || Pad == null || Now == Mode.Black) return;
            var p = new PointF(at.X / w.S, at.Y / w.S);
            var L = GlassArt.Plan.For(new SizeF(w.ClientSize.Width / w.S, w.ClientSize.Height / w.S), true);
            int over = -1;
            for (int i = 0; i < 12; i++)
            {
                var r = L.Key(i);
                float dx = p.X - (r.X + r.Width / 2), dy = p.Y - (r.Y + r.Height / 2);
                if (dx * dx + dy * dy <= r.Width * r.Width / 4) { over = i; break; }
            }
            if ((over == 9 && !Pad.CanOk) || (over == 11 && Pad.Count == 0)) over = -1;
            if (!down) { if (over != hoverKey) { hoverKey = over; w.Invalidate(); } return; }
            if (over >= 0) Press(over);
            else if (Now == Mode.Setup && L.Cancel.Contains(p)) Pad.Cancel();
        }

        // ---- time ----

        void Animate()
        {
            double t = T;
            bool busy = false;
            if (windowInAt >= 0)
            {
                double f = (t - windowInAt) / FadeIn;
                if (f >= 1) { f = 1; windowInAt = -1; } else busy = true;
                foreach (var w in screens) w.SetAlpha((byte)(255 * Ease(f)));
            }
            if (fadeOutAt >= 0)
            {
                double f = Math.Max(0, (t - fadeOutAt) / FadeOut);
                if (f >= 1)
                {
                    fadeOutAt = -1;
                    foreach (var w in screens) w.Visible = false;
                    StopGuard();   // gone from sight: keys are yours again at once
                    if (closeWhenFaded || Now == Mode.Setup) Shut();
                    else anim.Stop();
                    return;
                }
                busy = true;
                foreach (var w in screens) w.SetAlpha((byte)(255 * (1 - Ease(f))));
            }
            if (glassAt >= 0)
            {
                if (t - glassAt >= FadeIn) glassAt = -1; else busy = true;
                foreach (var w in screens) w.Invalidate();
            }
            bool pad = (pressAt >= 0 && t - pressAt < PressFade + 0.05) || (Pad != null && Pad.ShakeAt >= 0 && t - Pad.ShakeAt < Shake + 0.05);
            if (pad) { busy = true; var w = MainScreen; if (w != null) w.Invalidate(); }
            if (!busy) anim.Stop();
        }

        void Tick()
        {
            if (!Open) return;
            // Stay above everything: a topmost app (or this widget) may have come up over the glass.
            if (++ticks % 4 == 0) foreach (var w in screens) w.Raise();
            if (Now != Mode.Black)
            {
                string minute = DateTime.Now.ToString("HH:mm");
                if (minute != shownMinute) { shownMinute = minute; foreach (var w in screens) w.Invalidate(); }
                if (Pad != null && (Pad.Waiting || Pad.WaitShown)) { var w = MainScreen; if (w != null) w.Invalidate(); }   // the countdown
            }
            // Ctrl+Alt+Del opens Windows' own screen, where no app can block anything (Task Manager could end this
            // one). So while armed, coming back from that screen locks Windows: then only your Windows sign-in
            // gets past, and signing in removes the glass.
            if (guard != null && guardForLock && !windowsLocked)
            {
                if (!InputDesktopIsDefault()) sasPending = true;
                else if (sasPending) { sasPending = false; LockWorkStation(); }
            }
        }

        static bool InputDesktopIsDefault()
        {
            IntPtr d = OpenInputDesktop(0, false, 0x0001);
            if (d == IntPtr.Zero) return false;   // Windows' secure screen refuses us
            try
            {
                var name = new StringBuilder(64);
                int needed;
                return GetUserObjectInformation(d, 2, name, name.Capacity * 2, out needed) && name.ToString() == "Default";
            }
            finally { CloseDesktop(d); }
        }

        static double Ease(double f) { f = Math.Max(0, Math.Min(1, f)); return f * f * (3 - 2 * f); }

        // ---- drawing ----

        public void Paint(GlassScreen w, Graphics g)
        {
            if (Now == Mode.Black || w.Layer == null) { g.Clear(Color.Black); return; }
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            var all = new Rectangle(0, 0, w.Layer.Width, w.Layer.Height);
            g.DrawImage(w.Layer, all, all, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.ScaleTransform(w.S, w.S);
            var L = GlassArt.Plan.For(new SizeF(w.ClientSize.Width / w.S, w.ClientSize.Height / w.S), w.Main);
            GlassArt.Clock(g, w.Layer, L, w.S, DateTime.Now, w.Word);
            if (w.Main && Pad != null)
            {
                double t = T;
                float press = pressAt < 0 ? 0 : (float)Math.Max(0, 1 - (t - pressAt) / PressFade);
                float shake = Pad.ShakeAt < 0 ? 0 : (float)Math.Max(0, 1 - (t - Pad.ShakeAt) / Shake);
                float shift = shake <= 0 ? 0 : (float)(16 * Math.Sin((1 - shake) * Math.PI * 7) * shake);
                GlassArt.PadState(g, L, Pad, pressKey, press, hoverKey, shift, t);
            }
            if (glassAt >= 0)
            {
                g.ResetTransform();
                int a = (int)(255 * (1 - Ease((T - glassAt) / FadeIn)));
                if (a > 0) using (var b = new SolidBrush(Color.FromArgb(a, 0, 0, 0))) g.FillRectangle(b, 0, 0, w.ClientSize.Width, w.ClientSize.Height);
            }
        }

        /// <summary>
        /// ThermalGuard.exe --lock-demo, for testing on the real screens: black, then the glass, until the right
        /// PIN or 20 s. Runs only with THERMALGUARD_FOLDER set (a test folder with a test PIN, 2580), never on
        /// your own PIN. A small text box stands in for your apps: anything typed into it means a key got past.
        /// Writes demo.txt in that folder; exit 0 = unlocked by the PIN.
        /// </summary>
        public static int Demo(bool setup = false)
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THERMALGUARD_FOLDER"))) return 3;
            if (!setup && !LockPin.Exists) LockPin.Set("2580");
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();
            Action<string> note = s => log.AppendLine((sw.ElapsedMilliseconds / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + "  " + s);
            int code = 2;
            var ctx = new ApplicationContext();
            var app = new Form { Text = "stand-in app", Width = 360, Height = 120, StartPosition = FormStartPosition.Manual, Left = 40, Top = 40 };
            var box = new TextBox { Dock = DockStyle.Fill, Multiline = true };
            app.Controls.Add(box);
            app.Show();
            app.Activate();
            box.Focus();
            var shades = new Shades();
            var timer = new Timer { Interval = 50 };
            bool glass = false, done = false;
            timer.Tick += (o, e) =>
            {
                double t = sw.Elapsed.TotalSeconds;
                if (!glass && t > 0.8 && !setup) { glass = true; note("glass"); shades.Glass(); }
                if (shades.Pad != null && shades.Pad.Wrong > 0 && !log.ToString().Contains("wrong")) note("wrong PIN seen");
                if (!done && shades.CollectUnlock()) { done = true; code = 0; note("unlocked"); shades.Close(); }
                if (done && t > 0 && shades.fadeOutAt < 0 && !shades.Open) { timer.Stop(); note("closed; stand-in app got: '" + box.Text + "'"); ctx.ExitThread(); }
                if (t > 20) { timer.Stop(); note("timeout; stand-in app got: '" + box.Text + "'"); shades.Close(); ctx.ExitThread(); }
            };
            if (setup)
            {
                note("setup");
                shades.Setup(line => { note("done: " + (line ?? "cancelled")); if (line != null) code = LockPin.Check("1357") ? 0 : 4; done = true; });
            }
            else
            {
                note("capture + black + armed");
                shades.Capture();
                shades.Black();
                shades.Arm();
            }
            timer.Start();
            Application.Run(ctx);
            app.Close();
            System.IO.File.WriteAllText(System.IO.Path.Combine(Settings.Folder, "demo.txt"), log.ToString());
            return code;
        }

        /// <summary>
        /// ThermalGuard.exe --glass out.png: the glass as it looks on this laptop's displays, over the desktop
        /// wallpaper (not your screen), in a few states. Changes nothing.
        /// </summary>
        public static void Preview(string path)
        {
            float s;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) s = g.DpiX / 96f;
            Bitmap tinyWall = null;
            try
            {
                string wall = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
                if (System.IO.File.Exists(wall))
                    using (var img = Image.FromFile(wall))
                    {
                        tinyWall = new Bitmap(Math.Max(8, img.Width / 16), Math.Max(8, img.Height / 16), PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(tinyWall)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(img, 0, 0, tinyWall.Width, tinyWall.Height); }
                        GlassArt.Blur(tinyWall, 2, 3);
                    }
            }
            catch { }
            var main = Screen.PrimaryScreen.Bounds.Size;
            var states = new[] { "lock", "wrong", "setup" };
            var frames = new List<Bitmap>();
            var sw = Stopwatch.StartNew();
            using (var layer = GlassArt.Layer(tinyWall, main, s, true, false))
            using (var setupLayer = GlassArt.Layer(tinyWall, main, s, true, true))
            {
                long buildMs = sw.ElapsedMilliseconds;
                foreach (string state in states)
                {
                    var f = new Bitmap(main.Width, main.Height, PixelFormat.Format32bppPArgb);
                    var pad = new Pad(state == "setup" ? Pad.Step.Choose : Pad.Step.Lock, state == "setup" ? 0 : 4, () => 10, a => a());
                    if (state == "lock") { pad.Digit('1'); pad.Digit('2'); }
                    if (state == "wrong") pad.ShowWrong(3);
                    if (state == "setup") { pad.Digit('1'); pad.Digit('2'); pad.Digit('3'); pad.Digit('4'); pad.Digit('5'); }
                    using (var g = Graphics.FromImage(f))
                    {
                        var L0 = state == "setup" ? setupLayer : layer;
                        g.DrawImage(L0, 0, 0, L0.Width, L0.Height);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.ScaleTransform(s, s);
                        var L = GlassArt.Plan.For(new SizeF(main.Width / s, main.Height / s), true);
                        using (var word = new GlassArt.Word()) GlassArt.Clock(g, L0, L, s, new DateTime(2026, 12, 3, 14, 32, 0), word);
                        GlassArt.PadState(g, L, pad, state == "lock" ? 4 : -1, state == "lock" ? 0.8f : 0, state == "setup" ? 9 : -1, 0, 10);
                    }
                    frames.Add(f);
                }
                Console.WriteLine("layer build " + buildMs / 2 + " ms each");
            }
            foreach (var screen in Screen.AllScreens)
            {
                if (screen.Primary) continue;
                using (var side = GlassArt.Layer(tinyWall, screen.Bounds.Size, s, false, false))
                {
                    var f = new Bitmap(side.Width, side.Height, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(f))
                    {
                        g.DrawImage(side, 0, 0, side.Width, side.Height);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.ScaleTransform(s, s);
                        using (var word = new GlassArt.Word()) GlassArt.Clock(g, side, GlassArt.Plan.For(new SizeF(side.Width / s, side.Height / s), false), s, new DateTime(2026, 12, 3, 14, 32, 0), word);
                    }
                    frames.Add(f);
                }
            }
            for (int i = 0; i < frames.Count; i++)
            {
                frames[i].Save(i == 0 ? path : System.IO.Path.ChangeExtension(path, null) + "-" + (i < states.Length ? states[i] : "side" + (i - states.Length + 1)) + ".png", ImageFormat.Png);
                frames[i].Dispose();
            }
            if (tinyWall != null) tinyWall.Dispose();
        }
    }

    /// <summary>Wrong PINs, counted together for the pad on the glass and the phone: every fifth one means 30 s of waiting.
    /// Only the right PIN starts the count again, not the glass going dark.</summary>
    sealed class Tries
    {
        readonly Func<double> now;
        double until = -1, checkingUntil = -1;
        public int Wrong { get; private set; }
        public Tries(Func<double> now) { this.now = now; }
        public double WaitSeconds { get { return Math.Max(0, until - now()); } }
        public bool Waiting { get { return WaitSeconds > 0; } }
        public void Miss() { Wrong++; if (Wrong % 5 == 0) until = now() + 30; }
        public void Clear() { Wrong = 0; until = -1; }

        /// <summary>One PIN from the phone at a time: false while another is being checked (at most 5 s).</summary>
        public bool Begin() { if (now() < checkingUntil) return false; checkingUntil = now() + 5; return true; }
        public void End(bool right) { checkingUntil = -1; if (right) Clear(); else Miss(); }
    }

    /// <summary>The PIN being typed: unlocking, or setting / changing the PIN.</summary>
    sealed class Pad
    {
        public enum Step { Lock, Current, Choose, Confirm, Saved }

        readonly StringBuilder digits = new StringBuilder();
        readonly Func<double> now;
        readonly Action<Action> post;
        string chosen;

        public Step Now { get; private set; }
        public int Need { get; private set; }          // digits that complete the entry; 0 = the OK key does
        public bool Changing { get; private set; }     // setup that started from an existing PIN
        public bool Busy { get; private set; }         // checking or saving
        public bool Warn { get; private set; }
        public string Title { get; private set; }
        readonly Tries tries;
        public int Wrong { get { return tries.Wrong; } }
        public double ShakeAt = -1;
        public bool WaitShown;
        public event Action Changed;
        public event Action<bool> Finished;

        public Pad(Step step, int need, Func<double> now, Action<Action> post, Tries shared = null)
        {
            tries = shared ?? new Tries(now);
            this.now = now;
            this.post = post;
            Now = step;
            Need = need;
            Changing = step == Step.Current;
            Title = Base();
        }

        public int Count { get { return digits.Length; } }
        public bool Waiting { get { return tries.Waiting; } }
        public bool CanOk { get { return Now == Step.Choose && digits.Length >= 4 && !Busy; } }
        public bool Setup { get { return Now != Step.Lock; } }

        /// <summary>How many dots: the PIN's length when it is known, else what is typed (at least 4).</summary>
        public int Dots
        {
            get
            {
                if (Now == Step.Lock || Now == Step.Current) return Need;
                if (Now == Step.Confirm) return chosen.Length;
                return Math.Max(4, Math.Min(8, digits.Length));
            }
        }

        public string Line
        {
            get
            {
                WaitShown = Waiting;
                if (WaitShown) return "Too many tries · wait " + Math.Ceiling(tries.WaitSeconds).ToString("0") + " s";
                return Title;
            }
        }

        public string Sub
        {
            get
            {
                if (Now == Step.Choose && !Warn) return "4 to 8 digits, then OK";
                if (Now == Step.Current && !Warn) return "to change it";
                return null;
            }
        }

        public string Hint
        {
            get
            {
                if (Now == Step.Lock && Wrong >= 3)
                    return "Forgot it? Press Ctrl+Alt+Del, then sign in to Windows.";
                return null;
            }
        }

        string Base()
        {
            switch (Now)
            {
                case Step.Lock: return "Enter your PIN";
                case Step.Current: return "Enter your current PIN";
                case Step.Choose: return "Choose a PIN";
                case Step.Confirm: return "Enter it again";
                default: return "PIN saved";
            }
        }

        void Say(string title, bool warn) { Title = title; Warn = warn; }
        void Fire() { var c = Changed; if (c != null) c(); }
        void Done(bool ok) { var f = Finished; if (f != null) f(ok); }

        public void Digit(char c)
        {
            if (Busy || Now == Step.Saved || Waiting || digits.Length >= 8) return;
            if (Warn) Say(Base(), false);
            digits.Append(c);
            Fire();
            int need = Now == Step.Confirm ? chosen.Length : Need;
            if (need > 0 && digits.Length == need) Enter();
        }

        public void Back() { if (Busy || digits.Length == 0) return; digits.Length--; Fire(); }
        public void Clear() { if (Busy || digits.Length == 0) return; digits.Clear(); Fire(); }
        public void Ok() { if (CanOk) Enter(); }
        public void Cancel() { if (Setup && !Busy) Done(false); }

        /// <summary>For the preview: as after a wrong PIN.</summary>
        public void ShowWrong(int times) { while (tries.Wrong < times) tries.Miss(); Say("Wrong PIN", true); }

        /// <summary>A wrong PIN came from the phone: the glass shows it too.</summary>
        public void PhoneWrong()
        {
            if (Now != Step.Lock || Busy) return;
            digits.Clear();
            ShakeAt = now();
            Say("Wrong PIN", true);
            Fire();
        }

        void Enter()
        {
            string d = digits.ToString();
            switch (Now)
            {
                case Step.Lock:
                case Step.Current:
                    Busy = true;
                    Fire();
                    Task.Run(() => LockPin.Check(d)).ContinueWith(t => post(() => Checked(!t.IsFaulted && t.Result)));
                    break;
                case Step.Choose:
                    chosen = d;
                    digits.Clear();
                    Now = Step.Confirm;
                    Say(Base(), false);
                    Fire();
                    break;
                case Step.Confirm:
                    if (d != chosen)
                    {
                        chosen = null;
                        digits.Clear();
                        Now = Step.Choose;
                        ShakeAt = now();
                        Say("They didn't match · choose a PIN", true);
                        Fire();
                        break;
                    }
                    Busy = true;
                    Fire();
                    Task.Run(() => LockPin.Set(d)).ContinueWith(t => post(() => Saved(!t.IsFaulted)));
                    break;
            }
        }

        void Checked(bool ok)
        {
            Busy = false;
            digits.Clear();
            if (ok)
            {
                tries.Clear();
                if (Now == Step.Lock) { Fire(); Done(true); return; }
                Now = Step.Choose;
                Need = 0;
                Say("Choose a new PIN", false);
                Fire();
                return;
            }
            tries.Miss();
            ShakeAt = now();
            Say("Wrong PIN", true);
            Fire();
        }

        void Saved(bool ok)
        {
            Busy = false;
            digits.Clear();
            if (!ok) { Now = Step.Choose; chosen = null; Say("Couldn't save it · choose a PIN", true); Fire(); return; }
            Now = Step.Saved;
            Say(Base(), false);
            Fire();
            Done(true);
        }
    }

    /// <summary>One display's window: black, or the glass.</summary>
    sealed class GlassScreen : Form
    {
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, int key, byte alpha, int flags);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        readonly Shades owner;
        public readonly bool Main;
        public readonly string Device;
        public readonly float S;
        public Bitmap Layer { get; private set; }
        public readonly GlassArt.Word Word = new GlassArt.Word();
        byte alpha;

        public GlassScreen(Shades owner, Screen screen, float s, byte alpha)
        {
            this.owner = owner;
            this.alpha = alpha;
            Main = screen.Primary;
            Device = screen.DeviceName;
            S = s;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            Bounds = screen.Bounds;
            TopMost = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
        }

        protected override bool ShowWithoutActivation { get { return true; } }   // your window keeps the focus; keys come through the guard
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008 | 0x00080000;   // NOACTIVATE | TOOLWINDOW | TOPMOST | LAYERED
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetLayeredWindowAttributes(Handle, 0, alpha, 2);
        }

        public void SetAlpha(byte a)
        {
            if (a == alpha) return;
            alpha = a;
            if (IsHandleCreated) SetLayeredWindowAttributes(Handle, 0, a, 2);
        }

        public void SetLayer(Bitmap b)
        {
            if (Layer != null) Layer.Dispose();
            Layer = b;
            Word.Dispose();
        }

        public void Raise()
        {
            if (IsHandleCreated && Visible) SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { try { owner.Paint(this, e.Graphics); } catch (Exception x) { Program.Crash(x); } }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); owner.Mouse(this, e.Location, false); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) owner.Mouse(this, e.Location, true); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) SetLayer(null);
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A low-level keyboard hook: while it lives, every key is swallowed before any app sees it and handed to the
    /// glass instead. Ctrl+Alt+Del is the one key Windows never lets an app take.
    /// </summary>
    sealed class KeyGuard : IDisposable
    {
        delegate IntPtr Proc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, Proc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        readonly Proc proc;   // kept alive as long as the hook
        readonly Action<int> onKey;
        IntPtr hook;

        public KeyGuard(Action<int> onKey)
        {
            this.onKey = onKey;
            proc = Hook;
            hook = SetWindowsHookEx(13, proc, GetModuleHandle(null), 0);   // WH_KEYBOARD_LL
        }

        IntPtr Hook(int code, IntPtr w, IntPtr l)
        {
            if (code < 0 || hook == IntPtr.Zero) return CallNextHookEx(hook, code, w, l);
            int msg = (int)w;
            if (msg == 0x100 || msg == 0x104)   // key down (or with Alt)
            {
                int vk = Marshal.ReadInt32(l);
                try { onKey(vk); } catch { }
            }
            return (IntPtr)1;
        }

        public void Dispose()
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }
    }

    /// <summary>How the glass looks. Units are 96-dpi pixels times the screen scale, like the widget.</summary>
    static class GlassArt
    {
        static readonly FontFamily ClockFace = Family("Segoe UI Variable Display", "Segoe UI");
        static readonly FontFamily KeyFace = Family("Segoe UI Variable Display", "Segoe UI Light");
        static readonly FontFamily UiFace = Family("Segoe UI Variable Text Semibold", "Segoe UI Semibold");
        static readonly FontFamily TextFace = Family("Segoe UI Variable Text", "Segoe UI");
        static readonly string[] Letters = { "", "ABC", "DEF", "GHI", "JKL", "MNO", "PQRS", "TUV", "WXYZ" };
        static readonly CultureInfo DateCulture = CultureInfo.GetCultureInfo("en-GB");

        static FontFamily Family(params string[] names)
        {
            foreach (string n in names) try { return new FontFamily(n); } catch (ArgumentException) { }
            return FontFamily.GenericSansSerif;
        }

        /// <summary>Where things go on a screen of the given logical size.</summary>
        public sealed class Plan
        {
            public const float D = 80, Gx = 28, Gy = 17;
            public float W, H, Cx, LockY, DateY, TimeY, TimeSize, TitleY, PadTop, NoteY;
            public RectangleF Cancel;

            public static Plan For(SizeF size, bool main)
            {
                var p = new Plan { W = size.Width, H = size.Height, Cx = size.Width / 2 };
                if (main)
                {
                    p.TimeSize = Math.Max(96, Math.Min(200, size.Height * 0.15f));
                    p.LockY = size.Height * 0.062f;
                    p.DateY = p.LockY + 22;
                    p.TimeY = p.DateY + 22;
                    float after = p.TimeY + p.TimeSize * 1.22f;
                    float block = 92 + 4 * D + 3 * Gy;
                    float room = size.Height - 64 - after;
                    p.TitleY = after + Math.Max(20, (room - block) * 0.34f);
                }
                else
                {
                    p.TimeSize = Math.Max(96, Math.Min(220, size.Height * 0.18f));
                    p.DateY = size.Height * 0.36f;
                    p.LockY = p.DateY - 22;
                    p.TimeY = p.DateY + 22;
                    p.TitleY = size.Height;
                }
                p.PadTop = p.TitleY + 92;
                p.NoteY = p.PadTop + 4 * D + 3 * Gy + 24;
                p.Cancel = new RectangleF(p.Cx - 60, p.NoteY - 6, 120, 30);
                return p;
            }

            public RectangleF Key(int i)
            {
                int row = i / 3, col = i % 3;
                return new RectangleF(Cx - 1.5f * D - Gx + col * (D + Gx), PadTop + row * (D + Gy), D, D);
            }
        }

        // ---- the backdrop ----

        /// <summary>The screen as it is now, 1/16 size and blurred.</summary>
        public static Bitmap Tiny(Rectangle b)
        {
            int w = Math.Max(8, b.Width / 16), h = Math.Max(8, b.Height / 16);
            var small = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var full = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(full)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(full, new Rectangle(0, 0, w, h));
                }
            }
            Blur(small, 2, 3);
            return small;
        }

        public static void Blur(Bitmap b, int r, int passes)
        {
            var rect = new Rectangle(0, 0, b.Width, b.Height);
            var data = b.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int w = b.Width, h = b.Height;
            var px = new int[w * h];
            var tmp = new int[w * h];
            for (int y = 0; y < h; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * w, w);
            for (int p = 0; p < passes; p++) { Box(px, tmp, w, h, r, 1, w); Box(tmp, px, h, w, r, w, 1); }
            for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, data.Scan0 + y * data.Stride, w);
            b.UnlockBits(data);
        }

        // One box-blur pass along lines of n pixels (step apart); lines are 'next' apart.
        static void Box(int[] src, int[] dst, int n, int lines, int r, int step, int next)
        {
            int div = 2 * r + 1;
            for (int line = 0; line < lines; line++)
            {
                int start = line * next;
                for (int i = 0; i < n; i++)
                {
                    int sr = 0, sg = 0, sb = 0;
                    for (int k = -r; k <= r; k++)
                    {
                        int j = Math.Max(0, Math.Min(n - 1, i + k));
                        int c = src[start + j * step];
                        sr += (c >> 16) & 255; sg += (c >> 8) & 255; sb += c & 255;
                    }
                    dst[start + i * step] = unchecked((int)0xFF000000) | ((sr / div) << 16) | ((sg / div) << 8) | (sb / div);
                }
            }
        }

        /// <summary>The glass for one screen, drawn once: the blurred screen deepened and frosted, and on the main screen the keys.</summary>
        public static Bitmap Layer(Bitmap tiny, Size px, float s, bool main, bool setup)
        {
            var back = Backdrop(tiny, px);
            var all = new Rectangle(0, 0, px.Width, px.Height);
            if (!main) return back;

            var layer = back.Clone(all, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(layer))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.ScaleTransform(s, s);
                var L = Plan.For(new SizeF(px.Width / s, px.Height / s), true);
                using (var digit = new Font(KeyFace, 34f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var small = new Font(UiFace, 8.6f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var white = new SolidBrush(Color.White))
                using (var soft = new SolidBrush(Color.FromArgb(205, 255, 255, 255)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    for (int i = 0; i < 12; i++)
                    {
                        if (i == 9 || i == 11) continue;   // OK and delete come and go with what is typed
                        var r = L.Key(i);
                        Pane(g, back, r, s, 1.16f);
                        int n = i == 10 ? 0 : i + 1;
                        string letters = n >= 2 && n <= 9 ? Letters[n - 1] : "";
                        float cy = r.Y + r.Height / 2 - (letters.Length > 0 ? 6 : 1);
                        g.DrawString(n.ToString(), digit, white, new RectangleF(r.X, cy - 24, r.Width, 48), sf);
                        if (letters.Length > 0)
                            g.DrawString(Spaced(letters), small, soft, new RectangleF(r.X, cy + 20, r.Width, 14), sf);
                    }
                Padlock(g, L.Cx, L.LockY, 1f, 235);
            }
            back.Dispose();
            return layer;
        }

        static string Spaced(string s) { return string.Join(" ", s.ToCharArray().Select(c => c.ToString())); }

        /// <summary>
        /// The screen behind the glass, full size: the tiny copy deepened, its colours lifted and its edges
        /// darkened (done at 1/16 size, where it is cheap), enlarged smoothly in two steps, then a fine frost grain.
        /// </summary>
        public static Bitmap Backdrop(Bitmap tiny, Size px)
        {
            using (var toned = Toned(tiny))
            using (var mid = new Bitmap(toned.Width * 4, toned.Height * 4, PixelFormat.Format32bppPArgb))
            {
                Stretch(toned, mid, InterpolationMode.HighQualityBicubic);
                var full = new Bitmap(px.Width, px.Height, PixelFormat.Format32bppPArgb);
                Stretch(mid, full, InterpolationMode.HighQualityBilinear);
                Frost(full);
                return full;
            }
        }

        static void Stretch(Bitmap src, Bitmap dst, InterpolationMode mode)
        {
            using (var g = Graphics.FromImage(dst))
            using (var ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);   // no dark seam at the screen edges
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = mode;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, dst.Width, dst.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
        }

        /// <summary>The tiny copy with richer colour, a deeper tone and light falling off towards the edges.</summary>
        static Bitmap Toned(Bitmap tiny)
        {
            Bitmap b;
            if (tiny != null) b = tiny.Clone(new Rectangle(0, 0, tiny.Width, tiny.Height), PixelFormat.Format32bppArgb);
            else
            {
                b = new Bitmap(160, 100, PixelFormat.Format32bppArgb);   // no copy: a quiet dusk gradient
                using (var g = Graphics.FromImage(b))
                using (var lb = new LinearGradientBrush(new Rectangle(0, 0, 160, 100), Color.FromArgb(58, 74, 128), Color.FromArgb(112, 64, 118), 35f))
                    g.FillRectangle(lb, 0, 0, 160, 100);
            }
            int w = b.Width, h = b.Height;
            var data = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            var px = new int[w];
            const float sat = 1.45f, k = 0.68f;
            for (int y = 0; y < h; y++)
            {
                IntPtr row = data.Scan0 + y * data.Stride;
                Marshal.Copy(row, px, 0, w);
                float ny = (y + 0.5f) / h - 0.5f;
                for (int x = 0; x < w; x++)
                {
                    int c = px[x];
                    float r = (c >> 16) & 255, gr = (c >> 8) & 255, bl = c & 255;
                    float l = 0.2126f * r + 0.7152f * gr + 0.0722f * bl;
                    float nx = (x + 0.5f) / w - 0.5f;
                    float d = (nx * nx) / 0.36f + (ny * ny) / 0.42f;               // 0 in the middle, ~1.3 in the corners
                    float fall = 1 - 0.46f * Smooth(0.18f, 1.25f, d);               // the edges of the pane darker
                    float m = k * fall;
                    r = (l + (r - l) * sat) * m + 3; gr = (l + (gr - l) * sat) * m + 3.5f; bl = (l + (bl - l) * sat) * m + 6;   // a breath of cool light
                    px[x] = unchecked((int)0xFF000000) | (Byte(r) << 16) | (Byte(gr) << 8) | Byte(bl);
                }
                Marshal.Copy(px, 0, row, w);
            }
            b.UnlockBits(data);
            return b;
        }

        static float Smooth(float a, float b, float x) { float t = Math.Max(0, Math.Min(1, (x - a) / (b - a))); return t * t * (3 - 2 * t); }
        static int Byte(float v) { return v <= 0 ? 0 : v >= 255 ? 255 : (int)(v + 0.5f); }

        /// <summary>A fine grain over the full picture: it reads as frosted glass, and smooth gradients never band.</summary>
        static void Frost(Bitmap b)
        {
            int w = b.Width, h = b.Height;
            var data = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            var px = new int[w];
            uint seed = 2463534242;
            for (int y = 0; y < h; y++)
            {
                IntPtr row = data.Scan0 + y * data.Stride;
                Marshal.Copy(row, px, 0, w);
                for (int x = 0; x < w; x++)
                {
                    seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
                    int n = (int)(seed % 7) - 3;
                    int c = px[x];
                    int r = ((c >> 16) & 255) + n, g = ((c >> 8) & 255) + n, bl = (c & 255) + n;
                    r = r < 0 ? 0 : r > 255 ? 255 : r; g = g < 0 ? 0 : g > 255 ? 255 : g; bl = bl < 0 ? 0 : bl > 255 ? 255 : bl;
                    px[x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | bl;
                }
                Marshal.Copy(px, 0, row, w);
            }
            b.UnlockBits(data);
        }

        // ---- glass pieces ----

        /// <summary>
        /// A round pane of clear glass: what is behind it a little magnified in the middle, bent and squeezed along
        /// its thick edge, a whisper of frost, light caught inside the edge and a thin bright rim.
        /// </summary>
        public static void Pane(Graphics g, Bitmap behind, RectangleF r, float s, float zoom)
        {
            // A soft shadow lifts it off a bright backdrop.
            for (int i = 1; i <= 3; i++)
                using (var b = new SolidBrush(Color.FromArgb(9, 0, 0, 0)))
                    g.FillEllipse(b, r.X - i, r.Y - i + 2.5f, r.Width + 2 * i, r.Height + 2 * i);
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(r);
                var state = g.Save();
                g.SetClip(path, CombineMode.Intersect);
                if (behind != null)
                {
                    Lens(g, behind, r, s, zoom);
                    float band = r.Width * 0.12f;
                    using (var ring = new GraphicsPath(FillMode.Alternate))
                    {
                        ring.AddEllipse(r);
                        ring.AddEllipse(r.X + band, r.Y + band, r.Width - 2 * band, r.Height - 2 * band);
                        g.SetClip(ring, CombineMode.Intersect);
                        Lens(g, behind, r, s, 0.72f);   // the edge shows a wider, squeezed view: light bending
                        g.Restore(state);
                        state = g.Save();
                        g.SetClip(path, CombineMode.Intersect);
                    }
                }
                using (var frost = new SolidBrush(Color.FromArgb(16, 255, 255, 255))) g.FillPath(frost, path);
                using (var pb = new PathGradientBrush(path) { CenterColor = Color.FromArgb(0, 255, 255, 255), SurroundColors = new[] { Color.FromArgb(52, 255, 255, 255) }, FocusScales = new PointF(0.8f, 0.8f) })
                    g.FillPath(pb, path);
                // Inside the edge: light at the top left, a little shade at the bottom right.
                using (var lb = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), Color.FromArgb(120, 255, 255, 255), Color.FromArgb(70, 0, 0, 0), 55f))
                using (var pen = new Pen(lb, r.Width * 0.06f))
                    g.DrawEllipse(pen, r);
                g.Restore(state);
                Rim(g, r, 1.1f, 1f);
            }
        }

        static void Lens(Graphics g, Bitmap behind, RectangleF r, float s, float zoom)
        {
            float cx = (r.X + r.Width / 2) * s, cy = (r.Y + r.Height / 2) * s;
            float hw = r.Width * s / 2 / zoom, hh = r.Height * s / 2 / zoom;
            g.DrawImage(behind, r, new RectangleF(cx - hw, cy - hh, 2 * hw, 2 * hh), GraphicsUnit.Pixel);
        }

        /// <summary>A rim of light: bright at the top left, a glint at the bottom right.</summary>
        static void Rim(Graphics g, RectangleF r, float width, float strength)
        {
            var box = new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2);
            using (var lb = new LinearGradientBrush(box, Color.White, Color.White, 55f))
            {
                lb.InterpolationColors = new ColorBlend(3)
                {
                    Colors = new[] { Color.FromArgb((int)(200 * strength), 255, 255, 255), Color.FromArgb((int)(28 * strength), 255, 255, 255), Color.FromArgb((int)(120 * strength), 255, 255, 255) },
                    Positions = new[] { 0f, 0.55f, 1f }
                };
                using (var pen = new Pen(lb, width)) g.DrawEllipse(pen, r);
            }
        }

        public static void Padlock(Graphics g, float cx, float cy, float k, int alpha)
        {
            using (var pen = new Pen(Color.FromArgb(alpha, 255, 255, 255), 2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawArc(pen, cx - 4.6f * k, cy - 10f * k, 9.2f * k, 10f * k, 180, 180);
                g.DrawLine(pen, cx - 4.6f * k, cy - 5f * k, cx - 4.6f * k, cy - 1.5f * k);
                g.DrawLine(pen, cx + 4.6f * k, cy - 5f * k, cx + 4.6f * k, cy - 1.5f * k);
            }
            using (var b = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
            using (var body = Look.Round(new RectangleF(cx - 7.5f * k, cy - 1.5f * k, 15 * k, 11.5f * k), 2.6f * k))
                g.FillPath(b, body);
        }

        static void Backspace(Graphics g, float cx, float cy, int alpha)
        {
            using (var pen = new Pen(Color.FromArgb(alpha, 255, 255, 255), 1.8f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawPolygon(pen, new[] { new PointF(cx - 14, cy), new PointF(cx - 6.5f, cy - 9), new PointF(cx + 13, cy - 9), new PointF(cx + 13, cy + 9), new PointF(cx - 6.5f, cy + 9) });
                g.DrawLine(pen, cx - 0.5f, cy - 4, cx + 7.5f, cy + 4);
                g.DrawLine(pen, cx - 0.5f, cy + 4, cx + 7.5f, cy - 4);
            }
        }

        /// <summary>The time drawn as glass for one screen, kept until the minute (or the glass) changes.</summary>
        public sealed class Word : IDisposable
        {
            public string Key;
            public Bitmap Patch;
            public Point At;
            public void Dispose() { if (Patch != null) Patch.Dispose(); Patch = null; Key = null; }
        }

        /// <summary>
        /// Big numerals of glass, worked out pixel by pixel: the backdrop seen through them bends along their thick
        /// edges (it is sampled further in, the way a lens edge pulls the view), light gathers inside the edges and
        /// fades towards the middle, the top edges glint, a thin rim outlines them and a soft shadow sits beneath.
        /// </summary>
        static Word GlassWord(Bitmap behind, string text, FontFamily face, FontStyle style, float size, RectangleF box, float s)
        {
            var word = new Word();
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            using (var path = new GraphicsPath())
            {
                path.AddString(text, face, (int)style, size, box, sf);
                using (var m = new Matrix()) { m.Scale(s, s); path.Transform(m); }   // physical pixels from here on
                var b = path.GetBounds();
                if (b.Width <= 0) return word;
                float em = size * s;
                int pad = (int)(em * 0.22f);
                var area = Rectangle.Intersect(new Rectangle((int)b.X - pad, (int)b.Y - pad, (int)b.Width + 2 * pad, (int)b.Height + 2 * pad),
                                               new Rectangle(0, 0, behind.Width, behind.Height));
                int w = area.Width, h = area.Height, n = w * h;
                if (w < 8 || h < 8) return word;
                using (var m = new Matrix()) { m.Translate(-area.X, -area.Y); path.Transform(m); }

                // Coverage of the glyphs (anti-aliased), how deep inside each pixel is, and the shadow.
                var cover = new float[n];
                using (var mask = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(mask)) { g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.FillPath(Brushes.White, path); }
                    var px = Pixels(mask, new Rectangle(0, 0, w, h));
                    for (int i = 0; i < n; i++) cover[i] = ((px[i] >> 24) & 255) / 255f;
                }
                var depth = (float[])cover.Clone();
                BlurF(depth, w, h, Math.Max(2, (int)(em * 0.075f)), 3);
                int drop = Math.Max(1, (int)(em * 0.03f));
                var shadow = new float[n];
                for (int y = drop; y < h; y++) Array.Copy(cover, (y - drop) * w, shadow, y * w, w);
                BlurF(shadow, w, h, Math.Max(2, (int)(em * 0.06f)), 3);

                var bg = Pixels(behind, area);
                var outp = new int[n];
                float bend = em * 0.55f, top = b.Y - area.Y, tall = Math.Max(1, b.Height);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        int c = bg[i];
                        float r = (c >> 16) & 255, gr = (c >> 8) & 255, bl = c & 255;
                        float sh = shadow[i] * 0.42f * (1 - cover[i]);
                        r *= 1 - sh; gr *= 1 - sh; bl *= 1 - sh;
                        float a = cover[i];
                        if (a > 0)
                        {
                            float gx = (depth[y * w + Math.Min(w - 1, x + 1)] - depth[y * w + Math.Max(0, x - 1)]) * 0.5f;
                            float gy = (depth[Math.Min(h - 1, y + 1) * w + x] - depth[Math.Max(0, y - 1) * w + x]) * 0.5f;
                            int sx = Math.Max(0, Math.Min(w - 1, (int)(x + gx * bend))), sy = Math.Max(0, Math.Min(h - 1, (int)(y + gy * bend)));
                            int sc = bg[sy * w + sx];
                            float d = depth[i];
                            float edge = Math.Max(0, Math.Min(1, (1 - d) * 2.1f - 0.15f));
                            float yn = Math.Max(0, Math.Min(1, (y - top) / tall));
                            float light = 1 - 0.5f * yn;
                            float glint = Math.Max(0, Math.Min(1, gy * 9)) * (1 - 0.6f * yn);   // edges facing up
                            float f = Math.Min(0.96f, 0.2f + 0.6f * edge * light + 0.35f * glint);
                            float lift = 1.12f;
                            float gr2 = (((sc >> 8) & 255) * lift) * (1 - f) + 255 * f;
                            float r2 = (((sc >> 16) & 255) * lift) * (1 - f) + 255 * f;
                            float b2 = ((sc & 255) * lift) * (1 - f) + 255 * f;
                            r += (r2 - r) * a; gr += (gr2 - gr) * a; bl += (b2 - bl) * a;
                        }
                        outp[i] = unchecked((int)0xFF000000) | (Byte(r) << 16) | (Byte(gr) << 8) | Byte(bl);
                    }
                var patch = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                var data = patch.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                for (int y = 0; y < h; y++) Marshal.Copy(outp, y * w, data.Scan0 + y * data.Stride, w);
                patch.UnlockBits(data);
                // A thin rim of light, crisp on top.
                using (var g = Graphics.FromImage(patch))
                using (var lb = new LinearGradientBrush(new RectangleF(0, top - 1, w, tall + 2), Color.FromArgb(235, 255, 255, 255), Color.FromArgb(95, 255, 255, 255), 90f))
                using (var pen = new Pen(lb, Math.Max(1f, s * 0.9f)) { LineJoin = LineJoin.Round })
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawPath(pen, path);
                }
                word.Patch = patch;
                word.At = area.Location;
            }
            return word;
        }

        static int[] Pixels(Bitmap b, Rectangle area)
        {
            var data = b.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var px = new int[area.Width * area.Height];
            for (int y = 0; y < area.Height; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * area.Width, area.Width);
            b.UnlockBits(data);
            return px;
        }

        /// <summary>Box blur of a float field, running sums (cost does not grow with the radius).</summary>
        static void BlurF(float[] a, int w, int h, int r, int passes)
        {
            var tmp = new float[a.Length];
            for (int p = 0; p < passes; p++) { Run(a, tmp, w, h, r, 1, w); Run(tmp, a, h, w, r, w, 1); }
        }

        static void Run(float[] src, float[] dst, int n, int lines, int r, int step, int next)
        {
            float div = 2 * r + 1;
            for (int line = 0; line < lines; line++)
            {
                int start = line * next;
                float sum = 0;
                for (int k = -r; k <= r; k++) sum += src[start + Math.Max(0, Math.Min(n - 1, k)) * step];
                for (int i = 0; i < n; i++)
                {
                    dst[start + i * step] = sum / div;
                    sum += src[start + Math.Min(n - 1, i + r + 1) * step] - src[start + Math.Max(0, i - r) * step];
                }
            }
        }

        static void Text(Graphics g, string text, Font font, Color color, RectangleF box, bool shadow)
        {
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            {
                if (shadow)
                    using (var b = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                        g.DrawString(text, font, b, new RectangleF(box.X, box.Y + 1, box.Width, box.Height), sf);
                using (var b = new SolidBrush(color)) g.DrawString(text, font, b, box, sf);
            }
        }

        /// <summary>Date and time; the time in glass numerals.</summary>
        public static void Clock(Graphics g, Bitmap behind, Plan L, float s, DateTime now, Word word)
        {
            using (var f = new Font(UiFace, L.TimeSize > 120 ? 21f : 19f, FontStyle.Regular, GraphicsUnit.Pixel))
                Text(g, now.ToString("dddd d MMMM", DateCulture), f, Color.FromArgb(236, 255, 255, 255), new RectangleF(0, L.DateY - 12, L.W, 30), true);
            string time = now.ToString("HH:mm"), key = time + "|" + L.TimeSize + "|" + L.W;
            if (word.Key != key && behind != null)
            {
                word.Dispose();
                var made = GlassWord(behind, time, ClockFace, FontStyle.Bold, L.TimeSize, new RectangleF(0, L.TimeY, L.W, L.TimeSize * 1.4f), s);
                word.Patch = made.Patch; word.At = made.At; word.Key = key;
            }
            if (word.Patch != null)
            {
                var state = g.Save();
                g.ResetTransform();
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(word.Patch, new Rectangle(word.At, word.Patch.Size), 0, 0, word.Patch.Width, word.Patch.Height, GraphicsUnit.Pixel);
                g.Restore(state);
            }
            if (L.TitleY >= L.H) Padlock(g, L.Cx, L.LockY, 1f, 235);   // the main screen has it drawn in its layer
        }

        /// <summary>Everything on the pad that changes: title, dots, OK, delete, a pressed key, waiting.</summary>
        public static void PadState(Graphics g, Plan L, Pad pad, int pressKey, float press, int hoverKey, float shift, double now)
        {
            bool waiting = pad.Waiting;
            using (var title = new Font(UiFace, 19f, FontStyle.Regular, GraphicsUnit.Pixel))
                Text(g, pad.Line, title, pad.Warn || waiting ? Color.FromArgb(255, 255, 150, 140) : Color.FromArgb(244, 255, 255, 255),
                     new RectangleF(0, L.TitleY, L.W, 30), true);
            string sub = pad.Sub;
            if (sub != null)
                using (var f = new Font(TextFace, 13.5f, FontStyle.Regular, GraphicsUnit.Pixel))
                    Text(g, sub, f, Color.FromArgb(200, 255, 255, 255), new RectangleF(0, L.TitleY + 27, L.W, 22), true);

            // Dots: hollow for each digit to come, filled for each typed.
            int n = pad.Dots;
            float dy = L.TitleY + (sub != null ? 64 : 50), gap = 25, d = 13;
            float x0 = L.Cx - (n - 1) * gap / 2 + shift;
            using (var fill = new SolidBrush(Color.FromArgb(pad.Busy ? 170 : 245, 255, 255, 255)))
            using (var ring = new Pen(Color.FromArgb(215, 255, 255, 255), 1.4f))
                for (int i = 0; i < n; i++)
                {
                    var r = new RectangleF(x0 + i * gap - d / 2, dy - d / 2, d, d);
                    if (i < pad.Count) g.FillEllipse(fill, r);
                    else g.DrawEllipse(ring, r);
                }

            // A pressed or hovered key lights up; while waiting after too many tries the keys dim.
            for (int i = 0; i < 12; i++)
            {
                var r = L.Key(i);
                if (i == 9 || i == 11) continue;
                if (waiting)
                    using (var b = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillEllipse(b, r);
                else if (i == pressKey && press > 0)
                {
                    using (var b = new SolidBrush(Color.FromArgb((int)(105 * press), 255, 255, 255))) g.FillEllipse(b, r);
                    Rim(g, r, 1.5f, press);
                }
                else if (i == hoverKey)
                    using (var b = new SolidBrush(Color.FromArgb(20, 255, 255, 255))) g.FillEllipse(b, r);
            }

            // OK (bottom left) while choosing a PIN, delete (bottom right) once something is typed.
            var ok = L.Key(9);
            if (pad.CanOk)
            {
                Pane(g, null, ok, 1, 1);
                if ((pressKey == 9 && press > 0) || hoverKey == 9)
                    using (var b = new SolidBrush(Color.FromArgb(pressKey == 9 ? (int)(105 * press) : 20, 255, 255, 255))) g.FillEllipse(b, ok);
                using (var f = new Font(UiFace, 19f, FontStyle.Regular, GraphicsUnit.Pixel))
                    Text(g, "OK", f, Color.White, new RectangleF(ok.X, ok.Y + ok.Height / 2 - 13, ok.Width, 28), false);
            }
            if (pad.Count > 0 && !pad.Busy)
            {
                var del = L.Key(11);
                float a = pressKey == 11 && press > 0 ? 1 - 0.5f * press : 1;
                Backspace(g, del.X + del.Width / 2, del.Y + del.Height / 2, (int)(235 * a));
            }

            // Below the pad: Cancel while setting a PIN; after a few wrong tries, the way out.
            using (var f = new Font(TextFace, 14.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                if (pad.Setup && pad.Now != Pad.Step.Saved)
                    Text(g, "Cancel", f, Color.FromArgb(235, 255, 255, 255), L.Cancel, true);
                else if (pad.Hint != null)
                    using (var h = new Font(TextFace, 13f, FontStyle.Regular, GraphicsUnit.Pixel))
                        Text(g, pad.Hint, h, Color.FromArgb(215, 255, 255, 255), new RectangleF(L.Cx - 260, L.NoteY, 520, 44), true);
            }
        }
    }
}
