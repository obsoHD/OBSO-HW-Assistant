# Fan control

The **Fans** page lists every fan the app can drive:

- **Motherboard headers**, through LibreHardwareMonitor's Control sensors (on the ASUS TUF B550M-PLUS
  WIFI this is the Nuvoton NCT6798D Super I/O). Each header shows its paired fan speed.
- **Fan hubs** that implement `IFanController`, once the hub is switched on in **Lighting** (the
  lighting module owns the open device; Fans uses the same object). The Corsair iCUE LINK hub is listed
  but can't set speeds yet ([#23](https://github.com/obsoHD/OBSO-HW-Assistant/issues/23)): its channels
  show "Not supported yet" and are never retried.

## Opt-in

Every fan starts on **Auto**: the BIOS or the hub runs it on its own curve and the app only reads it.
Nothing is written until you switch a fan to **OBSO controls**. Switching it off hands it straight back.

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
  - before sleep (they're taken again after resume, once the sensor reports);
  - on a crash: unhandled exceptions on any thread, and process exit, hand every fan back first.
- A hub can only hand back all of its fans at once: releasing one hub fan restores the hub, and the
  hub's other controlled fans are sent again on the next tick.
- Write errors are shown on the fan's card and retried each tick. A device that says it can't set
  speeds (`NotSupportedException`) is marked and never written again.

## Code

- `Obso.HwAssistant.Sdk/Fans`: `FanCurve`, `FanPresets`, `FanCurveFollower` (the control law above,
  pure and unit tested) and `FanController` (the 1 Hz thread, change-only writes, release logic).
- `ObsoHwAssistant/Modules/Fans`: the module (sensor sampling, header adapter, settings, sleep) and
  the page.
- Settings: `Fans.Channels` in `settings.json`, one entry per fan: `Controlled`, `Source`, `Preset`
  and `Custom` points.
