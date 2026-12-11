using System;
using System.Globalization;
using System.IO;

namespace ThermalGuard
{
    /// <summary>What away detection needs from the laptop. Room is the real one; the self-test fakes it.</summary>
    interface IRoom
    {
        double IdleSeconds { get; }      // since the last key, mouse or touch input
        bool CameraInUse { get; }        // another app (a call) has the webcam
        bool Looking { get; }            // a glance is running
        void StartLook(bool picture);    // one glance in the background (picture: also bring the judged frame); the answer comes back through Presence.Answer
        bool Watching { get; }           // the camera is watching for your return
        void StartWatch();               // until a face appears (answer through Presence.Watched) or time runs out
        void StopWatch();
        void ScreenOff();                // the screen goes black (the laptop stays fully awake); the glass goes dark
        void ScreenOn();                 // black and glass gone, your desktop back
        bool Muted { get; }
        void SetMuted(bool muted);
        int Backlight { get; }           // keyboard backlight 0-3 as the ASUS service last set it; -1 unknown
        void SetBacklight(int level);
        bool VideoPlaying { get; }       // an app (a browser playing YouTube, a player) is keeping the screen on
        void PauseMedia();               // pauses what is playing, remembering it
        void ResumeMedia();              // plays again what PauseMedia paused
        bool HasPin { get; }             // a glass lock PIN is set
        void ArmLock();                  // from now on keys never reach your apps: only the PIN brings the desktop back
        void ShowLock();                 // the glass with the PIN pad over every screen
        void KeepAwake(bool on);         // true away: Windows must not sleep while nobody touches the PC
    }

    /// <summary>
    /// Away detection. Nothing happens while you type or move the mouse. After AwayIdleSeconds without input
    /// it glances through the webcam every AwayLookSeconds; AwayMisses glances in a row without a face = away:
    /// sound muted, keyboard light off, screen black. Then the camera watches for your return for up to
    /// AwayWatchMinutes. Your face, any input or unlocking = back, and only what it turned off is turned back
    /// on. A call that has the camera pauses it. A video playing when you leave is handled as AwayVideo says:
    /// paused and resumed, kept playing muted, kept playing with sound, or everything left on.
    /// Glass lock: away for LockAfterSeconds (and a PIN set), your return brings up the glass with the PIN pad
    /// instead: the PIN is the gate to the usual return. Sound stays off and a paused video stays paused until the
    /// PIN; then everything comes back and the video plays on. LockAfterSeconds 0 = the lock arms the moment you
    /// are away. Untouched for a minute, the glass goes dark again and the camera watches again.
    /// True away (from the phone): the same as leaving, plus the glass lock armed (with a PIN), no glances and no
    /// camera watch, and the PC kept awake and working. Any return ends it; the phone can switch it off, which
    /// brings the camera checks back but never the desktop: the PIN gate stays.
    /// The phone's remote view open on the unlocked PC counts as being there: no glances until it closes.
    /// A glance without a face goes to the judges (Memory): a person in the chair or a kept "here" example keeps you
    /// here for a while; a kept "empty" one means away. Lessons: back within QuickReturnSeconds of a switch-off made
    /// by a glance = it was wrong, that glance is kept as "here"; away LongAwayMinutes = it was right, kept as "empty".
    /// Teach mode (AwayTeach): before the screen goes off, the bead asks "Was I right?" and the screen stays on while
    /// it waits. "No, I'm here" keeps the glance as "here"; "Yes" switches off (kept as "empty" when nobody touched the
    /// PC, so the answer came from the phone); a touch with no answer withdraws it; no answer at all switches off as
    /// before. No question during his nap or when the bead does not answer.
    /// </summary>
    sealed class Presence
    {
        const double Never = 1e9;
        public const double GlassDarkSeconds = 60;
        readonly Settings s;
        readonly IRoom room;
        readonly Memory memory;
        readonly IBead bead;

