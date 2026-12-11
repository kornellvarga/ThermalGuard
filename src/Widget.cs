using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThermalGuard
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--selftest")    // runs the rules on made-up heat; changes nothing
            {
                Environment.Exit(SelfTest.Main(args[1]));
            }
            if (args.Length == 2 && args[0] == "--snapshot")   // draws the widget and its card to a PNG; changes nothing
            {
                Widget.Snapshot(args[1]);
                return;
            }
            if (args.Length == 2 && args[0] == "--glass")      // draws the glass lock over the wallpaper to PNGs; changes nothing
            {
                Shades.Preview(args[1]);
                return;
            }
            if (args.Length >= 1 && args[0] == "--lock-demo")  // the glass on the real screens, with a test PIN in a test folder
            {
                Environment.Exit(Shades.Demo(args.Length == 2 && args[1] == "setup"));
            }
            if (args.Length >= 1 && args.Length <= 3 && args[0] == "--look")   // one webcam glance; exit code + a SEEN line
            {
                // --picture (teach mode): without a face, also a PICTURE line for the widget that started it, in memory only
                Environment.Exit(LookOnce(args.Contains("-v"), args.Contains("--picture")));
            }
            if (args.Length == 1 && args[0] == "--bead-ask")   // one test question on the bead for 3 s, then withdrawn
            {
                Environment.Exit(BeadAsk());
            }
            if (args.Length == 2 && args[0] == "--media")       // pause / resume what is playing
            {
                Environment.Exit(MediaRun(args[1]));
            }
            if (args.Length >= 2 && args[0] == "--gpu-slowdown")   // as admin, once: "allow SID" or "remove"
            {
                Environment.Exit(GpuSlow.Setup(args[1], args.Length > 2 ? args[2] : ""));
            }
            double watchMinutes; int parent;
            if (args.Length == 3 && args[0] == "--watch"                  // while away: watches for your face
                && double.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out watchMinutes)
                && int.TryParse(args[2], out parent))
            {
                Environment.Exit(WatchFor(watchMinutes, parent));
            }
            bool created;
            using (var single = new Mutex(true, @"Local\ThermalGuard.Widget", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (o, e) => Crash(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (o, e) => Crash(e.ExceptionObject as Exception);
                Application.Run(new Widget());
            }
        }

        // Kept apart so the widget itself never loads the camera code; only the short --look process does.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        /// <summary>--bead-ask: checks the host takes Thermal Guard's question (never during his nap: it would ring).</summary>
        static int BeadAsk()
        {
            var st = Settings.Load(false);
            var bead = BeadHttp.For(st);
            if (bead == null) { Console.WriteLine("no BeadKeyFile in settings.ini: no Bead to ask"); return 4; }
            bool nap = bead.NapOn;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000) { System.Threading.Thread.Sleep(100); nap = bead.NapOn; }
            if (nap) { Console.WriteLine("nap on: not asking"); return 2; }
            bead.Ask("Test, no need to answer: " + Presence.TeachQuestion, new[] { Presence.TeachNo, Presence.TeachYes }, 60);
            sw.Restart();
            while (sw.ElapsedMilliseconds < 3000 && bead.State != "failed" && bead.State != "answered") System.Threading.Thread.Sleep(100);
            string seen = bead.State;
            if (seen == "open") bead.Withdraw();
            System.Threading.Thread.Sleep(1000);
            Console.WriteLine("asked: " + seen + (bead.Choice != null ? " (" + bead.Choice + ")" : "") + ", then " + bead.State);
            return seen == "open" || seen == "answered" ? 0 : 1;
        }

        static int LookOnce(bool verbose, bool picture)
        {
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            return Glance.Run(verbose, picture);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int MediaRun(string verb) { return Media.Run(verb); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int WatchFor(double minutes, int parent)
        {
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            return Glance.Watch(minutes, parent);
        }

        public static void Crash(Exception e)
        {
            try
            {
                Directory.CreateDirectory(Settings.Folder);
                File.AppendAllText(Path.Combine(Settings.Folder, "errors.txt"), DateTime.Now + "  " + e + "\r\n");
            }
            catch { }
        }
    }

    /// <summary>A borderless window drawn with per-pixel alpha (soft corners, translucency).</summary>
    class LayeredForm : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref POINT pos, ref SIZE size, IntPtr src, ref POINT srcPos, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

        readonly bool clickThrough;
        protected readonly float S;   // DPI scale; everything is drawn in 96-dpi units times S

        protected LayeredForm(bool clickThrough)
        {
            this.clickThrough = clickThrough;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) S = g.DpiX / 96f;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80;                       // WS_EX_LAYERED | WS_EX_TOOLWINDOW (no taskbar, no Alt-Tab)
                if (clickThrough) cp.ExStyle |= 0x20 | 0x08000000;  // WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected int Px(float units) { return (int)Math.Ceiling(units * S); }

        public Bitmap Frame(float w, float h, Action<Graphics> draw)
        {
            var bmp = new Bitmap(Px(w), Px(h), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                g.ScaleTransform(S, S);
                draw(g);
            }
            return bmp;
        }

        /// <summary>Draws a frame of logical size w x h at (x, y) in screen pixels.</summary>
        protected void Present(float w, float h, int x, int y, Action<Graphics> draw)
        {
            int pw = Px(w), ph = Px(h);
            using (var bmp = Frame(w, h, draw))
            {
                if (Left != x || Top != y || Width != pw || Height != ph) SetBounds(x, y, pw, ph);
                IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
                IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
                var pos = new POINT(x, y); var size = new SIZE(pw, ph); var origin = new POINT(0, 0);
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 };   // AC_SRC_ALPHA
                UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref origin, 0, ref blend, 2);
                SelectObject(mem, old);
                DeleteObject(hbmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    static class Look
    {
        public const string FontName = "Segoe UI";
        public static readonly Color Text = Color.FromArgb(236, 238, 242);
        public static readonly Color Dim = Color.FromArgb(150, 156, 168);
        public static readonly Color Warn = Color.FromArgb(255, 96, 88);

        public static Color Mode(Level l)
        {
            return l == Level.Turbo ? Color.FromArgb(255, 150, 74)
                 : l == Level.Performance ? Color.FromArgb(196, 168, 255)
                 : Color.FromArgb(124, 200, 255);
        }

        static readonly double[] heatAt = { 45, 75, 88, 97 };
        static readonly Color[] heatColor =
        {
            Color.FromArgb(72, 214, 160), Color.FromArgb(255, 206, 92), Color.FromArgb(255, 138, 61), Color.FromArgb(255, 72, 72)
        };

        public static Color Heat(double t)
        {
            if (t <= heatAt[0]) return heatColor[0];
            for (int i = 1; i < heatAt.Length; i++)
            {
                if (t <= heatAt[i])
                {
                    double f = (t - heatAt[i - 1]) / (heatAt[i] - heatAt[i - 1]);
                    Color a = heatColor[i - 1], b = heatColor[i];
                    return Color.FromArgb((int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f));
                }
            }
            return heatColor[heatColor.Length - 1];
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Card(Graphics g, float w, float h, bool lit)
        {
            var r = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
            using (var path = Round(r, 15))
            using (var bg = new LinearGradientBrush(r, Color.FromArgb(244, 36, 39, 47), Color.FromArgb(244, 20, 22, 27), 90f))
            using (var edge = new Pen(Color.FromArgb(lit ? 72 : 40, 255, 255, 255), 1f))
            {
                g.FillPath(bg, path);
                g.DrawPath(edge, path);
            }
        }
    }

    /// <summary>The widget: a gauge (outer ring CPU, inner ring GPU, hottest in the middle) and the mode.</summary>
    sealed class Widget : LayeredForm
    {
        // Words = where the mode word and its dots start: clear of the Bead's ring, which can dock around the dial
        // (the desk bead). The ring reaches 34 units from the dial's centre (31, 31.5).
        const float W = 172, H = 60, Words = 66;
        static readonly RectangleF CloseBox = new RectangleF(W - 21, 5, 15, 15);

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);

        readonly Settings s;
        readonly Asus asus = new Asus();
        readonly Governor gov;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 2000 };
        int seenX = int.MinValue, seenY = int.MinValue;   // where the widget stood at the last step
        readonly System.Windows.Forms.Timer presenceTimer = new System.Windows.Forms.Timer { Interval = 250 };   // away check: quick to react
        DateTime lastPresenceTick = DateTime.Now;
        string shownLive;
        readonly Room room;
        readonly Presence presence;
        readonly BeadHttp heat;              // heat warnings on the Bead (its own question, apart from the away check's)
        readonly Memory memory;
        Door door;
        readonly DetailCard detail = new DetailCard();
        readonly ContextMenuStrip menu;
        readonly Font numFont = new Font(Look.FontName, 14.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font numFontSmall = new Font(Look.FontName, 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font modeFont = new Font(Look.FontName + " Semibold", 15f, FontStyle.Regular, GraphicsUnit.Pixel);

        readonly GpuSlow slow;
        bool hovered, overClose;
        DateTime lastTick = DateTime.Now;
        int lastAcModeAc, lastAcModeDc;
        DateTime reassertA = DateTime.MaxValue, reassertB = DateTime.MaxValue;

        /// <summary>Renders the widget in a few states over a backdrop, for checking the look. Reads sensors, writes nothing.</summary>
        public static void Snapshot(string path)
        {
            Log.Enabled = false;
            var w = new Widget(false);
            w.gov.Tick(2, OnBattery());
            var frames = new System.Collections.Generic.List<Bitmap>();
            frames.Add(w.detail.Frame(DetailCard.W, DetailCard.H, g => w.detail.DrawFor(g, w.gov, w.s, w.presence)));
            w.hovered = true;
            frames.Add(w.Frame(W, H, w.Draw));
            w.hovered = false;
            w.gov.Pretend(Level.Turbo, 12 * 60);
            frames.Add(w.Frame(W, H, w.Draw));
            frames.Add(w.detail.Frame(DetailCard.W, DetailCard.H, g => w.detail.DrawFor(g, w.gov, w.s, w.presence)));
            w.gov.Pretend(Level.Performance, 17 * 60);
            frames.Add(w.Frame(W, H, w.Draw));
            frames.Add(w.detail.Frame(DetailCard.W, DetailCard.H, g => w.detail.DrawFor(g, w.gov, w.s, w.presence)));
            int pad = w.Px(20), gap = w.Px(10), bw = 0, bh = pad;
            foreach (var f in frames) { bw = Math.Max(bw, f.Width); bh += f.Height + gap; }
            bw += 2 * pad; bh += pad - gap;
            using (var bmp = new Bitmap(bw, bh))
            using (var g = Graphics.FromImage(bmp))
            {
                using (var bg = new LinearGradientBrush(new Rectangle(0, 0, bw, bh), Color.FromArgb(58, 84, 120), Color.FromArgb(140, 104, 118), 60f))
                    g.FillRectangle(bg, 0, 0, bw, bh);
                int y = pad;
                foreach (var f in frames) { g.DrawImage(f, pad, y, f.Width, f.Height); y += f.Height + gap; f.Dispose(); }
                bmp.Save(path, ImageFormat.Png);
            }
        }

        public Widget() : this(true) { }

        Widget(bool live) : base(false)
        {
            s = Settings.Load(live);
            asus.ReadOnly = !live;
            if (live) { slow = new GpuSlow(); slow.Check(); }
            gov = new Governor(s, asus, slow);
            room = new Room(s);
            // Kept examples and the glance log live in teach\ beside bin\ (numbers only); the snapshot copy keeps nothing.
            memory = new Memory(live ? Path.Combine(Settings.TeachFolder, "away-examples.json") : null);
            presence = new Presence(s, room, memory, live ? BeadHttp.For(s) : null)
            { LogFolder = live ? Settings.TeachFolder : null };
            heat = live ? BeadHttp.For(s) : null;
            if (live) Log.Prune();

            bool battery = OnBattery();
            lastAcModeAc = ArmouryCrate.Mode(true);
            lastAcModeDc = ArmouryCrate.Mode(false);
            Level start = ArmouryCrate.ToLevel(battery ? lastAcModeDc : lastAcModeAc) ?? Level.Performance;
            if (start > s.Ceiling) start = s.Ceiling;
            if (battery && start > Level.Performance) start = Level.Performance;
            bool afterCut = live && File.Exists(Settings.RunningFile);
            if (live) try { Directory.CreateDirectory(Settings.Folder); File.WriteAllText(Settings.RunningFile, ""); } catch { }
            gov.Start(start, battery, afterCut);
            gov.Tick(0.01, battery);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int x = s.X, y = s.Y;
            bool onScreen = false;
            foreach (var scr in Screen.AllScreens)
                if (scr.WorkingArea.Contains(new Point(x + Px(W) / 2, y + Px(H) / 2))) onScreen = true;
            if (!onScreen) { x = wa.Right - Px(W) - Px(14); y = wa.Bottom - Px(H) - Px(14); }
            SetBounds(x, y, Px(W), Px(H));
            TopMost = s.TopMost;
            Text = "Thermal Guard";

            menu = BuildMenu();
            if (!live) return;
            if (s.FirstRun) try { Autostart = true; } catch (Exception ex) { Program.Crash(ex); }
            timer.Tick += (o, e) => Step();
            timer.Start();
            presenceTimer.Tick += (o, e) => PresenceTick();
            presenceTimer.Start();
            SystemEvents.PowerModeChanged += OnPowerChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            if (s.DoorPort > 0)
                try { door = new Door((int)s.DoorPort, Door.LoadKey(Settings.Folder), OnDoor); }
                catch (Exception ex) { Log.Event(gov, "phone door not open: " + ex.Message); }
        }

        // The phone (through its PC host) asks or tells something. Runs on the door's thread: the work is done on
        // this window's thread, like a click. Not started within 2 s (the widget is busy): dropped, 503 busy.
        DoorReply OnDoor(string method, string path, string query, string pin)
        {
            if (!IsHandleCreated || IsDisposed) return DoorReply.Error(503, "busy");
            if (path == "/unlock") return method == "POST" ? PhonePin(pin) : DoorReply.Error(405, "POST only");
            return Door.Handoff(a => BeginInvoke(a), () => DoorWork(method, path, query), 2000);
        }

        // The PIN typed on the phone's glass. Checked here on the door's thread (it takes a tenth of a second on purpose),
        // with the same count of wrong tries as the pad on the PC.
        DoorReply PhonePin(string pin)
        {
            if (!LockPin.Valid(pin)) return DoorReply.Error(400, "a PIN of 4 to 8 digits");
            DoorReply first = Door.Handoff(a => BeginInvoke(a), () =>
                presence.Screen == "locked" ? PinReply("windows")
                : !presence.Armed ? PinReply("open")
                : room.Tries.Waiting ? PinReply("wait")
                : room.Tries.Begin() ? new DoorReply(0, null) : PinReply("busy"), 2000);
            if (first.Code != 0) return first;
            bool right = LockPin.Check(pin);
            return Door.Handoff(a => BeginInvoke(a), () =>
            {
                bool opens = right && presence.Armed && presence.Screen != "locked";
                room.PhoneTried(right);
                if (!right) { Note("wrong PIN from the phone (" + room.Tries.Wrong + ")"); return PinReply(room.Tries.Waiting ? "wait" : "wrong"); }
                if (!opens) return PinReply(presence.Armed ? "windows" : "open");
                presence.PhoneWatches(10);
                Note(presence.Unlocked("PIN on the phone"));
                return PinReply("ok");
            }, 4000);
        }

        DoorReply PinReply(string result)
        {
            return new DoorReply(200, Door.Json(new System.Collections.Generic.Dictionary<string, object>
            {
                { "result", result }, { "wait", (int)Math.Ceiling(room.Tries.WaitSeconds) },
            }));
        }

        DoorReply DoorWork(string method, string path, string query)
        {
            if (path == "/glass")    // the blurred backdrop for the phone's glass, only while the PIN is needed
            {
                if (method != "GET") return DoorReply.Error(405, "GET only");
                byte[] jpg = presence.Armed ? room.Backdrop() : null;
                return jpg == null ? DoorReply.Error(404, "no glass")
                    : new DoorReply(200, Door.Json(new System.Collections.Generic.Dictionary<string, object> { { "jpg", Convert.ToBase64String(jpg) } }));
            }
            if (path == "/watching")
            {
                if (method != "POST") return DoorReply.Error(405, "POST only");
                presence.PhoneWatches(10);
                return new DoorReply(200, "{}");
            }
            if (path == "/status")
                return method == "GET" ? new DoorReply(200, StatusJson()) : DoorReply.Error(405, "GET only");
            if (path != "/ceiling" && path != "/mute" && path != "/trueaway") return DoorReply.Error(404, "not found");
            if (method != "POST") return DoorReply.Error(405, "POST only");
            if (path == "/ceiling")
            {
                string to = Door.Param(query, "to");
                Level l;
                if (to == "turbo") l = Level.Turbo;
                else if (to == "performance") l = Level.Performance;
                else if (to == "silent") l = Level.Silent;
                else return DoorReply.Error(400, "to must be turbo, performance or silent");
                if (l != s.Ceiling)
                {
                    SetMax(l);
                    Note("phone: " + (l == Level.Silent ? "Silent only" : "Auto, up to " + Levels.Name(l)));
                }
            }
            else
            {
                string on = Door.Param(query, "on");
                if (on != "1" && on != "0") return DoorReply.Error(400, "on must be 1 or 0");
                if (path == "/mute")
                {
                    // Only the sound: whatever the phone does, the glass and its PIN stay as they are.
                    bool want = on == "1";
                    if (room.Muted != want) { room.SetMuted(want); Note("phone: sound " + (want ? "off" : "on")); }
                }
                else
                {
                    string why = Door.Param(query, "why");
                    if (why == null || why.Length == 0 || why.Length > 20 || !System.Text.RegularExpressions.Regex.IsMatch(why, "^[a-z ]+$")) why = "phone";
                    Note(presence.SetTrueAway(on == "1", why));
                }
            }
            return new DoorReply(200, StatusJson());
        }

        string StatusJson()
        {
            bool muted = false, pin = false;
            try { muted = room.Muted; } catch { }
            try { pin = room.HasPin; } catch { }
            int idle = -1;
            try { idle = (int)Math.Min(room.IdleSeconds, 86400); } catch { }
            return Door.Json(new System.Collections.Generic.Dictionary<string, object>
            {
                { "v", 1 },
                { "mode", Levels.Name(gov.Current) },
                { "ceiling", Levels.Name(s.Ceiling).ToLowerInvariant() },
                { "cpu", gov.Cpu },
                { "gpu", gov.Gpu > 0 ? (int)Math.Round(gov.Gpu) : -1 },
                { "gpuFan", gov.FanGpu },
                { "battery", gov.OnBattery },
                { "screen", presence.Screen },
                { "muted", muted },
                { "away", presence.Away },
                { "trueAway", presence.TrueAway },
                { "armed", presence.Armed },
                { "pin", pin },
                { "pinLength", presence.Armed ? LockPin.Length : 0 },
                { "pinWait", (int)Math.Ceiling(room.Tries.WaitSeconds) },
                { "idleSec", idle },
                { "awaySince", presence.Away ? presence.AwaySince.ToString("HH:mm") : "" },
                { "note", gov.Error.Length > 0 ? gov.Error : DetailCard.NextLine(gov, s) },
            });
        }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            bool? locked = e.Reason == SessionSwitchReason.SessionLock ? true : e.Reason == SessionSwitchReason.SessionUnlock ? false : (bool?)null;
            if (!locked.HasValue || !IsHandleCreated) return;
            BeginInvoke((Action)(() => Note(presence.SetLocked(locked.Value))));   // system events can arrive on another thread
        }

        void Note(string what) { if (what != null) Log.Event(gov, what); }

        // Four times a second: glances start on time, and a touch or your face brings everything back at once.
        // Each tick is an idle-time read and a few comparisons; the camera work runs in its own short processes.
        void PresenceTick()
        {
            try
            {
                DateTime now = DateTime.Now;
                double dt = Math.Max(0, Math.Min(10, (now - lastPresenceTick).TotalSeconds));
                lastPresenceTick = now;
                Seen seen;
                byte[] picture;
                int? glance = room.Collect(out seen, out picture);
                if (glance.HasValue) Note(presence.Answer(glance.Value, seen, picture));
                picture = null;
                int? watched = room.CollectWatch();
                if (watched.HasValue) Note(presence.Watched(watched.Value));
                if (room.CollectUnlock()) Note(presence.Unlocked("PIN"));
                Note(presence.Step(dt));
                if (detail.Visible)
                {
                    string live = presence.Live() + presence.HereLine() + "|" + presence.LockLive();
                    if (live != shownLive) { shownLive = live; detail.Redraw(gov, s, presence, Bounds); }
                }
            }
            catch (Exception e) { Program.Crash(e); }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Render();
        }

        static bool OnBattery() { return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline; }

        // Armoury Crate re-applies its own mode after sleep and power changes. Put ours back a little later.
        void OnPowerChanged(object sender, PowerModeChangedEventArgs e)
        {
            reassertA = DateTime.Now.AddSeconds(5);
            reassertB = DateTime.Now.AddSeconds(20);
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
        int ticks;

        /// <summary>Hands memory the widget is not using back to Windows; what it does use comes back on its own.</summary>
        static void Trim()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        }

        void Step()
        {
            try
            {
                DateTime now = DateTime.Now;
                double dt = Math.Max(0.5, Math.Min(10, (now - lastTick).TotalSeconds));   // sleep must not count as time
                lastTick = now;
                if (s.ReloadIfChanged()) TopMost = s.TopMost;
                // Moved by something else (the Bead's ring, docked on the dial, drags the gauge along): keep the new
                // place once it has stood still for a step, as after its own drag.
                if (Left == seenX && Top == seenY && (Left != s.X || Top != s.Y)) { s.X = Left; s.Y = Top; s.Save(); }
                seenX = Left; seenY = Top;
                bool battery = OnBattery();

                // Fn+F5 or the Armoury Crate app: take its pick as the new max.
                int ac = ArmouryCrate.Mode(!battery);
                int seen = battery ? lastAcModeDc : lastAcModeAc;
                if (ac != seen)
                {
                    if (battery) lastAcModeDc = ac; else lastAcModeAc = ac;
                    Level? picked = ArmouryCrate.ToLevel(ac);
                    if (picked.HasValue && seen != -1) { gov.Adopt(picked.Value); s.Save(); }
                }

                gov.Tick(dt, battery);
                for (string alert = gov.TakeAlert(); alert != null; alert = gov.TakeAlert())
                    if (heat != null) heat.Ask(alert, new[] { "OK" }, 1800);
                if (now >= reassertA) { reassertA = DateTime.MaxValue; gov.Reassert(); }
                if (now >= reassertB) { reassertB = DateTime.MaxValue; gov.Reassert(); }
                Log.Row(gov);
                Render();
                if (ticks % 150 == 149 && !slow.Allowed && slow.Check()) gov.ClearSlow();   // set up meanwhile, or Windows was not ready at the start
                if (++ticks == 15 || ticks % 300 == 0) Trim();   // 30 s after start, then every 10 min
            }
            catch (Exception e) { Program.Crash(e); }
        }

        void Render()
        {
            Present(W, H, Left, Top, Draw);
            if (detail.Visible) detail.Redraw(gov, s, presence, Bounds);
        }

        void Draw(Graphics g)
        {
            Look.Card(g, W, H, hovered);

            // Gauge: 270-degree rings over 40-100 °C.
            const float cx = 31, cy = 31.5f;
            Ring(g, cx, cy, 22, 4.6f, gov.Cpu);
            Ring(g, cx, cy, 15.4f, 3.6f, gov.Gpu);
            string num = gov.Cpu > 0 ? Math.Round(gov.Hottest).ToString("0") + "°" : "--";
            var f = num.Length > 3 ? numFontSmall : numFont;
            using (var b = new SolidBrush(Look.Text))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(num, f, b, new RectangleF(cx - 16 + 2, cy - 11, 32, 22), sf);

            // Mode, and three dots: filled = current, ring = Auto may go there, faint = above the max.
            Color mc = gov.Error.Length > 0 ? Look.Dim : Look.Mode(gov.Current);
            using (var b = new SolidBrush(mc))
                g.DrawString(Levels.Name(gov.Current), modeFont, b, Words, 12);
            Level top = gov.Top;
            for (int i = 0; i < 3; i++)
            {
                var l = (Level)i;
                var dot = new RectangleF(Words + 4 + i * 11 - 3.2f, 41 - 3.2f, 6.4f, 6.4f);
                if (l <= gov.Current)
                    using (var b = new SolidBrush(mc)) g.FillEllipse(b, dot);
                else if (l <= top)
                {
                    using (var p = new Pen(Color.FromArgb(170, mc), 1.2f)) g.DrawEllipse(p, dot);
                    if (l == Level.Turbo && gov.TurboWaitMinutes > 0)   // Turbo budget refilling: the dot fills up
                    {
                        float need = (float)(gov.BudgetSeconds * (1 - s.BudgetResumeShare));
                        float done = need <= 0 ? 1 : 1 - (float)(gov.TurboWaitMinutes * 60 * s.BudgetRecoverySpeed) / need;
                        using (var b = new SolidBrush(Color.FromArgb(150, Look.Mode(Level.Turbo))))
                            g.FillPie(b, dot.X, dot.Y, dot.Width, dot.Height, -90, 360 * Math.Max(0.05f, Math.Min(1, done)));
                    }
                }
                else
                    using (var b = new SolidBrush(Color.FromArgb(34, 255, 255, 255))) g.FillEllipse(b, dot);
            }
            if (gov.Error.Length > 0)
                using (var b = new SolidBrush(Look.Warn)) g.FillEllipse(b, Words + 4 + 3 * 11 - 3.2f, 41 - 3.2f, 6.4f, 6.4f);

            if (hovered)
            {
                using (var b = new SolidBrush(Color.FromArgb(overClose ? 70 : 30, 255, 255, 255))) g.FillEllipse(b, CloseBox);
                using (var p = new Pen(Color.FromArgb(overClose ? 240 : 170, 255, 255, 255), 1.3f))
                {
                    float c = CloseBox.X + CloseBox.Width / 2, m = CloseBox.Y + CloseBox.Height / 2, r = 3.2f;
                    g.DrawLine(p, c - r, m - r, c + r, m + r);
                    g.DrawLine(p, c - r, m + r, c + r, m - r);
                }
            }
        }

        static float Frac(double t) { return (float)Math.Max(0, Math.Min(1, (t - 40) / 60)); }

        static void Ring(Graphics g, float cx, float cy, float r, float width, double temp)
        {
            var box = new RectangleF(cx - r, cy - r, 2 * r, 2 * r);
            using (var track = new Pen(Color.FromArgb(36, 255, 255, 255), width) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(track, box, 135, 270);
            if (temp > 0)
                using (var p = new Pen(Look.Heat(temp), width) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(p, box, 135, Math.Max(1f, 270 * Frac(temp)));
        }

        // ---- mouse ----

        PointF Logical(Point p) { return new PointF(p.X / S, p.Y / S); }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Render();
            detail.Redraw(gov, s, presence, Bounds);
            if (!detail.Visible) detail.Show();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = overClose = false;
            detail.Hide();
            Render();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool over = CloseBox.Contains(Logical(e.Location));
            if (over != overClose) { overClose = over; Render(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                if (hovered && CloseBox.Contains(Logical(e.Location))) { Quit(); return; }
                detail.Hide();
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);     // drag the window (returns when released)
                s.X = Left; s.Y = Top; s.Save();
                Render();
            }
            else if (e.Button == MouseButtons.Right)
            {
                detail.Hide();
                menu.Show(this, e.Location);
            }
        }

        // ---- menu ----

        bool Autostart
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    return k != null && k.GetValue("ThermalGuard") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (value) k.SetValue("ThermalGuard", "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue("ThermalGuard", false);
                }
            }
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip { Renderer = new DarkRenderer(), ShowImageMargin = false, ShowCheckMargin = true };
            var upTurbo = new ToolStripMenuItem("Auto, up to Turbo");
            var upPerf = new ToolStripMenuItem("Auto, up to Performance");
            var silent = new ToolStripMenuItem("Silent only");
            var fan = new ToolStripMenuItem("GPU fan");
            var fanAuto = new ToolStripMenuItem("Automatic");
            var fanOff = new ToolStripMenuItem("Off");
            var fanSet = new ToolStripMenuItem("Set speed…");
            fanAuto.Click += (o, e) => SetFan(-1);
            fanOff.Click += (o, e) => SetFan(0);
            fanSet.Click += (o, e) => ShowFanSlider();
            fan.DropDownItems.Add(fanAuto); fan.DropDownItems.Add(fanOff); fan.DropDownItems.Add(fanSet);
            fan.DropDown.Renderer = m.Renderer;
            ((ToolStripDropDownMenu)fan.DropDown).ShowImageMargin = false;
            ((ToolStripDropDownMenu)fan.DropDown).ShowCheckMargin = true;
            fan.DropDownOpening += (o, e) =>
            {
                fanAuto.Checked = s.GpuFan < 0;
                fanOff.Checked = s.GpuFan == 0;
                fanSet.Checked = s.GpuFan > 0;
                fanSet.Text = s.GpuFan > 0 ? "Set speed… (" + s.GpuFan + " %)" : "Set speed…";
            };
            var slowItem = new ToolStripMenuItem();
            slowItem.Click += (o, e) =>
            {
                if (!slow.Allowed) { Later(150, AllowSlow); return; }
                s.GpuSlowdown = !s.GpuSlowdown; s.Save(); Step();
            };
            var onTop = new ToolStripMenuItem("Always on top");
            var start = new ToolStripMenuItem("Start with Windows");
            var away = new ToolStripMenuItem("Away check (screen, sound, light off)");
            var teach = new ToolStripMenuItem("Teach the away check (asks on the Bead)");
            var forget = new ToolStripMenuItem("Forget what it learned");
            teach.Click += (o, e) => { s.AwayTeach = !s.AwayTeach; s.Save(); Note("teach mode " + (s.AwayTeach ? "on" : "off")); };
            forget.Click += (o, e) => Later(150, () =>
            {
                int n = memory.HereCount + memory.EmptyCount;
                if (MessageBox.Show("Delete " + n + " examples and the glance logs?", "Thermal Guard", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                memory.Forget();
                Note("away check: forgot " + n + " examples and the glance logs");
            });
            var video = new ToolStripMenuItem("When I leave a video playing");
            var videoItems = new[]
            {
                new { Item = new ToolStripMenuItem("Pause it, play again when I'm back"), Mode = VideoAway.Pause },
                new { Item = new ToolStripMenuItem("Keep playing, muted"), Mode = VideoAway.Muted },
                new { Item = new ToolStripMenuItem("Keep playing with sound"), Mode = VideoAway.Sound },
                new { Item = new ToolStripMenuItem("Leave everything on"), Mode = VideoAway.StayOn },
            };
            foreach (var v in videoItems)
            {
                var mode = v.Mode;
                v.Item.Click += (o, e) => { s.AwayVideo = mode; s.Save(); };
                video.DropDownItems.Add(v.Item);
            }
            video.DropDown.Renderer = m.Renderer;
            ((ToolStripDropDownMenu)video.DropDown).ShowImageMargin = false;
            ((ToolStripDropDownMenu)video.DropDown).ShowCheckMargin = true;
            video.DropDownOpening += (o, e) => { foreach (var v in videoItems) v.Item.Checked = s.AwayVideo == v.Mode; };
            // Glass lock: off, or after how long away; the PIN; lock now.
            var glass = new ToolStripMenuItem("Glass lock when I'm back");
            var glassOff = new ToolStripMenuItem("Off");
            glassOff.Click += (o, e) => { s.LockOn = false; s.Save(); };
            glass.DropDownItems.Add(glassOff);
            var delays = new System.Collections.Generic.List<ToolStripMenuItem>();
            foreach (double seconds in new[] { 0.0, 20, 60, 300, 900 })
            {
                double after = seconds;
                var item = new ToolStripMenuItem(after <= 0 ? "Right away" : "After " + Presence.Duration(after) + " away") { Tag = after };
                item.Click += (o, e) => { s.LockOn = true; s.LockAfterSeconds = after; s.Save(); if (!room.HasPin) Later(150, SetPin); };
                delays.Add(item);
                glass.DropDownItems.Add(item);
            }
            var custom = new ToolStripMenuItem { Enabled = false };   // a time set in settings.ini
            glass.DropDownItems.Add(custom);
            glass.DropDownItems.Add(new ToolStripSeparator());
            var setPin = new ToolStripMenuItem("Set PIN…");
            setPin.Click += (o, e) => Later(150, SetPin);
            var lockNow = new ToolStripMenuItem("Lock now");
            lockNow.Click += (o, e) => Later(200, () => Note(presence.LockNow()));
            glass.DropDownItems.Add(setPin);
            glass.DropDownItems.Add(lockNow);
            glass.DropDown.Renderer = m.Renderer;
            ((ToolStripDropDownMenu)glass.DropDown).ShowImageMargin = false;
            ((ToolStripDropDownMenu)glass.DropDown).ShowCheckMargin = true;
            glass.DropDownOpening += (o, e) =>
            {
                bool known = false;
                glassOff.Checked = !s.LockOn;
                foreach (var item in delays)
                {
                    item.Checked = s.LockOn && (double)item.Tag == s.LockAfterSeconds;
                    item.Enabled = s.PresenceOn;
                    known |= (double)item.Tag == s.LockAfterSeconds;
                }
                custom.Visible = !known;
                custom.Checked = s.LockOn;
                custom.Text = "After " + Presence.Duration(s.LockAfterSeconds) + " away (settings)";
                setPin.Text = room.HasPin ? "Change PIN…" : "Set PIN…";
                lockNow.Enabled = room.HasPin;
            };
            upTurbo.Click += (o, e) => SetMax(Level.Turbo);
            upPerf.Click += (o, e) => SetMax(Level.Performance);
            silent.Click += (o, e) => SetMax(Level.Silent);
            onTop.Click += (o, e) => { s.TopMost = !s.TopMost; TopMost = s.TopMost; s.Save(); };
            start.Click += (o, e) => { try { Autostart = !Autostart; } catch (Exception x) { Program.Crash(x); } };
            away.Click += (o, e) => { s.PresenceOn = !s.PresenceOn; s.Save(); Step(); };
            m.Items.Add(upTurbo); m.Items.Add(upPerf); m.Items.Add(silent);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(fan); m.Items.Add(slowItem);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(away); m.Items.Add(teach); m.Items.Add(forget); m.Items.Add(video); m.Items.Add(glass); m.Items.Add(onTop); m.Items.Add(start);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Open log folder", null, (o, e) => { Directory.CreateDirectory(Log.Folder); Process.Start("explorer.exe", "\"" + Log.Folder + "\""); });
            m.Items.Add("Edit rules…", null, (o, e) => Process.Start("notepad.exe", "\"" + Settings.FilePath + "\""));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Close (switches to Silent)", null, (o, e) => Quit());
            m.Opening += (o, e) =>
            {
                upTurbo.Checked = s.Ceiling == Level.Turbo;
                upPerf.Checked = s.Ceiling == Level.Performance;
                silent.Checked = s.Ceiling == Level.Silent;
                onTop.Checked = s.TopMost;
                slowItem.Text = slow.Allowed ? "Slow the GPU when Silent is too hot" : "Allow GPU slowdown… (asks for admin once)";
                slowItem.Checked = slow.Allowed && s.GpuSlowdown;
                start.Checked = Autostart;
                away.Checked = s.PresenceOn;
                teach.Checked = s.AwayTeach;
                teach.Enabled = s.PresenceOn;
                int learned = memory.HereCount + memory.EmptyCount;
                forget.Text = "Forget what it learned (" + learned + " example" + (learned == 1 ? ")" : "s)");
                forget.Enabled = learned > 0;
                video.Enabled = s.PresenceOn;
            };
            return m;
        }

        void SetFan(int percent)
        {
            s.GpuFan = percent;
            s.Save();
            gov.ApplyFan();
            Render();
        }

        bool allowing;

        /// <summary>Windows asks for admin once; then the tasks are there and the first one is tried (full speed, so nothing slows).</summary>
        void AllowSlow()
        {
            if (allowing) return;
            Process p;
            try
            {
                p = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                    "--gpu-slowdown allow " + System.Security.Principal.WindowsIdentity.GetCurrent().User.Value) { Verb = "runas", UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception) { Note("gpu slowdown: admin not given"); return; }
            allowing = true;
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            t.Tick += (o, e) =>
            {
                if (!p.HasExited) return;
                t.Stop(); t.Dispose();
                allowing = false;
                int code = p.ExitCode;
                p.Dispose();
                bool ok = slow.Check() && code == 0;
                Note(ok ? "gpu slowdown allowed" : "gpu slowdown not set up (" + code + ")");
                if (ok) { s.GpuSlowdown = true; s.Save(); gov.ClearSlow(); }
                else MessageBox.Show("The GPU slowdown could not be set up (" + code + ").", "Thermal Guard");
            };
            t.Start();
        }

        FanSlider slider;

        void ShowFanSlider()
        {
            if (slider == null || slider.IsDisposed) slider = new FanSlider(() => s.GpuFan, SetFan, () => asus.FanRpm(1));
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            slider.Location = new Point(Math.Max(wa.Left, Math.Min(Left, wa.Right - slider.Width)),
                Math.Max(wa.Top, Math.Min(Top - slider.Height - Px(8), wa.Bottom - slider.Height)));
            slider.Show();
            slider.Activate();
        }

        void SetPin() { room.SetupPin(line => Note(line)); }

        /// <summary>Runs a moment later, once the menu is gone from the screen (the glass copies the screen).</summary>
        static void Later(int ms, Action a)
        {
            var t = new System.Windows.Forms.Timer { Interval = ms };
            t.Tick += (o, e) => { t.Stop(); t.Dispose(); try { a(); } catch (Exception x) { Program.Crash(x); } };
            t.Start();
        }

        void SetMax(Level l)
        {
            s.Ceiling = l;
            s.Save();
            Step();
        }

        void Quit() { Close(); }

        // Closed by you (x, menu, Alt+F4): nothing guards the heat any more, so leave the laptop in Silent.
        // Closed by Windows shutting down: Armoury Crate sets its own mode at the next start anyway.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            timer.Stop();
            presenceTimer.Stop();
            Note(presence.Release());
            gov.ReleaseFan("closing");      // nothing watches the heat any more
            if (slow != null && gov.Slow > 0) slow.Release();
            if (e.CloseReason == CloseReason.UserClosing && asus.SetLevel(Level.Silent)) Log.Event(gov, "closed, Silent");
            try { File.Delete(Settings.RunningFile); } catch { }
            s.Save();
            detail.Close();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SystemEvents.PowerModeChanged -= OnPowerChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            asus.Dispose();
            if (door != null) door.Dispose();
            base.OnFormClosed(e);
        }
    }

    /// <summary>The hover card with the numbers behind the widget.</summary>
    sealed class DetailCard : LayeredForm
    {
        public const float W = 262, H = 194;
        readonly Font label = new Font(Look.FontName, 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        readonly Font value = new Font(Look.FontName, 16f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font small = new Font(Look.FontName, 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);

        public DetailCard() : base(true) { TopMost = true; }

        /// <summary>What the governor does next, in a few words (the hover card and the phone show it).</summary>
        public static string NextLine(Governor g, Settings s)
        {
            if (g.Slow > 0) return g.SlowConfirmed ? "GPU slowed to " + GpuSlow.Name(g.Slow) + " until it cools" : "Slowing the GPU to " + GpuSlow.Name(g.Slow) + "…";
            if (g.FanStill) return g.Current == Level.Silent ? "GPU fan still: holding Silent"
                : "GPU fan still: no Turbo, Silent at GPU " + s.StillStepDownGpu.ToString("0") + "°";
            if (g.Current < g.Top && g.Top == Level.Turbo && g.Current == Level.Performance && g.TurboWaitMinutes > 0)
                return "Turbo again in about " + Math.Max(1, Math.Ceiling(g.TurboWaitMinutes)) + " min";
            if (g.Current < g.Top) return "Steps up after " + (s.CalmSeconds / 60).ToString("0.#") + " cool min";
            if (g.Current == Level.Turbo)
                return "Leaves Turbo at GPU " + s.StepDownGpu.ToString("0") + "° or after " + s.BudgetMinutes.ToString("0") + " hot min";
            if (g.Current == Level.Performance) return "Steps down at GPU " + s.StepDownGpu.ToString("0") + "°";
            return "Holding Silent";
        }

        public void Redraw(Governor g, Settings s, Presence p, Rectangle anchor)
        {
            Rectangle wa = Screen.FromRectangle(anchor).WorkingArea;
            int w = Px(W), h = Px(H), gap = Px(8);
            int x = Math.Max(wa.Left, Math.Min(anchor.Left, wa.Right - w));
            int y = anchor.Top - h - gap >= wa.Top ? anchor.Top - h - gap : anchor.Bottom + gap;
            Present(W, H, x, y, gr => DrawFor(gr, g, s, p));
        }

        public void DrawFor(Graphics gr, Governor g, Settings s, Presence p)
        {
            Look.Card(gr, W, H, false);
            using (var dim = new SolidBrush(Look.Dim))
            using (var text = new SolidBrush(Look.Text))
            {
                // Temperatures
                gr.DrawString("CPU", label, dim, 14, 16);
                using (var b = new SolidBrush(g.Cpu > 0 ? Look.Heat(g.Cpu) : Look.Dim))
                    gr.DrawString(g.Cpu > 0 ? g.Cpu + "°" : "--", value, b, 42, 11);
                gr.DrawString("GPU", label, dim, 112, 16);
                if (g.Gpu > 0)
                    using (var b = new SolidBrush(Look.Heat(g.Gpu))) gr.DrawString(g.Gpu.ToString("0") + "°", value, b, 141, 11);
                else
                    gr.DrawString("asleep", label, dim, 142, 16);

                // Fans; a stopped fan while things are warm shows red.
                float x = 14, y = 42;
                gr.DrawString("Fans", label, dim, x, y);
                x = 52;
                x = Part(gr, "cpu " + Rpm(g.FanCpu), Stopped(g.FanCpu, g) ? Look.Warn : Look.Text, x, y);
                x = Part(gr, " · ", Look.Dim, x, y);
                x = Part(gr, "gpu " + (g.FanHeld == 0 && g.FanGpu == 0 ? "off" : Rpm(g.FanGpu)), g.FanHeld != 0 && Stopped(g.FanGpu, g) ? Look.Warn : Look.Text, x, y);
                x = Part(gr, " · ", Look.Dim, x, y);
                Part(gr, "mid " + Rpm(g.FanMid), Stopped(g.FanMid, g) ? Look.Warn : Look.Text, x, y);

                // Policy
                string policy = s.Ceiling == Level.Silent ? "Silent only" : "Auto, up to " + Levels.Name(s.Ceiling);
                if (g.OnBattery && s.Ceiling == Level.Turbo) policy += " (Performance on battery)";
                gr.DrawString(policy, small, text, 14, 62);

                // Turbo budget
                gr.DrawString("Turbo budget", label, dim, 14, 82);
                double frac = g.BudgetSeconds <= 0 ? 0 : g.BudgetUsed / g.BudgetSeconds;
                var track = new RectangleF(98, 88, 74, 5);
                using (var path = Look.Round(track, 2.5f))
                using (var b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) gr.FillPath(b, path);
                if (frac > 0.005)
                    using (var path = Look.Round(new RectangleF(track.X, track.Y, Math.Max(5, track.Width * (float)frac), track.Height), 2.5f))
                    using (var b = new SolidBrush(Look.Heat(75 + 25 * frac))) gr.FillPath(b, path);
                using (var sf = new StringFormat { Alignment = StringAlignment.Far })
                    gr.DrawString((g.BudgetUsed / 60).ToString("0") + " of " + s.BudgetMinutes.ToString("0") + " min", small, text, new RectangleF(170, 82, W - 182, 16), sf);

                // What happens next, or what is wrong
                string next; Brush nb = text;
                if (g.Error.Length > 0) { next = g.Error; nb = new SolidBrush(Look.Warn); }
                else next = NextLine(g, s);
                gr.DrawString(next, small, nb, 14, 102);
                if (nb != text) nb.Dispose();

                // Away check, then the last switch
                using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    gr.DrawString("Away", label, dim, 14, 120);
                    gr.DrawString(p.Live(), small, text, new RectangleF(52, 120, W - 62, 16), sf);
                    gr.DrawString("Here", label, dim, 14, 138);
                    gr.DrawString(p.HereLine(), small, text, new RectangleF(52, 138, W - 62, 16), sf);
                    gr.DrawString("Lock", label, dim, 14, 156);
                    gr.DrawString(p.LockLive(), small, text, new RectangleF(52, 156, W - 62, 16), sf);
                    string last = g.LastSwitchTime.ToString("HH:mm") + "  " + g.LastSwitch;
                    gr.DrawString(last, small, dim, new RectangleF(14, 174, W - 24, 16), sf);
                }
            }
        }

        static bool Stopped(int rpm, Governor g) { return rpm == 0 && (g.Cpu >= 70 || g.Gpu >= 60); }
        static string Rpm(int rpm) { return rpm < 0 ? "?" : rpm.ToString(); }

        float Part(Graphics gr, string t, Color c, float x, float y)
        {
            using (var b = new SolidBrush(c)) gr.DrawString(t, small, b, x, y);
            using (var sf = StringFormat.GenericTypographic)
                return x + gr.MeasureString(t, small, 1000, sf).Width + (t.EndsWith(" ") ? 3f : 0f);
        }
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        static readonly Color Bg = Color.FromArgb(32, 34, 41), Hover = Color.FromArgb(54, 58, 70), Line = Color.FromArgb(62, 66, 78);
        public override Color ToolStripDropDownBackground { get { return Bg; } }
        public override Color ImageMarginGradientBegin { get { return Bg; } }
        public override Color ImageMarginGradientMiddle { get { return Bg; } }
        public override Color ImageMarginGradientEnd { get { return Bg; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuBorder { get { return Line; } }
        public override Color SeparatorDark { get { return Line; } }
        public override Color SeparatorLight { get { return Bg; } }
        public override Color CheckBackground { get { return Bg; } }
        public override Color CheckSelectedBackground { get { return Hover; } }
        public override Color CheckPressedBackground { get { return Hover; } }
    }

    sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Look.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, k = r.Height / 16f;
            using (var p = new Pen(Color.FromArgb(124, 200, 255), 1.8f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(cx - 4.5f * k, cy), new PointF(cx - 1.5f * k, cy + 3f * k), new PointF(cx + 4.5f * k, cy - 3.5f * k) });
        }
    }
}
