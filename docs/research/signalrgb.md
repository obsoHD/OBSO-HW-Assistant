# What we learned from SignalRGB

Read-only study of SignalRGB 2.5.86 as installed on our own PC (December 2026), done to make our
app work with the same hardware. **No SignalRGB code is copied into this project.** Its device
plugins carry no license that allows reuse, so we only take protocol *facts* (which bytes a device
expects) and write our own implementation. The same protocols are also described by the
open-source OpenRGB project.

## Why it uses so much memory

| | SignalRGB | OBSO HW Assistant |
|---|---|---|
| UI | Qt QML + **QtWebEngine (Chromium)** | WPF |
| Effects | HTML pages drawn on a canvas by a **second web engine** (Ultralight/WebKit) | C# functions, no browser |
| Device drivers | ~480 JavaScript files, a JS engine per device | Compiled C# drivers |
| Disk | ~1.9 GB (two app versions side by side + 450 MB of update packages) | A few MB |
| Memory | 1.2 GB private 30 s after start; one session grew ~150–200 MB per hour | Flat by design: no allocation per frame (tested) |
| Extras | Telemetry (Statsig, Firebase, Sentry), OCR, video decoding, WebRTC, 10 MB log files | None |

## How it is put together

- **Updates**: Squirrel installer packages from its own release server; old versions are kept.
- **Device plugins** are JavaScript modules, bundled with the app and refreshed from a CDN built
  from a public GitLab repo, with a manifest of commit hashes and checksums. Each plugin declares:
  - USB vendor and product ids, and which HID interface/usage it talks to;
  - an LED grid (size, LED names, a grid cell per LED);
  - user settings;
  - `Initialize`, `Render` (every frame) and `Shutdown` functions.
- **GPU and RAM lighting** go over SMBus/I²C. For NVIDIA cards it uses NvAPI's I²C, and it caches
  which address answered during a scan.
- **Effects** are HTML files with a 320×200 canvas and `<meta>` tags that become settings.
- **Layout**: every device has a position and scale on that one canvas, and each LED takes the
  colour of the pixel under it. That is why one effect flows across all devices.
- **Settings** live in the Windows registry.
- A system service handles the privileged hardware access.

## Worth copying (as ideas)