        public const string TeachQuestion = "I wanted to switch off the screen. Was I right?";
        public const string TeachNo = "No, I'm here", TeachYes = "Yes, switch off";
        const double AnswerAfterTouchSeconds = 5;   // a touch, then this long without an answer: he is here, withdraw
        bool asking, beadDownSaid;
        Seen askSeen;         // the glance the question is about (his answer always teaches)
        Seen askLesson;       // the same glance for the lessons without an answer; null after a cap
        string askWhy;
        double askFor, touchedAt;
        /// <summary>The bead is asking whether to switch the screen off; the screen stays on meanwhile.</summary>
        public bool Asking { get { return asking; } }

        /// <summary>Where each glance's numbers go (glances-yyyy-MM-dd.csv); null = nowhere (the self-test).</summary>
        public string LogFolder;
        /// <summary>What the judges made of the last glance without a face; null after a face.</summary>
        public Verdict LastVerdict { get; private set; }
        int lastCode = -1;    // the last glance's answer (Glance codes), -1 before the first
        Seen awaySeen;        // the glance that switched the screen off: the lesson when we learn whether it was right
        double sinceFace;     // since the camera last saw your face (or you came back)

        public bool Away { get; private set; }
        public bool Glass { get; private set; }   // the glass and its PIN pad are on screen
        public bool TrueAway { get; private set; }   // the phone said you are away: no camera, PC kept awake
        public bool Armed { get { return pinNeeded; } }   // only the PIN (or Windows' own unlock) opens the desktop
        /// <summary>What the screens show: "on", "black", "glass" or "locked" (Windows' lock screen).</summary>
        public string Screen { get { return locked ? "locked" : Glass ? "glass" : Away && weBlacked ? "black" : "on"; } }
        public DateTime AwaySince { get; private set; }
        int misses;
        string paused, lastSeen;            // why the last due glance was skipped; what the last glance found
        DateTime lastStep = DateTime.Now;
        double sinceLook = Never, lastIdle, awayFor, glassFor, phoneFor;
        bool locked, weMuted, weBlacked, wePaused, pinNeeded;
        int lightLevel = -1;   // keyboard level to put back, or -1

        public Presence(Settings s, IRoom room, Memory memory = null, IBead bead = null)
        {
            this.s = s;
            this.room = room;
            this.memory = memory ?? new Memory(null);
            this.bead = bead;
        }

        bool LockDue
        {
            get
            {
                if (!Away || !weBlacked || !s.LockOn) return false;
                if (awayFor < s.LockAfterSeconds) return false;
                try { return room.HasPin; } catch { return false; }
            }
        }

        /// <summary>Every widget tick. Returns a line for the log when something changed, else null.</summary>
        public string Step(double dt)
        {
            double idle = room.IdleSeconds;
            bool input = idle + 0.5 < lastIdle;   // idle time went down: someone touched the laptop
            lastIdle = idle;
            lastStep = DateTime.Now;
            if (Away) awayFor += dt;
            sinceFace += dt;
            phoneFor = Math.Max(0, phoneFor - dt);
            string lesson = LongAwayLesson();
            string e = StepOn(idle, input, dt);
            return lesson == null ? e : e == null ? lesson : e + "; " + lesson;
        }

        /// <summary>Away LongAwayMinutes after a glance switched the screen off (and not back at the glass): it was right.</summary>
        string LongAwayLesson()
        {
            if (!Away || awaySeen == null || Glass || awayFor < s.LongAwayMinutes * 60) return null;
            string kept = memory.LearnEmpty(awaySeen, "away " + Duration(Math.Round(awayFor / 60) * 60));
            awaySeen = null;
            return kept == null ? null : "lesson: " + kept;
        }

