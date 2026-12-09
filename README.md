<p align="center">
  <img src="docs/assets/obso-logo.png" alt="OBSO" width="120">
</p>

<h1 align="center">OBSO HW Assistant</h1>

<p align="center">
  <b>Hardware monitor and RGB control for Windows, in one light tray app.</b><br>
  See every temperature, fan speed and clock on your PC, and run your lighting without a
  heavyweight RGB suite in the background.
</p>

<p align="center">
  <a href="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/codeql.yml"><img alt="CodeQL" src="https://github.com/obsoHD/OBSO-HW-Assistant/actions/workflows/codeql.yml/badge.svg"></a>
  <img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-8B3DFF">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4">
</p>

<p align="center">
  <img src="docs/assets/screenshots/lighting.png" alt="Lighting page: the active theme and a gallery of animated theme previews" width="760">
</p>

---

## Why

RGB and monitoring tools tend to come one per brand, run all day, and slowly eat memory. On our own
PC, the RGB suite we relied on grew from about 20 MB to between 1.2 and 3.2 GB of memory every
single day.

OBSO HW Assistant is an open, lightweight alternative to SignalRGB-style suites:

- **Small and steady.** No embedded browser, no per-frame allocations, a fixed history size. Pages
  that aren't on screen do no work.
- **One app** for sensors and lighting, instead of a vendor app per device.
- **Modular.** Every feature can be switched off, and a feature that's off runs nothing.
- **Open.** The lighting SDK, theme format and device contracts are documented, so anyone can add
  hardware or themes.

## Monitors

- Pin **any sensor** on your PC as a tile: CPU and GPU temperatures, fan speeds, clocks, voltages,
  power draw, memory use, network speed. Drives are opt-in.
- Search, rename, reorder and remove tiles; your layout is saved.
- History charts for temperature, power and fans over the last 5, 15 or 30 minutes.
- Live CPU temperature right in the tray icon.

Sensor support comes from [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor),
so most CPUs, GPUs and motherboards work out of the box.

## Lighting

- **Every part can differ**: one theme can paint the keyboard solid red, run gold comets around the
  fans and make the GPU beat, instead of every device showing the same thing.
- **55 themes in 7 groups**: OBSO, Nature, Ambient, Party, Neon, Seasonal and Sensor. Fireplace,
  Thunderstorm, Ocean, Aurora, Starry Night, Lava Lamp, Disco Fever, Popcorn, Fireworks, Synthwave,
  Matrix, Christmas Lights and more.
- **25 effects**: classics (static, breathing, cycle, wave, rainbow), nature (fire, candle, lightning,
  rain, ocean, aurora, twinkle, sunrise, lava), motion (comet, scanner, ripple, plasma, bouncing balls),
  party (disco, popcorn, fireworks, emergency lights, heartbeat), and **sensor-driven** colour that
  follows a reading, e.g. blue when the CPU is cool, red when it's hot.
- **Light on your PC**: every effect is a pure function that allocates no memory while it runs; the
  test suite checks this for each one.
- **Community catalog**: **Get more themes** lists reviewed community themes with a live preview and
  one-click install. Files are checked against a SHA-256 before saving, and the app only goes online
  while that window is open. Share yours with a pull request ([docs/themes.md](docs/themes.md)).
- **Bring your own**: import a theme file or download one from a link. Themes are plain data, so a
  theme can't run anything on your PC. Make your own with [docs/themes.md](docs/themes.md).
