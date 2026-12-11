# Thermal Guard

A small always-on Windows widget for an ASUS ROG laptop (built and tested on a ROG Strix SCAR 16, G634JY,
i9-13980HX, RTX 4090). It shows CPU and GPU temperature on a gauge and switches the ASUS mode
(Silent / Performance / Turbo) by itself, so the laptop gets Turbo when it can take it and steps down before the
heat builds up to a shutdown.

Why: on the laptop it was built for, one fan is failing. The **GPU fan reads 0 rpm** even with the GPU at
75-78 °C, while the CPU and middle fans spin. The laptop then shuts off after long Turbo runs (about one to two
hours of Turbo before each shutdown in Armoury Crate's log), while long Silent runs are stable.

Other ASUS laptops with the ASUS System Control Interface driver will likely work, but only this model is tested.

## Use

- Runs from `bin\ThermalGuard.exe`; starts with Windows (`HKCU\...\Run\ThermalGuard`), no admin rights needed
  (one optional step asks once, rule 7).
- **Gauge**: outer ring CPU, inner ring GPU (40-100 °C), the hotter one in the middle. Grey inner ring = GPU asleep.
- **Text**: the mode now. Dots: filled = current, ring = Auto may go there, faint = above your max.
  A Turbo dot filling up like a pie = Turbo budget recovering.
- **Hover**: temperatures, the three fans (a stopped fan shows red), the Turbo budget, what happens next, last switch.
- **Drag** to move. **Right-click**: Auto up to Turbo / up to Performance / Silent only, Away check,
  Always on top, Start with Windows, Open log folder, Edit rules, Close.
- **Close** (x on hover, or the menu) leaves the laptop in **Silent**, because nothing guards it any more.
- **Fn+F5** still works: Armoury Crate's pick becomes the new max (Silent = Silent only, Turbo = Auto up to Turbo).

## Rules (defaults; edit `%LOCALAPPDATA%\ThermalGuard\settings.ini`, applied within 2 s)

1. **Turbo budget**: Turbo may run hot (CPU 30 s avg >= 93 °C or GPU >= 80 °C) for 20 min in a row. Then
   Performance until the budget is back under 25 % (15 min of cool). A hot GPU fills it in every mode, and it
   recovers only while cool. Into Turbo only with CPU 60 s avg <= 88 °C and GPU <= 75 °C. After a sudden shutdown
   the widget starts in Silent with the budget full.
2. **GPU limits** (the side with the dead fan): GPU 30 s avg >= 82 °C, one mode down. GPU 8 s avg >= 90 °C,
   Silent at once.
3. **CPU limit**: outside Turbo, CPU 60 s avg >= 99 °C, one mode down. In Turbo this CPU sits near 100 °C by
   design (it throttles itself), so there the budget covers it.
4. **Back up** one mode when CPU <= 95 °C and GPU <= 75 °C for 2 min, at least 2 min after the last step down.
5. On battery the max is Performance. Armoury Crate re-applies its own mode after sleep or a power change;
   the widget puts its mode back 5 s and 20 s later, and re-sends it every 5 min anyway.

6. **GPU fan** (right-click): automatic, off, or held at a speed you pick with a slider that shows the real rpm
   (`GpuFan=Auto`, `0` to `100`). For a failing or loud fan. It holds in every mode, and the rules above keep switching
   modes by heat. The fan goes back to automatic without a CPU temperature and on closing. The curve sent to the firmware
   (`0x00110025`) is flat up to 90 °C and at least 36 % at 98 °C, as a way out if the widget crashes (not tested that hot).

7. **GPU slowdown, the step below Silent** (`GpuSlowdown`): still at GPU 30 s avg >= 82 °C in Silent, the GPU's clock is
   limited to 1500, then 1050, then 600 MHz, 30 s apart; at 90 °C to 600 at once. One step back after 2 min at <= 75 °C,
   and the mode goes up only once the GPU is at full speed again. It needs **one admin Yes**: right-click > Allow GPU
   slowdown. That makes four scheduled tasks in `\ThermalGuard`, each one fixed `nvidia-smi` command (`-lgc 210,<MHz>` or
   `-rgc`) run by Windows; the widget may start them, not change them, and stays without admin rights itself. After each
   step the widget reads the clock back and shows an error if it did not follow. Closing the widget or restarting the
   laptop gives full speed back. To take the permission away, as admin: `ThermalGuard.exe --gpu-slowdown remove`.

These are first values, not measured limits. The log (`%LOCALAPPDATA%\ThermalGuard\logs\<date>.csv`, a row every
5 s, written straight to disk, 14 days kept) is there so the next shutdown, if any, shows what led to it.
Tune from that.

## Away check (on by default; right-click > Away check, or `AwayCheck=false` in settings.ini)

When nobody is at the laptop: sound muted, keyboard light off, screen black. When you come back, your face
or any key, mouse or touch input brings them back at once. Only what the widget turned off is turned back
on: sound you had muted yourself stays muted.

The screen is covered in black rather than switched off. On this laptop (Modern Standby) switching the
screen off puts the whole machine into standby (measured: Windows logs "entering Modern Standby" one second
after `SC_MONITORPOWER`), and standby can pause running work. Black on the mini-LED panel lets its dimming
zones go dark while everything keeps running. The cover never takes the keyboard from your window.

- **While you type or move the mouse it does nothing.**
- After **10 s** without input it takes **one webcam glance every 10 s**. A glance looks at up to four
  frames about a quarter second apart and stops at the first face, so a turned head or a blurred frame does
  not count as gone. The **first glance without a face** = away (10-20 s after you leave). A face seen =
  nothing happens.
- **Once away, the camera watches for you** (`ThermalGuard.exe --watch`): it stays open and checks twice a
  second, and your face brings everything back within about a second, no touch needed. After 30 min away
  (`AwayWatchMinutes`) it stops watching so the camera does not run all night; then a touch brings it back.
- **A video playing when you leave** (YouTube in a browser, a player: any app keeping the screen on),
  right-click > When I leave a video playing (`AwayVideo`):
  - **Pause it, play again when I'm back** (default): paused through Windows' media controls (the
    play/pause in the volume flyout), so exactly that video stops and the same one plays on when you return;
    something you had paused yourself stays paused.
  - **Keep playing, muted**: screen black, sound off, the video runs on.
  - **Keep playing with sound**: screen black, the sound stays (listening from across the room).
  - **Leave everything on**: no glances while a video plays.
- **Paused** while another app (a call) has the camera. **Locked** (Win+L) counts as away at once: sound and light off, Windows handles
  the screen, no camera; back on unlock.
- **Dark room**: a glance too dark to show a face counts as empty, as fast as a glance without one. At the
  laptop the screen lights your face, so the camera sees you with the lights off; an empty dark room shows
  nothing. With the screen black the camera cannot see you come back in the dark; a touch does.
- **Hover card**: the Away line counts down to the next glance ("first glance in 7 s", "glancing now",
  "next glance in 10 s · saw you"), or says why it is paused or since when you are away. The Here line says how
  sure the last glance was that you are here and why ("80 % · body", "71 % · like your examples", "face",
  "nobody"), "teaching" while teach mode is on, and how many examples it keeps.
- **Without a face, two more judges look at the same frame** (only when the face finder found nothing, and the frame
  is light enough):
  - **Body**: a small person finder and a 17-point body model (OpenMMLab YOLOX-nano and RTMPose-t, run on the CPU by
    Windows' own Windows ML, one thread). A person in the chair with a score of at least 60 % (`AwayBodyBar`) keeps
    you here: head turned to the other monitor, eating, looking down. It holds for up to 15 min after your last input
    or face (`AwayBodyMaxMinutes`), so a coat on the chair cannot keep the screen on all night. The models are not in
    the repository: `powershell -File tools\get_models.ps1` fetches them once (16 MB, SHA-256 checked) into `models\`.
    Without them this judge is off and the rest works as before.
  - **Your examples**: each glance also makes a 96-number fingerprint of the shapes in the frame (edges in a 4×3
    grid, the same in dim or bright light) and compares it, with the body points, to examples it kept. Near a "here"
    example = you are here, for up to 3 min after your last input or face (`AwayExampleMaxMinutes`). Near an "empty"
    example = away, whatever the body judge says.
- **It learns from you, always** (teach mode or not):
  - Back within **10 s** of a switch-off (`QuickReturnSeconds`), by a touch or by your face: it was wrong, and the
    glance that switched off is kept as "here". If that glance looks like a chair kept as empty, the first quick return
    only marks that example as doubtful; the second deletes it and keeps "here".
  - Away **5 min** after a switch-off (`LongAwayMinutes`): it was right; the glance is kept as "empty", and "here"
    examples that look like it are deleted. Not when a time limit switched off while the body or your examples
    still said "here" (a long read at the desk): that was a safety limit, not an empty chair.
  - A switch-off by Windows' lock, true away or Lock now teaches nothing.
- **Teach mode** (right-click > Teach the away check; `AwayTeach`, off by default): before the screen goes off, the
  Bead (desk bead and phone, the first answer wins) asks "I wanted to switch off the screen. Was I right?" and the
  screen stays on while it waits. It needs the Bead host's key file in `BeadKeyFile` (empty by default: then it asks
  nothing and switches off as before):
  - **No, I'm here**: kept as "here" (your word overrules an "empty" example that looks like it), the screen stays on.
  - **Yes, switch off**: off at once; kept as "empty" when nobody touched the PC (so the answer came from the
    phone, away from the desk).
  - A touch and no answer within 5 s: the question is withdrawn; kept as "here" when the touch came within 10 s.
  - No answer in 20 s (`AwayTeachAskSeconds`): off as before (and a quick return still teaches).
  - Never during your nap (a question would ring its alarm), and when the Bead does not answer (wrong key, host
    off) it switches off as before and says so once in the log.
  - **The question shows what it saw** (`AwayTeachPicture`, on by default): the glance it is about, 320 x 240, with
    the person box, the body points the judge found and its person score, so you can tell why it thought nobody
    was there. It goes from the glance's process to the widget through a pipe and on to the Bead host on
    127.0.0.1, which keeps it in memory for that question only; nothing writes it to a file. A host that takes no
    pictures still gets the question.
- **What it keeps**: numbers only, in `teach\` beside `bin\` (git-ignored, never sent): `away-examples.json` (at most
  200 "here" and 200 "empty" examples: the 17 body points, the fingerprint, the person score, the light, when and
  which lesson) and `glances-<day>.csv` (per glance: frames looked at, faces, light, person score, distances, which
  judge decided). No picture, ever. Right-click > **Forget what it learned** deletes both.
- **The picture never leaves memory**: no file, no window, no network; the one exception is the small picture a
  teach question shows on your own Bead (above), and that too stays in memory. Glances and the watch run in their
  own short-lived, low-priority processes that open the camera read-only (they never take the camera from
  a call). Only the laptop's own front camera is used, never a virtual camera (for example a phone's camera
  that Phone Link adds; it is listed first and opening it would switch on the phone's camera).
- **The camera light** comes on for every glance and stays on while it watches for your return. It is wired
  to the camera; there is no infrared or presence sensor on this laptop that could see you without it.
- **Cost, measured**: a glance takes about 2-4 s and 0.5 s of CPU time on one core, and about 60-70 MB of
  memory that is freed the moment it exits (a glance without a face also runs the body judge: 0.3-0.7 s more
  CPU and time, measured, up to about 140 MB): at one per 10 s, about 5 % of one core, under 0.2 % of the whole
  CPU, and only while you sit still or are away. The widget's own away ticks (four a second) and drawing use
  about 0.7 % of one core and 10 MB; it never loads the camera code itself.
- **Lights**: the keyboard backlight only, through the ASUS keyboard's own command (the one Fn+F2/F3 sends).
  The light bar and lid logo belong to Armoury Crate's lighting service, which keeps no state the widget
  could restore, so they are left alone.

## Glass lock (right-click > Glass lock when I'm back; `GlassLock`, `GlassLockAfterSeconds`)

Away for longer than the lock time (20 s by default; also right away, 1, 5 or 15 min, any time in
settings.ini, or Off),
your return brings up **the glass** instead of your desktop: every screen as it was when you left, heavily
blurred behind frosted glass, the time and date on each display, and on the main display a PIN pad of round
glass keys. Type the PIN on the keyboard (digits, Backspace, Esc clears) or click the keys.

- **The PIN is the gate to the usual return**: while the glass is up the sound stays off and a paused video
  stays paused; after the PIN everything comes back as on any return, and the video plays on.
- **Right away** (`GlassLockAfterSeconds=0`): the lock arms the moment you are away, so any return goes through
  the PIN. A glance that misses you while you sit there then also means typing the PIN.
- **Your own PIN, 4 to 8 digits**: right-click > Glass lock > Set PIN (it is set on the glass itself, typed
  twice). It is not your Windows PIN: Windows lets no app check that one. The digits are never stored, only a
  salted PBKDF2-SHA256 fingerprint sealed with Windows' DPAPI, so only your Windows account on this laptop can
  read `%LOCALAPPDATA%\ThermalGuard\lock.dat`. Without a PIN the lock never appears.
- **Armed** at the lock time while the screens are still black: from then on no key reaches your apps (a
  low-level keyboard hook swallows every key), so the key that wakes the laptop never types into your work.
- **Five wrong PINs** = 30 s wait. After three, the glass shows the way out: **Ctrl+Alt+Del**, then sign in
  to Windows. Ctrl+Alt+Del is the one key no app can block; while the lock is armed, coming back from that
  screen locks Windows itself, so Task Manager cannot be used to end the widget and skip the PIN. Signing in to
  Windows removes the glass.
- **Untouched for a minute** the glass goes black again and the camera watches again; your face or a touch
  brings it back.
- **Lock now** (right-click > Glass lock) puts it up at once.
- What it keeps of your screens: a 1/16-size blurred copy of each, in memory only, taken when the screens go
  black and dropped with the glass. The phone's glass gets the main screen's, blurred further. Drawing the glass takes about 0.1-0.2 s per screen, off the UI thread.
- Hover card: the Lock line says "after 20 s away", "right away when you leave", "arms in 12 s", "armed", or
  "set a PIN".

## The phone (`DoorPort`, 8296 by default; 0 = closed)

A phone app can see the laptop's state and change a few things through a small door on **127.0.0.1 only** (never
the network). The phone reaches it through its own host program on this PC, which passes requests on; every
request needs the key in `%LOCALAPPDATA%\ThermalGuard\door.key` (made on first start) in an `X-Door-Key` header.

- `GET /status`: mode, the highest mode Auto may use, CPU and GPU temperatures, GPU fan, battery, what the screens
  show (`on`, `black`, `glass`, `locked`), sound, away, true away, whether the PIN is needed, seconds since the last
  input (`idleSec`, so the phone never puts a PC in use into true away), the next step.
- `POST /ceiling?to=turbo|performance|silent`, the same as the right-click choice.
- `POST /mute?on=1|0`: only the sound; the glass and its PIN stay as they are.
- A request the widget cannot start within 2 s (it is busy) answers 503 and is dropped, never run late.
- `POST /trueaway?on=1|0`: **true away**. Everything turns off as when you leave, the sound is muted whatever the
  video choice, the glass lock is armed (with a PIN), the camera neither glances nor watches, and Windows is kept
  awake so your work goes on. A touch still brings the glass up. It ends on any return (the PIN, Windows unlocked,
  or a touch when no PIN is set), whether the away check is on or off; while Windows is locked it mutes the sound and
  turns the keyboard light off, and the camera never glances. Switched off from the phone, the camera checks come back and the PIN stays
  needed: without the PIN the phone can lock more, never less.
- `POST /unlock` with the PIN in an `X-Pin` header: the same check as on the glass, answered with `result` (`ok`,
  `wrong`, `wait`, `open`, `windows` when Windows itself is locked, `busy`) and `wait` in seconds. The right PIN
  brings everything back as if typed on the PC. Wrong ones count together with the PC's (five = 30 s wait). The PIN
  is never stored or logged.
- `GET /glass`: the blurred backdrop (`jpg`, base64) for the phone's own glass, only while the PIN is needed.
  `/status` then also tells the PIN's length (`pinLength`) and the wait (`pinWait`).
- `POST /watching`: the phone shows this PC right now. For 10 s that counts as you being there, so no glances; when
  it stops, the away check goes on as usual. It never opens or delays a lock that is already armed.

## How it talks to the laptop

- Mode and CPU temperature and fans: the ASUS System Control Interface driver `\\.\ATKACPI`, the same calls
  Armoury Crate makes (and G-Helper). Thermal policy device `0x00120075`: Performance 0, Turbo 1, Silent 2
  (confirmed in Armoury Crate's own log, `SetThermalPolicy`). CPU temp `0x00120094`; fans `0x00110013` CPU,
  `0x00110014` GPU, `0x00110031` middle (hundreds of rpm). The ACPI GPU temperature (`0x00120097`) reads 0 on
  this model.
- GPU temperature: D3DKMT adapter performance data, the way Task Manager reads it. It does not wake a sleeping
  GPU (nvidia-smi would).
- Away check: a black topmost window on each screen that never takes focus (the same window turns into the
  glass; layered, re-raised every second, `WH_KEYBOARD_LL` hook while armed, `OpenInputDesktop` to notice
  Ctrl+Alt+Del, `LockWorkStation`); mute on the default playback device
  through Core Audio (`IAudioEndpointVolume`); keyboard light with HID feature report `5A BA C5 C4 <0-3>`
  to the ASUS keyboard (`VID_0B05&PID_19B6`), the level to restore read from the ASUS service's
  `HKLM\SOFTWARE\ASUS\ASUS System Control Interface\AsusOptimization\ASUS Keyboard Hotkeys`
  (`HidKeybdLightLevel`); idle time from `GetLastInputInfo`; a playing video from the system execution state
  (`CallNtPowerInformation`, `ES_DISPLAY_REQUIRED`); pause and resume through
  `GlobalSystemMediaTransportControlsSessionManager` (`--media pause|resume`, the paused ones noted in
  `%LOCALAPPDATA%\ThermalGuard\paused-media.txt`); a camera in use from Windows' camera privacy
  record (`CapabilityAccessManager\ConsentStore\webcam`, an entry with `LastUsedTimeStop` 0); the face
  with `Windows.Media.FaceAnalysis.FaceDetector` (one grey frame per glance; NV12 frames twice a second while
  watching).
- Armoury Crate does not notice these switches and does not fight them. Its own pick is read from
  `HKLM\SOFTWARE\ASUS\Armoury Crate Service\ThrottlePlugin\ROG ATKStatus` (`ThrottleModeOnAC/OnDC`:
  1 Silent, 2 Performance, 3 Turbo, 4 Manual).

## Build

`powershell -File build.ps1` compiles `src\*.cs` against .NET Framework 4.8 (part of Windows) with the C#
compiler from any installed .NET SDK, and the Windows SDK's `Windows.winmd` for the camera and face APIs.
Stop the running widget first (the exe is locked while it runs).

- `bin\ThermalGuard.exe --selftest report.txt` runs the rules on made-up heat (9 scenarios: hot Turbo budget,
  light Turbo, GPU 88, GPU spike, pinned CPU in Performance and in Turbo, cooling back up, battery, asleep GPU)
  and the away check on a made-up room (15: walking away, seen coming back, watch running out, sitting still,
  already muted, the four video choices, no video with the sound choice, call, dark room, touched mid-glance,
  locked, switched off) and the glass lock (8: back within 20 s, armed and unlocked with a video, seen after
  3 min, dark again after a minute, Windows unlock, lock off or no PIN, right away, lock now), true away (10: from
  present, no camera while on, the PIN ends it, switched off from the phone, off while the glass is up, no PIN,
  away check off, and while Windows is locked with the away check off, switched on, or on) and the phone's door
  (key, requests, junk; a request not started in time is dropped; the PIN only with the key), and unlocking from the
  phone (3: unlocked and watching, watching a locked PC, wrong PINs counted together), and the away check's judges,
  lessons and teach mode (body models on a sample picture, fingerprint, the SEEN line, kept examples, quick return,
  long absence, every bead answer, a touch, no answer, nap, a refused bead, lock while asking, and the Bead's HTTP
  calls against a pretend host). Touches no hardware; exit code 0 = all passed.
- `bin\ThermalGuard.exe --look` takes one glance; exit code 1 face, 0 no face, 2 too dark, 3 camera busy or
  missing, 4 error, and one `SEEN` line of numbers on stdout (frames, faces, light, person score, 17 points,
  fingerprint). `--look -v` also prints times and runs the judges on a face too, to measure them while you sit there.
  `--look --picture` (what teach mode runs) adds a `PICTURE` line before it when there was no face: the judged
  frame as a base64 JPEG, for the widget only.
  `--bead-ask` sends one test question to the Bead for 3 s (not during a nap). `build.ps1 -Out bin-dev` builds a test
  copy while the widget runs from `bin\`. `--watch <minutes> <pid>` watches until a face (exit 1), the time is up or process `pid`
  is gone (exit 0).
- `bin\ThermalGuard.exe --snapshot out.png` draws the widget and its card in a few states to a PNG.
- `bin\ThermalGuard.exe --glass out.png` draws the glass lock over the desktop wallpaper (not your screen):
  the PIN pad, a wrong PIN, setting a PIN, and the other displays.
- `--lock-demo` puts the real glass up on every screen with a test PIN (2580), only when `THERMALGUARD_FOLDER`
  points at a test folder (never your own PIN); a stand-in text box records any key that gets past.

## Status / resume point

- v1 built and running from autostart. Verified live: temperatures, fans, the climb
  Silent → Performance → Turbo (one calm minute each), Armoury Crate mapping, autostart entry, memory.
  Step-downs verified by the self-test only (not provoked on the real laptop).
- Away check verified live (first version: two glances 20 s apart after 2 min): screen black, sound muted,
  keyboard light off; back on the first input; no Modern Standby entry in between. Glance and watch costs
  measured as above.
- Glass lock verified live on both displays with the test PIN: black, then the glass, wrong PIN shown, right
  PIN removes it, and not one key reached the app underneath.
- True away and the phone's door (3 Dec): self-tested (44 checks); the door verified live with requests that change
  nothing (status, the same ceiling, the same mute, true away off when off), and the phone's host reads it.
- GPU slowdown (8 Dec): self-tested, and the task runner tried with harmless stand-in tasks. Not yet tried on the real
  GPU clock; how much each step cools is unknown.
- Next: after a few heavy sessions, read the logs and tune the budget and limits (is 20 min of hot Turbo safe;
  is Performance sustainable under full load with the dead fan). The real fix is replacing the GPU fan.
