using System;
using System.Drawing;
using System.Windows.Forms;

namespace ThermalGuard
{
    /// <summary>A slider for the GPU fan speed, with the real rpm beside it. The speed stays when the window closes.</summary>
    sealed class FanSlider : Form
    {
        readonly Func<int> get;
        readonly Action<int> set;
        readonly Func<int> rpm;
        readonly TrackBar bar;
        readonly Label speed, real;
        readonly Timer apply = new Timer { Interval = 200 };    // while dragging: send the speed once the hand rests
        readonly Timer read = new Timer { Interval = 1000 };
        bool filling;

        public FanSlider(Func<int> get, Action<int> set, Func<int> rpm)
        {
            this.get = get; this.set = set; this.rpm = rpm;
            float k;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
            Func<int, int> px = v => (int)Math.Round(v * k);

            Text = "GPU fan speed";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(28, 30, 37);
            ForeColor = Look.Text;
            Font = new Font(Look.FontName, 13 * k, GraphicsUnit.Pixel);
            ClientSize = new Size(px(340), px(128));

            speed = new Label { Bounds = new Rectangle(px(14), px(10), px(150), px(26)), Font = new Font(Look.FontName + " Semibold", 17 * k, GraphicsUnit.Pixel) };
            real = new Label { Bounds = new Rectangle(px(166), px(10), px(160), px(26)), ForeColor = Look.Dim, TextAlign = ContentAlignment.MiddleRight };
            bar = new TrackBar { AutoSize = false, Bounds = new Rectangle(px(6), px(40), px(328), px(40)), Minimum = 0, Maximum = 100, TickFrequency = 10, SmallChange = 1, LargeChange = 5 };
            var off = Choice("Off", new Rectangle(px(14), px(88), px(90), px(28)));
            var auto = Choice("Automatic", new Rectangle(px(112), px(88), px(110), px(28)));
            off.Click += (o, e) => { apply.Stop(); set(0); Fill(); };
            auto.Click += (o, e) => { apply.Stop(); set(-1); Fill(); };
            bar.ValueChanged += (o, e) =>
            {
                if (filling) return;
                speed.Text = Say(bar.Value);
                apply.Stop(); apply.Start();
            };
            apply.Tick += (o, e) => { apply.Stop(); set(bar.Value); };
            read.Tick += (o, e) => ShowRpm();
            Controls.AddRange(new Control[] { speed, real, bar, off, auto });
            Fill();
            ShowRpm();
            read.Start();
        }

        static string Say(int percent) { return percent < 0 ? "Automatic" : percent == 0 ? "Off" : percent + " %"; }

        Button Choice(string text, Rectangle at)
        {
            var b = new Button { Text = text, Bounds = at, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(48, 52, 62) };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        void Fill()
        {
            filling = true;
            int now = get();
            bar.Value = Math.Max(0, now);
            speed.Text = Say(now);
            filling = false;
        }

        void ShowRpm()
        {
            int r = rpm();
            real.Text = r < 0 ? "no reading" : r + " rpm now";
            if (!apply.Enabled && !bar.Capture && get() != bar.Value) Fill();     // changed in the menu or the settings file
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (apply.Enabled) { apply.Stop(); set(bar.Value); }
            read.Dispose(); apply.Dispose();
            base.OnFormClosed(e);
        }
    }
}
