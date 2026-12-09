# Fan control

The **Fans** page lists every fan the app can drive:

- **Motherboard headers**, through LibreHardwareMonitor's Control sensors (on the ASUS TUF B550M-PLUS
  WIFI this is the Nuvoton NCT6798D Super I/O). Each header shows the fan speed LibreHardwareMonitor
  pairs with it, labelled "matched by position": the pairing is by channel number and isn't confirmed.
- **Fan hubs** that implement `IFanController`, once the hub is switched on in **Lighting** (the
  lighting module owns the open device; Fans uses the same object). The Corsair iCUE LINK hub is listed
  but can't set speeds yet ([#23](https://github.com/obsoHD/OBSO-HW-Assistant/issues/23)): its channels
  show "Not supported yet" and are never retried. While Lighting holds the hub, its cooling guard
  watches the fan speeds and hands the hub back to its own curves if a fan slows down sharply.

## Opt-in

Every fan starts on **Auto**: the BIOS or the hub runs it on its own curve and the app only reads it.
Nothing is written until you switch a fan to **OBSO controls**. Switching it off hands it straight back.

While no fan is controlled and the Fans page is closed, the module is idle: no control thread and no
sensor reads. When Monitors is also on, a part read by one of them in the last 500 ms isn't read again.

## Pumps

A header whose name contains "pump" or "aio" (e.g. `W_PUMP+`, `AIO_PUMP`) is treated as a **pump**;
the "This is a pump" box on its card overrides the guess. A pump never runs below **70 %**: its presets
start at 70 % (Silent 30 → 70, 60 → 80, 75 → 100; Balanced 30 → 75, 55 → 85, 70 → 100; Performance
30 → 85, 50 → 100), custom points are raised to 70 %, and the floor is enforced again by the control loop
and by the header write itself. Switching a pump to OBSO shows a warning to check its speed.

## Curves

A curve maps a temperature to a duty (percent of full speed):

- 2 to 8 points, linear between them. Below the first point the first duty applies, above the last
  point the last duty (no extrapolation).
- Points are sorted by temperature and must be at least 1 °C apart.
- Duty never goes below **20 %**, and a hotter point never gets a slower fan (lower duties are raised to
  the one before). There is no fan stop in this version.

Presets (temperature °C → duty %):

| Preset | Points |
|---|---|
| Silent | 30 → 20, 50 → 30, 65 → 50, 75 → 70, 85 → 100 |
| Balanced | 30 → 25, 45 → 35, 60 → 55, 70 → 75, 80 → 100 |
| Performance | 30 → 40, 45 → 55, 60 → 75, 70 → 90, 75 → 100 |

All three reach 100 % before the critical threshold. **Custom** starts from the current preset; drag
the sliders or add and remove points. An edit that doesn't make a valid curve (two points at the same
temperature) isn't applied and the page says why.

Each fan follows one **source**: CPU (package/Tctl), GPU (core), any motherboard temperature probe, or
a hub probe (e.g. liquid temperature). The presets are tuned for CPU and GPU temperatures; for liquid
temperature use a custom curve (liquid runs 25–45 °C).

## How the speed moves

A 1 Hz control thread, per fan:

1. **Hysteresis.** The target rises with the curve at once, but falls only along the curve shifted
   2 °C: speed drops only after the temperature is 2 °C below the point that raised it, so a fan
   doesn't hunt around one point.
2. **Step limit.** The duty moves towards the target by at most **10 %/s up** and **5 %/s down**. If
   ticks were held up, at most 2 s worth of change is applied, so a stall never drops a fan suddenly.
3. **Writes only on change.** A new duty is sent only when the whole percent changes, plus a keep-alive
   resend every 30 s (in case the BIOS took the header back).

## Safety rules

- **Missing sensor → 100 %.** If the source stops reporting (or throws), the fan goes to full speed at
  once, without the step limit.
