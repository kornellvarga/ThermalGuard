using System;

namespace ThermalGuard
{
    /// <summary>What away detection needs from the laptop. Room is the real one; the self-test fakes it.</summary>
    interface IRoom
    {
        double IdleSeconds { get; }      // since the last key, mouse or touch input
        bool CameraInUse { get; }        // another app (a call) has the webcam
        bool Looking { get; }            // a glance is running
        void StartLook();                // one glance in the background; the answer comes back through Presence.Answer
        bool Watching { get; }           // the camera is watching for your return
        void StartWatch();               // until a face appears (answer through Presence.Watched) or time runs out
        void StopWatch();
        void ScreenOff();                // the screen goes black (the laptop stays fully awake)
        void ScreenOn();
        bool Muted { get; }
        void SetMuted(bool muted);
        int Backlight { get; }           // keyboard backlight 0-3 as the ASUS service last set it; -1 unknown
        void SetBacklight(int level);
        bool VideoPlaying { get; }       // an app (a browser playing YouTube, a player) is keeping the screen on
        void PauseMedia();               // pauses what is playing, remembering it
        void ResumeMedia();              // plays again what PauseMedia paused
    }

    /// <summary>
    /// Away detection. Nothing happens while you type or move the mouse. After AwayIdleSeconds without input
    /// it glances through the webcam every AwayLookSeconds; AwayMisses glances in a row without a face = away:
    /// sound muted, keyboard light off, screen black. Then the camera watches for your return for up to
    /// AwayWatchMinutes. Your face, any input or unlocking = back, and only what it turned off is turned back
    /// on. A call that has the camera pauses it. A video playing when you leave is handled as AwayVideo says:
    /// paused and resumed, kept playing muted, kept playing with sound, or everything left on.
    /// </summary>
    sealed class Presence
    {
        const double Never = 1e9;
        readonly Settings s;
        readonly IRoom room;

        public bool Away { get; private set; }
        public DateTime AwaySince { get; private set; }
        int misses;
        string paused, lastSeen;            // why the last due glance was skipped; what the last glance found
        DateTime lastStep = DateTime.Now;
        double sinceLook = Never, lastIdle;
        bool locked, weMuted, weBlacked, wePaused;
        int lightLevel = -1;   // keyboard level to put back, or -1

        public Presence(Settings s, IRoom room) { this.s = s; this.room = room; }

        /// <summary>Every widget tick. Returns a line for the log when something changed, else null.</summary>
        public string Step(double dt)
        {
            double idle = room.IdleSeconds;
            bool input = idle + 0.5 < lastIdle;   // idle time went down: someone touched the laptop
            lastIdle = idle;
            lastStep = DateTime.Now;

            if (!s.PresenceOn) return Away ? Back("away check turned off") : null;
            if (locked) return null;
            if (Away) return input ? Back("input") : null;
            if (idle < s.AwayIdleSeconds) { misses = 0; sinceLook = Never; paused = lastSeen = null; return null; }

            sinceLook += dt;
            if (sinceLook >= s.AwayLookSeconds && !room.Looking)
            {
                sinceLook = 0;
                // Checked only when a glance is due: a call has the camera.
                if (room.CameraInUse) { misses = 0; paused = "camera in use"; }
                else if (s.AwayVideo == VideoAway.StayOn && room.VideoPlaying) { misses = 0; paused = "video playing"; }
                else { paused = null; room.StartLook(); }
            }
            return null;
        }

        /// <summary>What the away check is doing right now, for the hover card (counts down to the next glance).</summary>
        public string Live()
        {
            if (!s.PresenceOn) return "off";
            if (locked) return "locked: sound and light off";
            if (Away) return "away since " + AwaySince.ToString("HH:mm") + (wePaused ? ", video paused" : "") +
                             (room.Watching ? ", watching for you" : "");
            double idle = room.IdleSeconds;
            if (idle < s.AwayIdleSeconds) return "first glance in " + Secs(s.AwayIdleSeconds - idle);
            if (room.Looking) return "glancing now";
            string next = "next glance in " + Secs(s.AwayLookSeconds - sinceLook - (DateTime.Now - lastStep).TotalSeconds);
            if (paused != null) return next + " · paused, " + paused;
            if (misses > 0) return next + " · no face " + misses + " of " + s.AwayMisses.ToString("0");
            return lastSeen != null ? next + " · " + lastSeen : next;
        }