- Data-driven device tables: product id → layout, LEDs per packet, endpoint.
- One shared canvas with per-device position and scale, so effects travel across devices (#26).
- A shutdown colour, and going dark on sleep (done in our engine).
- Re-initialising devices after wake (done: rescan on resume).
- Coexisting with iCUE through Corsair's shared mutex.
- Selectable colour order for ASUS ARGB headers, because boards differ.
- Drivers updated separately from the app. We won't load code at runtime (see SECURITY.md); data
  tables could be updated that way instead.

## Not worth copying

- Browser engines for UI and effects.
- A script engine per device.
- Telemetry.
- Keeping old versions on disk.
- Scanning dozens of GPU I²C addresses at every start.
- A fixed 11-second wait when starting the Corsair hub.

## Protocol notes for our hardware

Facts only, in our own words. Where they came from: the named SignalRGB plugin file (path relative
to its `Plugins` folder). Writing wrong bytes to some of these devices can make them misbehave;
drivers must identify the device first and stick to these commands.

### Razer BlackWidow V4 (USB 1532:0287) and Basilisk V3 (1532:0099)

Source: `Razer/Razer_Modern_Keyboard.js`, `Razer/Razer_Modern_Mouse.js`.

- **Transport**: HID feature reports on interface 3, 91 bytes including report id 0.
- **Packet layout**:

  | Byte | Meaning |
  |---|---|
  | 1 | Status |
  | 2 | Transaction id |
  | 3–5 | Zero |
  | 6 | Data size |
  | 7 | Command class |
  | 8 | Command id |
  | 9… | Arguments |
  | 89 | XOR of bytes 3–88 |

- **Replies**: read the feature report about 10 ms after writing. Status 2 = ok, 1 = busy,
  3 = failed, 4 = timeout, 5 = not supported.
- **Transaction id**: found by asking for the serial number (class 0x00, id 0x82) with candidate
  ids until one answers. The BlackWidow V4 uses a rolling counter 0x80–0x9F in byte 2.
- **Software mode**: class 0x0F id 0x02 with the "custom frame" effect. **Frames**: class 0x0F
  id 0x03, arguments = row, last column, then RGB triples.
- **BlackWidow V4**: 7 rows of up to 23 LEDs; 106 keys including macro and media keys, plus 18
  underglow LEDs.
- **Basilisk V3**: one packet of 11 LEDs (logo, wheel, 5 left and 4 right underglow). It also needs
  the device mode set to software (class 0x00 id 0x04, 0x03), and back to hardware (0x00) on exit.
- **Hand back on exit**: switch the lighting back to a hardware effect.

### Corsair iCUE LINK System Hub (USB 1B1C:0C3F)

Source: `Corsair/Modern_Corsair/Corsair_ICUE_Link_Hub.js` ("Bragi" protocol).

- **Transport**: HID interface 0, usage page 0xFF42, packet size taken from the HID descriptor
  (512 + report id). The hub's device id is 0x01.
- **Commands**:

  | Command | Id |
  |---|---|
  | set property | 0x01 |
  | get property | 0x02 |
  | close handle | 0x05 |
  | write endpoint | 0x06 |
  | stream endpoint (continuation) | 0x07 |
  | read endpoint | 0x08 |
  | open endpoint | 0x0D |
  | ping | 0x12 |

- **Mode**: property 0x03 (1 = hardware, 2 = software).
- **Endpoints**:

  | Endpoint | Id |
  |---|---|
  | Lighting | 0x22 |
  | Fan RPM | 0x17 |
  | Fan speeds | 0x18 |
  | Temperatures | 0x21 |
  | LED count of 3-pin adapters | 0x20 |
  | Child devices | 0x36 |

- **Lighting frame**: open the lighting endpoint on handle 0, write a length-prefixed payload of
  RGB for every child device's LEDs in order, then continue in more packets about 1 ms apart.
- **LEDs per child**: QX fan 34, LX 18, RX 8.
- **On our PC**: the hub reports one LS adapter (22 LEDs, 2 sections).
- **Startup**: close stale handles first. Respect Corsair's shared mutex so iCUE and we don't
  collide.
- **Hand back on exit**: hardware mode.

### ASUS Aura USB controller (USB 0B05:1939, "AULA3")

Source: `Asus/Motherboard Controllers/Asus_Motherboard_Controller.js`.

- **Transport**: HID interface 2, 65-byte reports starting with 0xEC.
- **Queries**:
  - 0x82 returns the firmware name. Ours is AULA3-AR42-0222 on a TUF GAMING B550M-PLUS WIFI.
  - 0xB0 returns the configuration: the number of ARGB headers, mainboard LEDs and 12 V headers.
    Ours has 1 ARGB header, 3 board LEDs and 2 × 12 V headers.
- **Direct mode**: one setup command, then direct mode per channel.
- **Frame**: command 0x40 with channel, start index, count, up to 20 LEDs per packet; the last
  packet sets an "apply" flag.
  - ARGB headers are channels 0…n−1, up to 120 LEDs each.
  - Board LEDs and 12 V headers share channel 4.
- **Colour order**: varies by board, so make it a setting.
- **Hand back on exit**: none; only a final colour.

### GPU: Gainward RTX 5080 Phoenix (PCI 10DE:2C02, subsystem 10B0:F323)

Source: `PNY/PNY_Turing_Ampere_GPU_Controller.js` (Gainward/Palit share PNY's registers).

- **Transport**: SMBus byte writes over the card's I²C (NvAPI), address 0x49.
- **Setup**:

  | Register | Value | Meaning |
  |---|---|---|
  | 0xE0 | 0x00 | Control |
  | 0x60 | 0x01 | Direct mode |
  | 0x6F | 0x64 | Brightness 100 |

- **Per frame**: registers 0x6C/0x6D/0x6E = R/G/B. Single zone in direct mode.
- **Caution**: wrong I²C writes can damage hardware, so only write to this address after matching
  the exact subsystem id.