- **One light engine**: a single background thread paints every device, at 30 fps for animations
  and twice a second for still colours, and allocates no memory per frame. Lights go off when the PC
  sleeps (and, if you like, when it's locked).
- **No fighting over devices**: if SignalRGB, Synapse, iCUE, Armoury Crate or OpenRGB is using a
  device, the app leaves it alone and tells you which program to close, instead of both flickering.
- **Take over, and hand back**: one click stops only another program's *lighting* parts (for
  example ASUS's Aura lighting service, not Armoury Crate itself), after showing exactly what will
  be stopped. Everything is recorded and handed back on request, when Lighting is turned off, or on
  uninstall. Windows Dynamic Lighting can be switched off for OBSO the same way.
- **Device detection**: shows which supported RGB devices are plugged in and what state each is in.

<p align="center">
  <img src="docs/assets/screenshots/effects.png" alt="Every built-in theme on a 48-LED strip, time running downwards" width="760"><br>
  <sub>Every built-in theme on a 48-LED strip, with time running downwards.</sub>
</p>

> **Status:** themes, effects and previews work today. Native drivers are in **preview**: they are
> tested against simulated devices only, and nothing is sent to a device until you switch it on in
> the device list. Drivers whose protocol isn't confirmed yet stay off entirely until they pass a
> hardware test ([#23](https://github.com/obsoHD/OBSO-HW-Assistant/issues/23)).

### Supported RGB hardware

First wave of native drivers:

| Device | Connection | Status |
|---|---|---|
| Corsair iCUE LINK System Hub (LINK fans, ARGB adapters) | USB `1B1C:0C3F` | 🧪 [Preview: lighting tested on one QX fan](https://github.com/obsoHD/OBSO-HW-Assistant/issues/9). A cooling guard refuses hubs with a pump or unknown device and hands the hub back to its own fan curves if a fan nearly stops |
| ASUS Aura USB controller (AULA3: board LEDs, ARGB and 12 V headers) | USB `0B05:1939` | 🧪 [Preview, needs testing](https://github.com/obsoHD/OBSO-HW-Assistant/issues/10) |
| Razer BlackWidow V4 keyboard | USB `1532:0287` | 🧪 [Preview, needs testing](https://github.com/obsoHD/OBSO-HW-Assistant/issues/11) |
| Razer Basilisk V3 mouse | USB `1532:0099` | 🧪 [Preview, needs testing](https://github.com/obsoHD/OBSO-HW-Assistant/issues/12) |
| Gainward GeForce RTX 5080 Phoenix card lighting | GPU I²C `0x49` | 🧪 [Preview, needs testing](https://github.com/obsoHD/OBSO-HW-Assistant/issues/13) |
| Gigabyte GeForce RTX 3060 Ti (Gaming OC, Eagle, Vision families) | GPU I²C | 🧪 [Preview, needs testing](https://github.com/obsoHD/OBSO-HW-Assistant/issues/30) |
| Gigabyte RTX 3060 Ti AORUS Master / Elite, and Gaming OC Pro Rev 1.0 (`2486:405E`) | GPU I²C | ⏳ [Planned: held back until hardware-tested](https://github.com/obsoHD/OBSO-HW-Assistant/issues/30) |
| ASRock B450 Gaming K4 (Polychrome) | SMBus `0x6A` | ⏳ [Planned: driver written, needs an SMBus host and a hardware test](https://github.com/obsoHD/OBSO-HW-Assistant/issues/29) |

How we know what to send: [docs/research/signalrgb.md](docs/research/signalrgb.md) has the protocol
notes for these devices, and why SignalRGB itself is so heavy;
[docs/research/asrock-polychrome.md](docs/research/asrock-polychrome.md) covers ASRock's SMBus controller.

Want your device supported? Open a [hardware support request](https://github.com/obsoHD/OBSO-HW-Assistant/issues/new?template=hardware_support.yml)
with its hardware ids.

## Fans

- **Fan curves** for motherboard fan headers (through LibreHardwareMonitor, e.g. Nuvoton NCT6798D)
  and fan hubs, each following CPU, GPU, a motherboard probe or a hub (liquid) probe.
- Silent, Balanced and Performance presets, or your own curve of 2 to 8 points with a live chart.
- **Opt-in and safe**: every fan stays on its BIOS or hub curve until you switch it to OBSO. Never
  below 20 % (pumps never below 70 %), 100 % if its sensor stops reporting or reaches 90 °C, and back
  to BIOS or hub control on exit, sleep, sign-out, a crash or when you switch it off. If the app is
  killed while it controls fans, it says so at the next start and waits for you before taking them
  again. See [docs/fans.md](docs/fans.md).

> **Status:** preview. Motherboard headers work through LibreHardwareMonitor; Corsair iCUE LINK hub
> fans are shown once the hub is lit, but setting their speeds is [not supported yet](https://github.com/obsoHD/OBSO-HW-Assistant/issues/23).

## Extras

Turn these on in **Settings → Features** if they fit your setup. They're off by default.

| Extra | What it does |
|---|---|
| **CPU power modes** | Caps CPU boost through the Windows power plan: Silent, Quiet or Power. Built for a desktop that ran hot and loud at idle; on a Ryzen 9 5950X at light load, Quiet took it from about 130 W / 80 °C to 57 W / 50 °C. Switches to full power automatically while a Steam or Epic game runs. |
| **Discord status** | Saved statuses on your Discord profile ("Listening to a meeting") with images and buttons, plus "Playing &lt;game&gt;" while you play. Needs your own Discord application id. |

<p align="center">
  <img src="docs/assets/screenshots/features.png" alt="Settings: core features and extras, each with an on/off switch" width="760">
</p>

## Roadmap

| Milestone | What's in it |
|---|---|
| [**v0.2 Modular platform**](https://github.com/obsoHD/OBSO-HW-Assistant/milestone/1) | Switchable features, custom monitors, lighting SDK and themes, security hardening, docs. |
| [**v0.3 Lighting drivers**](https://github.com/obsoHD/OBSO-HW-Assistant/milestone/2) | Render engine with conflict detection, then native drivers for the hardware above. |
| [**v0.4 Fan control**](https://github.com/obsoHD/OBSO-HW-Assistant/milestone/3) | One fan-curve system across hubs and the motherboard, and a community theme catalog. |

## Install

Releases come as a Windows installer on [GitHub Releases](https://github.com/obsoHD/OBSO-HW-Assistant/releases)
(`ObsoHwAssistant-Setup-<version>.exe`, with a portable zip and a `SHA256SUMS.txt` next to it). The
installer puts the app in `C:\Program Files\OBSO HW Assistant`, which matters because the app runs with
admin rights (see [Security](#security)). Check the download against `SHA256SUMS.txt` if you like.

To build from source instead:

```powershell
git clone https://github.com/obsoHD/OBSO-HW-Assistant.git
cd OBSO-HW-Assistant
dotnet publish src/ObsoHwAssistant -c Release -o publish
```

Then copy the `publish` folder to **`C:\Program Files\OBSO HW Assistant`** and run
`ObsoHwAssistant.exe`. Installing under Program Files matters because the app runs with admin rights
(see [Security](#security)).

**Requirements:** Windows 10 or 11, the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0),
and for sensors the PawnIO driver, which the [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
installer sets up.

## Troubleshooting

**"Couldn't save settings: the settings folder is redirected to a location OBSO can't trust"**

The app runs as administrator, so it only writes your settings where a normal program running as you
could write anyway. Your `%APPDATA%` folder (usually `C:\Users\<you>\AppData\Roaming`) points
somewhere else, through a junction, a moved `C:\Users`, a `subst` or mapped drive, or a changed
AppData location, and the folder it really points to, shown in the message, is not one that OBSO can
trust: it is on a network share or a removable drive, inside Windows, Program Files or ProgramData,
or outside your user folder and either not owned by you or not writable by you.

- Keep `%APPDATA%` inside your own user folder (any location there works), or point it at a folder
  on a local drive you own, for example `D:\Users\<you>\AppData\Roaming`
  created by your own account, not from an elevated command prompt (folders made by an administrator
  are owned by Administrators).
- Or make your account the owner: in that folder's **Properties → Security → Advanced**, change the
  owner to your account and give it Full control. Don't do this for folders under Windows, Program
  Files or ProgramData.
- Restart OBSO HW Assistant afterwards. If the link was changed while the app was running, a restart is
  all it takes: the app checks where `%APPDATA%` really is once at start and refuses any change after.

Until then the app runs on default settings and saves nothing.

## For developers

```powershell
dotnet build ObsoHwAssistant.slnx
dotnet test ObsoHwAssistant.slnx
```

- [docs/architecture.md](docs/architecture.md): modules, the main loop, the lighting SDK, how to add
  a feature or a driver.
- [docs/themes.md](docs/themes.md): the theme file format.
- [docs/fans.md](docs/fans.md): fan curves and the safety rules.
- [CONTRIBUTING.md](CONTRIBUTING.md): workflow and project rules.
- `Obso.HwAssistant.Sdk` is a plain .NET library with no UI, so effects, themes and drivers can be
  built and unit-tested on their own.

## Security

The app runs with administrator rights, so it's built defensively: no runtime plugin loading, themes
are validated data, downloads are https-only and size-capped, and every push is scanned for secrets
and with CodeQL. Report vulnerabilities privately; see [SECURITY.md](SECURITY.md).

## License

**[PolyForm Noncommercial 1.0.0](LICENSE.md).** In plain words:

- ✅ Use it, study it, change it and share it for **personal and other noncommercial** purposes.
  Charities, schools and public institutions can use it too.
- ❌ **No commercial use**: you may not sell it, bundle it into a paid product, or use it to run a
  business, without a separate license from OBSO Digital s.r.o.

Want to use it commercially? Contact OBSO Digital through
[GitHub](https://github.com/obsoHD). Third-party components keep their own licenses; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

The OBSO name and logo belong to OBSO Digital s.r.o. and aren't covered by any code license.

---

<p align="center">
  Made by <b>OBSO Digital s.r.o.</b>
</p>