        static string Secs(double seconds) { return Math.Max(0, Math.Ceiling(seconds)).ToString("0") + " s"; }

        /// <summary>A glance finished (Glance exit codes). Returns a line for the log when something changed.</summary>
        public string Answer(int code)
        {
            if (!s.PresenceOn || locked || Away) return null;
            if (room.IdleSeconds < s.AwayIdleSeconds) { misses = 0; return null; }   // came back during the glance
            lastSeen = code == Glance.Face ? "saw you" : code == Glance.Dark ? "too dark" : code == Glance.Busy ? "camera busy"
                     : code == Glance.Failed ? "glance failed" : "nobody";
            if (code == Glance.Face) { misses = 0; return null; }
            // A dark room may hide a face: there it takes AwayDarkIdleSeconds without input as well.
            bool miss = code == Glance.NoFace || (code == Glance.Dark && room.IdleSeconds >= s.AwayDarkIdleSeconds);
            if (!miss) return code == Glance.Failed ? "away check: glance failed" : null;
            if (++misses < s.AwayMisses) return null;
            return Leave(code == Glance.Dark ? "dark and idle" : "no face " + misses + "x", true);
        }

        /// <summary>The return watch ended: 1 = your face (back at once), anything else = it stopped looking.</summary>
        public string Watched(int code)
        {
            if (!Away || locked || code != Glance.Face) return null;
            string e = Back("seen");
            sinceLook = 0;   // still no input: the next glance comes one interval later, not at once
            return e;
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
            wePaused = false;
            lightLevel = -1;
            bool video = false;
            try { video = room.VideoPlaying; } catch { }
            if (video && s.AwayVideo == VideoAway.Pause) try { room.PauseMedia(); wePaused = true; } catch { }
            bool keepSound = video && s.AwayVideo == VideoAway.Sound;
            if (!keepSound) try { if (!room.Muted) { room.SetMuted(true); weMuted = true; } } catch { }
            try { int l = room.Backlight; if (l > 0) { room.SetBacklight(0); lightLevel = l; } } catch { }
            weBlacked = false;
            if (turnScreenOff) try { room.ScreenOff(); weBlacked = true; } catch { }
            if (turnScreenOff) try { room.StartWatch(); } catch { }
            lastIdle = room.IdleSeconds;
            var off = new System.Collections.Generic.List<string>();
            if (turnScreenOff) off.Add("screen");
            if (weMuted) off.Add("sound");
            if (lightLevel > 0) off.Add("keyboard light");
            return "away (" + why + "): " + (off.Count > 0 ? string.Join(", ", off) + " off" : "nothing off") +
                   (wePaused ? ", video paused" : keepSound ? ", video keeps playing with sound" : video ? ", video keeps playing" : "");
        }

        string Back(string why)
        {
            Away = false;
            misses = 0;
            sinceLook = Never;
            try { room.StopWatch(); } catch { }
            if (weMuted) try { if (room.Muted) room.SetMuted(false); } catch { }
            if (lightLevel > 0) try { room.SetBacklight(lightLevel); } catch { }
            if (weBlacked) try { room.ScreenOn(); } catch { }
            if (wePaused) try { room.ResumeMedia(); } catch { }
            var on = new System.Collections.Generic.List<string>();
            if (weBlacked) on.Add("screen");
            if (weMuted) on.Add("sound");
            if (lightLevel > 0) on.Add("keyboard light");
            string restored = string.Join(", ", on) + (on.Count > 0 ? " on" : "") + (wePaused ? (on.Count > 0 ? ", " : "") + "video playing again" : "");
            wePaused = false;
            weBlacked = false;
            weMuted = false;
            lightLevel = -1;
            lastIdle = room.IdleSeconds;
            return "back (" + why + ")" + (restored.Length > 0 ? ": " + restored : "");
        }

    }
}