        string StepOn(double idle, bool input, double dt)
        {
            if (locked) return null;
            if (Glass)
            {
                glassFor += dt;
                return Math.Min(idle, glassFor) >= GlassDarkSeconds ? Dark() : null;
            }
            if (pinNeeded) return input ? ShowGlass("input") : null;   // armed: only the PIN brings the desktop back
            if (!s.PresenceOn && !TrueAway) { StopAsking(); return Away ? Back("away check turned off") : null; }
            if (asking) return StepAsking(input, dt);
            if (Away)
            {
                string armed = null;
                if (LockDue)
                {
                    pinNeeded = true;
                    try { room.ArmLock(); } catch { }
                    armed = "glass lock armed (" + (s.LockAfterSeconds <= 0 ? "right away" : "away " + Duration(s.LockAfterSeconds)) + ")";
                }
                return input ? Return("input") : armed;
            }
            if (TrueAway) return null;   // never a glance in true away
            if (idle < s.AwayIdleSeconds) { misses = 0; sinceLook = Never; paused = lastSeen = null; return null; }
            if (s.AwayTeach && bead != null) { bool nap = bead.NapOn; }   // keeps the nap state fresh (read every 30 s at most)

            if (phoneFor > 0) { misses = 0; sinceLook = Never; paused = "your phone is watching"; return null; }

            sinceLook += dt;
            if (sinceLook >= s.AwayLookSeconds && !room.Looking)
            {
                sinceLook = 0;
                // Checked only when a glance is due: a call has the camera.
                if (room.CameraInUse) { misses = 0; paused = "camera in use"; }
                else if (s.AwayVideo == VideoAway.StayOn && room.VideoPlaying) { misses = 0; paused = "video playing"; }
                else { paused = null; room.StartLook(PictureWanted); }
            }
            return null;
        }

