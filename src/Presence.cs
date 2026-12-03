using System;

namespace ThermalGuard
{
    /// <summary>What away detection needs from the laptop. Room is the real one; the self-test fakes it.</summary>
    interface IRoom
    {
        double IdleSeconds { get; }      // since the last key, mouse or touch input
        bool DisplayWanted { get; }      // a video or presentation is keeping the screen on
        bool CameraInUse { get; }        // another app (a call) has the webcam
        bool Looking { get; }            // a glance is running
        void StartLook();                // one glance in the background; the answer comes back through Presence.Answer
        void ScreenOff();                // the screen goes black (the laptop stays fully awake)
        void ScreenOn();
        bool Muted { get; }
        void SetMuted(bool muted);
        int Backlight { get; }           // keyboard backlight 0-3 as the ASUS service last set it; -1 unknown
        void SetBacklight(int level);
    }

    /// <summary>
    /// Away detection. Nothing happens while you type or move the mouse. After AwayIdleSeconds without input
    /// it glances through the webcam every AwayLookSeconds; AwayMisses glances in a row without a face = away:
    /// sound muted, keyboard light off, screen off. Any input or unlocking = back, and only what it turned off
    /// is turned back on. A video that keeps the screen on, or a call that has the camera, pauses it.
    /// </summary>
    sealed class Presence
    {
        const double Never = 1e9;
        readonly Settings s;
        readonly IRoom room;

        public bool Away { get; private set; }
        public DateTime AwaySince { get; private set; }
        public string Status = "";
        int misses;
        double sinceLook = Never, lastIdle;
        bool locked, weMuted, weBlacked;
        int lightLevel = -1;   // keyboard level to put back, or -1

        public Presence(Settings s, IRoom room) { this.s = s; this.room = room; }

        /// <summary>Every widget tick. Returns a line for the log when something changed, else null.</summary>
        public string Step(double dt)
        {
            double idle = room.IdleSeconds;
            bool input = idle + 0.5 < lastIdle;   // idle time went down: someone touched the laptop
            lastIdle = idle;

            if (!s.PresenceOn)
            {
                Status = "off";
                return Away ? Back("away check turned off") : null;
            }
            if (locked) { Status = "locked: sound and light off"; return null; }
            if (Away)
            {
                Status = "away since " + AwaySince.ToString("HH:mm") + ": all off";
                return input ? Back("input") : null;
            }
            if (idle < s.AwayIdleSeconds) { misses = 0; sinceLook = Never; Status = "on, you're here"; return null; }
            if (room.DisplayWanted) { misses = 0; Status = "paused: video on screen"; return null; }
            if (room.CameraInUse) { misses = 0; Status = "paused: camera in use"; return null; }

            sinceLook += dt;
            if (sinceLook >= s.AwayLookSeconds && !room.Looking) { sinceLook = 0; room.StartLook(); }
            Status = misses == 0 ? "idle " + Clock(idle) + ", glancing every " + s.AwayLookSeconds.ToString("0") + " s"
                                 : "idle " + Clock(idle) + ", no face " + misses + " of " + s.AwayMisses.ToString("0");
            return null;
        }

        /// <summary>A glance finished (Glance exit codes). Returns a line for the log when something changed.</summary>
        public string Answer(int code)
        {
            if (!s.PresenceOn || locked || Away) return null;
            if (room.IdleSeconds < s.AwayIdleSeconds) { misses = 0; return null; }   // came back during the glance
            if (code == Glance.Face) { misses = 0; return null; }
            // A dark room may hide a face: there it takes AwayDarkIdleSeconds without input as well.
            bool miss = code == Glance.NoFace || (code == Glance.Dark && room.IdleSeconds >= s.AwayDarkIdleSeconds);
            if (!miss) return code == Glance.Failed ? "away check: glance failed" : null;
            if (++misses < s.AwayMisses) return null;
            return Leave(code == Glance.Dark ? "dark and idle" : "no face " + misses + "x", true);
        }

        /// <summary>Windows locked or unlocked. Locked counts as away; Windows turns the screen off itself.</summary>
        public string SetLocked(bool on)
        {
            locked = on;
            if (!s.PresenceOn) return null;
            if (on && !Away) return Leave("locked", false);
            if (!on && Away) return Back("unlocked");
            return null;
        }

        /// <summary>The widget is closing: put back whatever is still off.</summary>
        public string Release() { return Away ? Back("widget closed") : null; }

        string Leave(string why, bool turnScreenOff)
        {
            Away = true;
            AwaySince = DateTime.Now;
            misses = 0;
            weMuted = false;
            lightLevel = -1;
            try { if (!room.Muted) { room.SetMuted(true); weMuted = true; } } catch { }
            try { int l = room.Backlight; if (l > 0) { room.SetBacklight(0); lightLevel = l; } } catch { }
            weBlacked = false;
            if (turnScreenOff) try { room.ScreenOff(); weBlacked = true; } catch { }
            lastIdle = room.IdleSeconds;
            return "away (" + why + "): " + (turnScreenOff ? "screen, " : "") + (weMuted ? "sound, " : "") +
                   (lightLevel > 0 ? "keyboard light " : "") + "off";
        }

        string Back(string why)
        {
            Away = false;
            misses = 0;
            sinceLook = Never;
            if (weMuted) try { if (room.Muted) room.SetMuted(false); } catch { }
            if (lightLevel > 0) try { room.SetBacklight(lightLevel); } catch { }
            if (weBlacked) try { room.ScreenOn(); } catch { }
            weBlacked = false;
            string restored = (weMuted ? "sound" : "") + (lightLevel > 0 ? (weMuted ? ", " : "") + "keyboard light" : "");
            weMuted = false;
            lightLevel = -1;
            lastIdle = room.IdleSeconds;
            return "back (" + why + ")" + (restored.Length > 0 ? ": " + restored + " on" : "");
        }

        static string Clock(double seconds)
        {
            int t = (int)seconds;
            return t / 60 + ":" + (t % 60).ToString("00");
        }
    }
}
