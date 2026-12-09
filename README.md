# OBSO HW Assistant

(Formerly *CPU Mode*.)

Windows tray app for a Ryzen desktop that's loud at idle: switches CPU boost behaviour, shows live
temps in the tray, graphs history, auto-switches to full power for games, and can show a custom
Discord activity.

## Modes

Set through the active power plan's *Maximum processor state* (AC):

| Mode   | Max state | Effect                         |
|--------|-----------|--------------------------------|
| Silent | 80%       | Boost off, clocks capped       |
| Quiet  | 99%       | Boost off, base clock          |
| Power  | 100%      | Full boost                     |

On a 5950X at light load, Quiet measured ~57 W / 50 °C vs ~130 W / 80 °C with boost on.

## Features

- Tray icon shows CPU temp (top) and mode as a 1–3 step bar (bottom). Click cycles mode,
  double-click opens the window.
- Overview: mode cards, live tiles, 5/15/30 min history charts with hover.
- Auto Power while a Steam/Epic game runs; restores the previous mode afterwards unless you changed
  it while playing. Extra/ignored exe names in Settings.
- Discord Rich Presence with editable text, images (https URLs), buttons, activity type, and live
  placeholders: `{mode} {game} {cpu_temp} {cpu_power} {cpu_load} {gpu_temp} {gpu_load} {fan}`.
- Start with Windows via a logon scheduled task (the app needs admin for sensors).

## Build

```
dotnet publish src/ObsoHwAssistant -c Release -o publish
```

Requires the .NET 10 desktop runtime and the PawnIO driver (installed by LibreHardwareMonitor) for
CPU/motherboard sensors. Settings live in `%APPDATA%\ObsoHwAssistant\settings.json`.

`tools/make-icon.ps1` regenerates `src/ObsoHwAssistant/Assets/app.ico`.
