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

- Runs from `bin\ThermalGuard.exe`; starts with Windows (`HKCU\...\Run\ThermalGuard`), no admin rights needed.
- **Gauge**: outer ring CPU, inner ring GPU (40-100 °C), the hotter one in the middle. Grey inner ring = GPU asleep.
- **Text**: the mode now. Dots: filled = current, ring = Auto may go there, faint = above your max.
  A Turbo dot filling up like a pie = Turbo budget recovering.
- **Hover**: temperatures, the three fans (a stopped fan shows red), the Turbo budget, what happens next, last switch.
- **Drag** to move. **Right-click**: Auto up to Turbo / up to Performance / Silent only, Always on top,
  Start with Windows, Open log folder, Edit rules, Close.
- **Close** (x on hover, or the menu) leaves the laptop in **Silent**, because nothing guards it any more.
- **Fn+F5** still works: Armoury Crate's pick becomes the new max (Silent = Silent only, Turbo = Auto up to Turbo).

## Rules (defaults; edit `%LOCALAPPDATA%\ThermalGuard\settings.ini`, applied within 2 s)

1. **Turbo budget**: Turbo may run hot (CPU 30 s avg >= 93 °C or GPU >= 80 °C) for 20 min in a row. Then
   Performance until the budget is back under 25 % (it recovers 2x faster than it fills: about 7.5 min).
2. **GPU limits** (the side with the dead fan): GPU 30 s avg >= 86 °C, one mode down. GPU 8 s avg >= 90 °C,
   Silent at once.
3. **CPU limit**: outside Turbo, CPU 60 s avg >= 99 °C, one mode down. In Turbo this CPU sits near 100 °C by
   design (it throttles itself), so there the budget covers it.
4. **Back up** one mode when CPU <= 95 °C and GPU <= 80 °C for 60 s, at least 2 min after the last step down.
5. On battery the max is Performance. Armoury Crate re-applies its own mode after sleep or a power change;
   the widget puts its mode back 5 s and 20 s later, and re-sends it every 5 min anyway.

These are first values, not measured limits. The log (`%LOCALAPPDATA%\ThermalGuard\logs\<date>.csv`, a row every
5 s, written straight to disk, 14 days kept) is there so the next shutdown, if any, shows what led to it.
Tune from that.

## How it talks to the laptop

- Mode and CPU temperature and fans: the ASUS System Control Interface driver `\\.\ATKACPI`, the same calls
  Armoury Crate makes (and G-Helper). Thermal policy device `0x00120075`: Performance 0, Turbo 1, Silent 2
  (confirmed in Armoury Crate's own log, `SetThermalPolicy`). CPU temp `0x00120094`; fans `0x00110013` CPU,
  `0x00110014` GPU, `0x00110031` middle (hundreds of rpm). The ACPI GPU temperature (`0x00120097`) reads 0 on
  this model.
- GPU temperature: D3DKMT adapter performance data, the way Task Manager reads it. It does not wake a sleeping
  GPU (nvidia-smi would).
- Armoury Crate does not notice these switches and does not fight them. Its own pick is read from
  `HKLM\SOFTWARE\ASUS\Armoury Crate Service\ThrottlePlugin\ROG ATKStatus` (`ThrottleModeOnAC/OnDC`:
  1 Silent, 2 Performance, 3 Turbo, 4 Manual).

## Build

`powershell -File build.ps1` compiles `src\*.cs` against .NET Framework 4.8 (part of Windows) with the C#
compiler from any installed .NET SDK. Stop the running widget first (the exe is locked while it runs).

- `bin\ThermalGuard.exe --selftest report.txt` runs the rules on made-up heat (9 scenarios: hot Turbo budget,
  light Turbo, GPU 88, GPU spike, pinned CPU in Performance and in Turbo, cooling back up, battery, asleep GPU).
  Touches no hardware; exit code 0 = all passed.
- `bin\ThermalGuard.exe --snapshot out.png` draws the widget and its card in a few states to a PNG.

## Status / resume point

- v1 built and running from autostart. Verified live: temperatures, fans, the climb
  Silent → Performance → Turbo (one calm minute each), Armoury Crate mapping, autostart entry, memory.
  Step-downs verified by the self-test only (not provoked on the real laptop).
- Next: after a few heavy sessions, read the logs and tune the budget and limits (is 20 min of hot Turbo safe;
  is Performance sustainable under full load with the dead fan). The real fix is replacing the GPU fan.