- **Stale sensor → 100 %.** A reading older than **5 s** counts as missing.
- **Critical temperature → 100 %.** At or above **90 °C** the fan runs at full speed whatever the curve.
- **No reading yet → hands off.** A fan switched to OBSO isn't touched until its source has produced a
  first good reading; until then it stays on BIOS/hub control ("Waiting for sensor").
- **Back to BIOS/hub control** (LibreHardwareMonitor `Control.SetDefault`, `IFanController.RestoreAuto`):
  - when you switch the fan off;
  - when the Fans feature is switched off or the app exits (fans are released first, before the
    hub and sensors close; closing LibreHardwareMonitor also restores every header it changed);
  - before sleep, see below (they're taken again after resume, once the sensor reports);
  - when Windows signs out or shuts down (`SessionEnding`, handled synchronously);
  - on a crash the app can still react to: unhandled exceptions on any thread, and process exit.
- **Nothing is written after a restore.** Once fans are handed back for good (exit, crash, session
  end), the control loop and the device adapters refuse every further write, even from a control step
  that was stuck in a driver call while the restore ran; such a write is handed back again when it
  returns.
- **Stall watchdog.** If no control step finishes for 5 s, the page says "Fan control stalled".
- **Sign-out cancelled.** Fans are handed back as soon as Windows starts signing out. If the sign-out
  is cancelled, fan control stays stopped for this run and the page says to restart the app.

### Sleep

On suspend the control thread is woken and hands every fan back, normally within milliseconds. The app
doesn't hold Windows back while it does (the notification arrives on the UI thread, which must not
block), so the hand-back isn't guaranteed to finish before the machine sleeps. That's acceptable
because on most boards the firmware re-initialises the fan controller on wake (not yet verified on
the NCT6798D), and after resume every fan waits
for a fresh sensor reading before it is taken again (and is re-sent within 30 s by the keep-alive).

### What is not covered: the app killed or the PC losing power

Handing back needs the app to run. If it is killed (Task Manager, `FailFast`, a crash that doesn't
reach the handlers) or the PC loses power, fans keep the last speed the app set until the BIOS takes
over again, which on most boards means a restart.

There is a second effect on motherboard headers: LibreHardwareMonitor records a header's "default"
mode the first time it is changed in a session. After a killed run that mode is our last manual
setting, so "back to Auto" in the next run returns the header to that fixed speed, not to the BIOS
curve, until the PC restarts.

So the app writes a small marker file (`fan-control.active` in `%ProgramData%\ObsoHwAssistant`, an
admin-only folder, because the fans belong to the machine and not to one user) before it first
controls a fan, and deletes it once every fan has been handed back. If the marker is there at start:

- no fan is taken under control, whatever the settings say;
- the Fans page shows "The app was closed while it controlled fans. Motherboard fans may stay at a fixed
  speed until you restart the PC." and the switches stay off until you confirm it;
- a restart of the PC is the only thing that reliably returns headers to the BIOS curve.

The marker is written through a fresh temp file and a move, and never through a link (`SafeFile`, see
[architecture.md](architecture.md#where-files-live)). A marker left in `%APPDATA%\ObsoHwAssistant` by an
older version still counts, and is removed with the new one.
- A hub can only hand back all of its fans at once: releasing one hub fan restores the hub, and the
  hub's other controlled fans are sent again on the next tick.
- Write errors are shown on the fan's card and retried each tick. A device that says it can't set
  speeds (`NotSupportedException`) is marked and never written again.

## Code

- `Obso.HwAssistant.Sdk/Fans`: `FanCurve`, `FanPresets`, `FanCurveFollower` (the control law above,
  pure and unit tested) and `FanController` (the 1 Hz thread, change-only writes, release logic).
- `ObsoHwAssistant/Modules/Fans`: the module (sensor sampling, header and hub adapters, settings,
  marker, sleep and session end) and the page.
- Settings: `Fans.Channels` in `settings.json`, one entry per fan: `Controlled`, `Source`, `Preset`,
  `Custom` points and `IsPump` (null = guessed from the name).
