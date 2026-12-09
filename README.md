<p align="center">
  <img src="docs/assets/obso-logo.png" alt="OBSO" width="120">
</p>

<h1 align="center">OBSO HW Assistant</h1>

<p align="center">
  <b>One light, quiet tray app for your PC's hardware.</b><br>
  Live monitors, CPU power modes, RGB themes and a Discord status board, all in one place, each one
  switchable on or off.
</p>

<p align="center">
  <a href="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/codeql.yml"><img alt="CodeQL" src="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/codeql.yml/badge.svg"></a>
  <img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-8B3DFF">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4">
</p>

<p align="center">
  <img src="docs/assets/screenshots/lighting.png" alt="Lighting page with animated theme previews and detected devices" width="760">
</p>

---

## Why

Hardware tools tend to come one per brand, run in the background all day, and slowly eat memory.
On our own test PC, the RGB suite we relied on grew from about 20 MB to between 1.2 and 3.2 GB of
memory every single day.

OBSO HW Assistant takes the opposite approach:

- **One app** for monitoring, CPU control, lighting and status.
- **Small and steady.** No embedded browser, no per-frame allocations, fixed history size. Pages
  that aren't on screen do no work.
- **Modular.** Every feature can be switched off, and a feature that's off runs nothing.
- **Open.** The lighting SDK, theme format and device contracts are documented so anyone can add
  hardware or themes.

## Features

| | Feature | What you get |
|---|---|---|
| 📈 | **Monitors** | Pin any sensor on your PC as a tile: temperatures, clocks, fan speeds, power, network speed. History charts for the last 5, 15 or 30 minutes. |
| ⚡ | **CPU control** | Silent, Quiet and Power modes through the Windows power plan. Quiet alone took a Ryzen 9 5950X from about 130 W / 80 °C to 57 W / 50 °C at light load. Switches to Power automatically while a Steam or Epic game runs. |
| 🌈 | **Lighting** | Themes and effects (static, breathing, colour cycle, wave, and sensor-driven, e.g. colour by CPU temperature). Import or download theme files. Detects supported RGB devices. *Native drivers are in development, see the roadmap.* |
| 💬 | **Discord status** | Saved statuses on your Discord profile ("Listening to a meeting"), with images and buttons, plus "Playing &lt;game&gt;" while you play. |
| 🧩 | **Tray first** | Live CPU temperature and mode in the tray icon. Click to switch mode, right-click for everything else. |

<p align="center">
  <img src="docs/assets/screenshots/cpu-control.png" alt="CPU control page with Silent, Quiet and Power modes" width="760">
</p>

## Supported hardware

Monitoring works with anything [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
supports (most CPUs, GPUs, motherboards, memory and network adapters; drives are opt-in).

Native lighting and fan drivers, first wave:

| Device | Connection | Status |
|---|---|---|
| Corsair iCUE LINK System Hub (fans, ARGB adapters) | USB `1B1C:0C3F` | 🛠 [Planned](https://github.com/obsoHD/OBSO-HW-Assistant/issues/9) |
| ASUS Aura USB controller (AULA3: board LEDs, ARGB and 12 V headers) | USB `0B05:1939` | 🛠 [Planned](https://github.com/obsoHD/OBSO-HW-Assistant/issues/10) |
| Razer BlackWidow V4 keyboard | USB `1532:0287` | 🛠 [Planned](https://github.com/obsoHD/OBSO-HW-Assistant/issues/11) |
| Razer Basilisk V3 mouse | USB `1532:0099` | 🛠 [Planned](https://github.com/obsoHD/OBSO-HW-Assistant/issues/12) |
| NVIDIA GeForce RTX 50 card lighting | GPU I²C | 🛠 [Planned](https://github.com/obsoHD/OBSO-HW-Assistant/issues/13) |

Want your device supported? Open a [hardware support request](https://github.com/obsoHD/OBSO-HW-Assistant/issues/new?template=hardware_support.yml)
with its hardware ids.

## Roadmap

| Milestone | What's in it |
|---|---|
| [**v0.2 Modular platform**](https://github.com/obsoHD/OBSO-HW-Assistant/milestone/1) | Feature modules with on/off switches, custom monitors, lighting SDK and themes, security hardening, docs. |
| [**v0.3 Lighting drivers**](https://github.com/obsoHD/OBSO-HW-Assistant/milestone/2) | Render engine with conflict detection, then native drivers for the hardware above. |
| [**v0.4 Fan control**](https://github.com/obsoHD/OBSO-HW-Assistant/milestone/3) | One fan-curve system across hubs and the motherboard, and a community theme catalog. |

## Install

Ready-made releases start with v0.2. Until then, build from source:

```powershell
git clone https://github.com/obsoHD/OBSO-HW-Assistant.git
cd OBSO-HW-Assistant
dotnet publish src/ObsoHwAssistant -c Release -o publish
```

Then copy the `publish` folder to **`C:\Program Files\OBSO HW Assistant`** and run
`ObsoHwAssistant.exe`. Installing under Program Files matters because the app runs with admin rights
(see [Security](#security)).

**Requirements:** Windows 10 or 11, the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0),
and for sensors the PawnIO driver, which the [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) installer sets up.

Coming from **CPU Mode**? Your settings and start-with-Windows choice move over automatically on
first launch.

## Themes

Themes are small JSON files: a palette, an effect, a speed. Six are built in (OBSO Violet, Arctic,
Ember, Aurora, Studio White, Thermal). Make your own with [docs/themes.md](docs/themes.md).

```json
{
  "schema": 1,
  "id": "thermal",
  "name": "Thermal",
  "palette": ["#2979FF", "#00E5FF", "#00E676", "#FFEA00", "#FF1744"],
  "effect": "sensor",
  "sensor": "cpu.temp",
  "sensorMin": 35,
  "sensorMax": 85
}
```

## For developers

```powershell
dotnet build ObsoHwAssistant.slnx
dotnet test ObsoHwAssistant.slnx
```

- [docs/architecture.md](docs/architecture.md): modules, the main loop, the lighting SDK, how to add
  a feature or a driver.
- [CONTRIBUTING.md](CONTRIBUTING.md): workflow and project rules.
- `Obso.HwAssistant.Sdk` is a plain .NET library with no UI, so effects, themes and drivers can be
  built and unit-tested on their own.

## Security

The app runs with administrator rights, so it's built defensively: no runtime plugin loading, themes
are validated data, downloads are https-only and size-capped, and every push is scanned for secrets
and with CodeQL. Report vulnerabilities privately; see [SECURITY.md](SECURITY.md).

## License

The license hasn't been chosen yet ([#7](https://github.com/obsoHD/OBSO-HW-Assistant/issues/7)).
Until it is, all rights are reserved: you're welcome to read the code and open issues, but please
don't redistribute it.

The OBSO name and logo belong to OBSO Digital s.r.o. and aren't covered by any code license.

---

<p align="center">
  Made by <b>OBSO Digital s.r.o.</b>
</p>