        /// <summary>What the away check is doing right now, for the hover card (counts down to the next glance).</summary>
        public string Live()
        {
            if (Glass) return "back, waiting for your PIN";
            if (asking) return "asking on the bead (" + Secs(s.AwayTeachAskSeconds - askFor) + ")";
            if (!s.PresenceOn && !Away) return "off";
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

        /// <summary>
        /// The hover card's Here row: how sure the last glance was that you are here and why, whether teach mode is on,
        /// and how many examples it keeps.
        /// </summary>
        public string HereLine()
        {
            var v = LastVerdict;
            string head = v != null ? v.Percent + " % · " + (v.By == "body" ? "body" : v.By == "example" ? "like your examples"
                                    : v.By == "veto" ? "like an empty chair" : v.By == "cap" ? "too long without input" : "nobody")
                        : lastCode == Glance.Face ? "face" : lastCode < 0 ? "no glance yet" : lastCode == Glance.Dark ? "too dark"
                        : lastCode == Glance.NoFace ? "nobody" : "no answer";
            if (s.AwayTeach) head += " · teaching";
            int here = memory.HereCount, empty = memory.EmptyCount;
            if (here + empty > 0) head += " · kept " + here + " here, " + empty + " empty";
            return head;
        }

        /// <summary>The glass lock's state, for the hover card (counts down while you are away).</summary>
        public string LockLive()
        {
            bool pin;
            try { pin = room.HasPin; } catch { pin = false; }
            if (Glass) return "on screen, waiting for your PIN";
            if (pinNeeded) return "armed: your PIN when you're back";
            if (!s.LockOn) return "off";
            if (!pin) return "set a PIN to use it (right-click)";
            if (Away && weBlacked)
                return "arms in " + Secs(s.LockAfterSeconds - awayFor - (DateTime.Now - lastStep).TotalSeconds);
            return s.LockAfterSeconds <= 0 ? "right away when you leave" : "after " + Duration(s.LockAfterSeconds) + " away";
        }

        static string Secs(double seconds) { return Math.Max(0, Math.Ceiling(seconds)).ToString("0") + " s"; }

        public static string Duration(double seconds)
        {
            if (seconds < 60 || seconds % 60 != 0) return seconds.ToString("0") + " s";
            if (seconds < 3600 || seconds % 3600 != 0) return (seconds / 60).ToString("0") + " min";
            return (seconds / 3600).ToString("0") + " h";
        }

        /// <summary>A glance finished (Glance exit codes). Returns a line for the log when something changed.</summary>
        public string Answer(int code) { return Answer(code, null, null); }

        /// <summary>A glance finished, with what it saw (numbers only; null = only the code).</summary>
        public string Answer(int code, Seen seen) { return Answer(code, seen, null); }

        /// <summary>Teach mode shows him the glance a question is about: glances bring their picture only then.</summary>
        bool PictureWanted { get { return s.AwayTeach && s.AwayTeachPicture && bead != null; } }

        /// <summary>
        /// A glance finished, with what it saw and, in teach mode, its picture. The picture only goes on to the bead
        /// with a question about this glance; nothing here keeps it.
        /// </summary>
        public string Answer(int code, Seen seen, byte[] picture)
        {
            if (!s.PresenceOn || locked || Away || TrueAway || phoneFor > 0 || asking) return null;
            if (room.IdleSeconds < s.AwayIdleSeconds) { misses = 0; return null; }   // came back during the glance
            lastSeen = code == Glance.Face ? "saw you" : code == Glance.Dark ? "too dark" : code == Glance.Busy ? "camera busy"
                     : code == Glance.Failed ? "glance failed" : "nobody";
            Verdict v = null;
            if (code == Glance.NoFace && seen != null)
            {
                v = memory.Judge(seen, Math.Min(sinceFace, room.IdleSeconds), s);
                lastSeen = v.Here ? "no face · " + (v.By == "body" ? "body " : "like your examples ") + v.Percent + " %"
                         : v.By == "veto" ? "nobody · like an empty chair you taught"
                         : v.By == "cap" ? "nobody · " + v.Percent + " % but no input for too long"
                         : seen.Person >= 0 ? "nobody · person " + Math.Round(100 * seen.Person) + " %" : "nobody";
            }
            LastVerdict = v;
            lastCode = code;
            LogGlance(code, seen, v);
            if (code == Glance.Face) { misses = 0; sinceFace = 0; return null; }
            if (v != null && v.Here) { misses = 0; return null; }
            // Too dark counts as empty: at the laptop the screen lights your face, so a frame too dark to show one
            // means nobody is sitting in front of it.
            bool miss = code == Glance.NoFace || code == Glance.Dark;
            if (!miss) return code == Glance.Failed ? "away check: glance failed" : null;
            if (++misses < s.AwayMisses) return null;
            string why = (code == Glance.Dark ? "dark, no face " : "no face ") + misses + "x"
                       + (v != null && v.By != "none" ? ", " + (v.By == "veto" ? "like an empty chair" : v.By == "cap" ? "no input " + Duration(Math.Round(Math.Min(sinceFace, room.IdleSeconds) / 60) * 60) : v.By) : "");
            // A switch-off forced by a time cap (body or example still said "here") is a safety limit, not evidence of
            // an empty chair: no lesson comes from it unless he answers the bead himself.
            Seen lesson = code == Glance.NoFace && (v == null || v.By != "cap") ? seen : null;
            if (s.AwayTeach && bead != null && code == Glance.NoFace && seen != null)
            {
                bool nap;
                try { nap = bead.NapOn; } catch { nap = true; }
                if (!nap) return StartAsking(why, seen, lesson, PictureWanted ? picture : null);
            }
            string left = Leave(why, true);
            awaySeen = lesson;
            return left;
        }

        // --- teach mode -----------------------------------------------------------------------------------------

        string StartAsking(string why, Seen seen, Seen lesson, byte[] picture)
        {
            asking = true; askSeen = seen; askLesson = lesson; askWhy = why; askFor = 0; touchedAt = -1;
            try { bead.Reset(); bead.Ask(TeachQuestion, new[] { TeachNo, TeachYes }, 60, picture); } catch { }
            string st = SafeState();
            if (st == "failed") return BeadDown();
            return null;   // nothing changed on screen yet; the answer (or the time) decides
        }

        string SafeState() { try { return bead.State; } catch { return "failed"; } }

        /// <summary>While the question is open: no glances; an answer, a touch or the time decides.</summary>
        string StepAsking(bool input, double dt)
        {
            askFor += dt;
            if (input && touchedAt < 0) touchedAt = askFor;
            string st = SafeState(), choice = null;
            if (st == "open" || st == "answered") beadDownSaid = false;
            if (st == "answered") try { choice = bead.Choice; } catch { }
            if (choice == TeachNo)
            {
                Seen seen = askSeen;
                StopAsking(false);
                misses = 0; sinceLook = 0; sinceFace = 0;   // he said he is here: a sure sign, like his face
                string kept = memory.LearnHere(seen, "teach: " + TeachNo, true);   // his own word overrules an "empty" example
                return "teach: you said you're here, screen stays on" + (kept != null ? " · learned: " + kept : " · not learned: it looks like an empty chair you taught");
            }
            if (choice == TeachYes)
            {
                Seen seen = askSeen;
                bool fromDesk = touchedAt >= 0;
                StopAsking(false);
                string kept = fromDesk ? null : memory.LearnEmpty(seen, "teach: " + TeachYes);
                string left = Leave(askWhy + ", you said yes", true);
                return left + (kept != null ? " · learned: " + kept : "");
            }
            if (touchedAt >= 0 && (askFor - touchedAt >= AnswerAfterTouchSeconds || st == "failed" || st == "gone"))
                return TouchedNoAnswer();
            if (st == "failed") return BeadDown();
            if (touchedAt < 0 && (st == "gone" || askFor >= s.AwayTeachAskSeconds))
            {
                Seen seen = askLesson;
                StopAsking();
                string left = Leave(askWhy + ", no answer on the bead in " + Secs(askFor), true);
                awaySeen = seen;   // a quick return after this still teaches "here"
                return left;
            }
            return null;
        }

        /// <summary>He touched the PC and did not answer: he is here. A touch soon after the question is a lesson.</summary>
        string TouchedNoAnswer()
        {
            Seen seen = askLesson;
            double at = touchedAt;
            StopAsking();
            misses = 0;
            if (at > s.QuickReturnSeconds || seen == null) return "teach: you touched the PC " + Secs(at) + " after the question, it is withdrawn";
            string kept = memory.LearnHere(seen, "teach: touched in " + Secs(at));
            return "teach: you touched the PC, question withdrawn" + (kept != null ? " · learned: " + kept : "");
        }

        /// <summary>The bead did not take the question (wrong key, host down): away as before; said once until it works.</summary>
        string BeadDown()
        {
            Seen seen = askLesson;
            StopAsking(false);
            string left = Leave(askWhy, true);
            awaySeen = seen;
            if (beadDownSaid) return left;
            beadDownSaid = true;
            return left + " · bead unreachable, switched off without asking";
        }

        /// <summary>Ends the question: withdrawn on the bead unless it was answered or already gone.</summary>
        void StopAsking(bool withdraw = true)
        {
            if (!asking) return;
            asking = false;
            askSeen = askLesson = null;
            try
            {
                string st = bead.State;
                if (withdraw && (st == "asking" || st == "open")) bead.Withdraw();
                bead.Reset();
            }
            catch { }
        }

        /// <summary>One line of numbers per glance, for tuning: never a picture.</summary>
        void LogGlance(int code, Seen seen, Verdict v)
        {
            if (LogFolder == null || seen == null) return;
            try
            {
                var ci = CultureInfo.InvariantCulture;
                Directory.CreateDirectory(LogFolder);
                string file = Path.Combine(LogFolder, "glances-" + DateTime.Now.ToString("yyyy-MM-dd", ci) + ".csv");
                Func<double, string> d = x => double.IsInfinity(x) ? "-" : x.ToString("0.###", ci);
                bool here = code == Glance.Face || (v != null && v.Here);
                string line = DateTime.Now.ToString("HH:mm:ss", ci) + "," + code + "," + seen.Looked + "," + seen.Faces + ","
                    + seen.Light.ToString("0.#", ci) + "," + (seen.Person < 0 ? "-" : seen.Person.ToString("0.###", ci)) + ","
                    + (v == null ? "-,-,-" : d(v.DHere) + "," + d(v.DEmpty) + "," + v.By) + "," + (here ? "1" : "0");
                if (!File.Exists(file)) File.AppendAllText(file, "time,code,looked,faces,light,person,dHere,dEmpty,by,here\r\n");
                File.AppendAllText(file, line + "\r\n");
            }
            catch { }
        }

        /// <summary>The return watch ended: 1 = your face (back at once), anything else = it stopped looking.</summary>
        public string Watched(int code)
        {
            if (!Away || Glass || locked || TrueAway || code != Glance.Face) return null;
            sinceFace = 0;
            string e = Return("seen");
            sinceLook = 0;   // still no input: the next glance comes one interval later, not at once
            return e;
        }

        /// <summary>Windows locked or unlocked. Locked counts as away; Windows turns the screen off itself.</summary>
        public string SetLocked(bool on)
        {
            if (on) StopAsking();
            locked = on;
            if (!on && (Glass || pinNeeded)) return Unlocked("Windows unlocked");   // Windows checked who you are
            if (!on && TrueAway) return Back("unlocked");   // a return ends true away, whatever the away check says
            if (!s.PresenceOn) return null;
            if (on && !Away) return Leave("locked", false);
            if (!on && Away) return Back("unlocked");
            return null;
        }

        /// <summary>Right-click, Lock now: the glass at once, as if you had been away (needs a PIN).</summary>
        public string LockNow()
        {
            bool pin;
            try { pin = room.HasPin; } catch { pin = false; }
            if (!pin || Glass || locked) return null;
            if (!Away) Leave("you locked it", true, false);
            else if (!weBlacked) return null;
            return ShowGlass("lock now");
        }

        /// <summary>
        /// True away on or off (from the phone). On: everything off as when you leave, sound muted whatever the video
        /// choice, the glass lock armed when a PIN is set, no camera, the PC kept awake. Off: the camera checks come
        /// back; the glass and the PIN gate stay as they are. Returns the log line, or null when nothing changed.
        /// </summary>
        public string SetTrueAway(bool on, string why)
        {
            if (on == TrueAway) return null;
            if (on) StopAsking();
            if (!on)
            {
                TrueAway = false;
                try { room.KeepAwake(false); } catch { }
                if (Away && weBlacked && !Glass && !locked) try { room.StartWatch(); } catch { }
                return "true away off (" + why + "): camera checks on" + (pinNeeded ? ", the PIN still opens the PC" : "");
            }
            TrueAway = true;
            try { room.KeepAwake(true); } catch { }
            if (locked)
            {
                // Windows' own lock is the gate and Windows turns the screen off; sound and light go off as when leaving.
                string off = Away ? "" : Leave(why, false, false, true);
                int j = off.IndexOf("): ");
                return "true away (" + why + "): " + (j >= 0 ? off.Substring(j + 3) + ", " : "") + "camera checks off, Windows is locked";
            }
            string what;
            if (!Away)
            {
                string left = Leave(why, true, false, true);
                int i = left.IndexOf("): ");
                what = i >= 0 ? left.Substring(i + 3) : "";
            }
            else
            {
                try { room.StopWatch(); } catch { }
                if (Glass) { Glass = false; try { room.ScreenOff(); } catch { } }
                else if (!weBlacked) try { room.ScreenOff(); weBlacked = true; } catch { }
                if (lightLevel > 0) try { room.SetBacklight(0); } catch { }
                what = "camera watch stopped";
            }
            if (!weMuted) try { if (!room.Muted) { room.SetMuted(true); weMuted = true; what += ", sound off"; } } catch { }
            bool pin;
            try { pin = room.HasPin; } catch { pin = false; }
            if (pin && !pinNeeded) { pinNeeded = true; try { room.ArmLock(); } catch { } }
            lastIdle = room.IdleSeconds;
            return "true away (" + why + "): " + what + ", camera checks off" + (pinNeeded ? ", glass lock armed" : ", no PIN set");
        }

        /// <summary>The phone shows this PC right now (its host says so every few seconds): you are using it from there.</summary>
        public void PhoneWatches(double seconds) { phoneFor = Math.Max(phoneFor, seconds); }

        /// <summary>The right PIN (or Windows unlocked): the glass goes and everything comes back as on any return.</summary>
        public string Unlocked(string how)
        {
            if (!Glass && !pinNeeded) return null;
            Glass = false;
            pinNeeded = false;
            return Back(how, "unlocked");
        }

        /// <summary>The widget is closing: put back whatever is still off.</summary>
        public string Release()
        {
            StopAsking();
            if (Glass || pinNeeded) return Unlocked("widget closed");
            return Away ? Back("widget closed") : null;
        }

        string Leave(string why, bool turnScreenOff, bool watch = true, bool lightOff = false)
        {
            lightOff = lightOff || watch;
            StopAsking();   // any way of leaving ends an open question (it was answered or decided before)
            awaySeen = null;
            Away = true;
            AwaySince = DateTime.Now;
            awayFor = 0;
            misses = 0;
            weMuted = false;
            wePaused = false;
            lightLevel = -1;
            bool video = false;
            try { video = room.VideoPlaying; } catch { }
            if (video && s.AwayVideo == VideoAway.Pause) try { room.PauseMedia(); wePaused = true; } catch { }
            bool keepSound = video && s.AwayVideo == VideoAway.Sound;
            if (!keepSound) try { if (!room.Muted) { room.SetMuted(true); weMuted = true; } } catch { }
            try { int l = room.Backlight; if (l > 0) { if (lightOff) room.SetBacklight(0); lightLevel = l; } } catch { }
            weBlacked = false;
            if (turnScreenOff) try { room.ScreenOff(); weBlacked = true; } catch { }
            if (turnScreenOff && watch) try { room.StartWatch(); } catch { }
            lastIdle = room.IdleSeconds;
            var off = new System.Collections.Generic.List<string>();
            if (turnScreenOff) off.Add("screen");
            if (weMuted) off.Add("sound");
            if (lightLevel > 0 && lightOff) off.Add("keyboard light");
            return "away (" + why + "): " + (off.Count > 0 ? string.Join(", ", off) + " off" : "nothing off") +
                   (wePaused ? ", video paused" : keepSound ? ", video keeps playing with sound" : video ? ", video keeps playing" : "");
        }

        /// <summary>Back, or the glass if you were away long enough for the lock.</summary>
        string Return(string why)
        {
            string lesson = QuickReturnLesson();
            string e = pinNeeded || LockDue ? ShowGlass(why) : Back(why);
            return lesson == null ? e : e + " · " + lesson;
        }

        /// <summary>Back within QuickReturnSeconds of a switch-off made by a glance: it was wrong, keep that glance as "here".</summary>
        string QuickReturnLesson()
        {
            Seen seen = awaySeen;
            awaySeen = null;
            if (seen == null || awayFor > s.QuickReturnSeconds) return null;
            string kept = memory.LearnHere(seen, "back in " + Math.Round(awayFor).ToString("0") + " s");
            return kept != null ? "learned: " + kept : "not learned: it looks like an empty chair you taught";
        }

        /// <summary>The glass over every screen; sound stays off and the video stays paused until the PIN.</summary>
        string ShowGlass(string why)
        {
            awaySeen = null;   // a return: whatever comes now is not an empty chair
            Glass = true;
            pinNeeded = true;
            glassFor = 0;
            try { room.StopWatch(); } catch { }
            try { room.ArmLock(); } catch { }
            try { room.ShowLock(); } catch { }
            if (lightLevel > 0) try { room.SetBacklight(lightLevel); } catch { }   // to see the keys
            lastIdle = room.IdleSeconds;
            return "glass lock (" + why + "): waiting for the PIN" + (weMuted ? ", sound stays off" : "") +
                   (wePaused ? ", video stays paused" : "");
        }

        /// <summary>The glass was left untouched: dark again, and the camera watches for you again.</summary>
        string Dark()
        {
            Glass = false;
            try { room.ScreenOff(); } catch { }
            if (lightLevel > 0) try { room.SetBacklight(0); } catch { }
            if (!TrueAway) try { room.StartWatch(); } catch { }
            lastIdle = room.IdleSeconds;
            return "glass lock dark again (untouched " + GlassDarkSeconds.ToString("0") + " s)";
        }

        string Back(string why, string word = "back")
        {
            bool endsTrueAway = TrueAway;
            if (TrueAway) { TrueAway = false; try { room.KeepAwake(false); } catch { } }
            Away = false;
            awaySeen = null;
            sinceFace = 0;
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
            if (endsTrueAway) restored += (restored.Length > 0 ? ", " : "") + "true away over";
            wePaused = false;
            weBlacked = false;
            weMuted = false;
            lightLevel = -1;
            lastIdle = room.IdleSeconds;
            return word + " (" + why + ")" + (restored.Length > 0 ? ": " + restored : "");
        }
    }
}
