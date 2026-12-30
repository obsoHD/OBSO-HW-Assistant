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

- **Transport**: HID feature reports on interface 3, 91 bytes including report id 0. **Confirmed on
  our rig (probe)**: MI_03 is one collection with 91-byte feature reports on both devices (usage
  0001:0000 on the keyboard, 000C:0001 on the mouse); see [probe-our-rig.md](probe-our-rig.md).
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
- **Basilisk V3**: one packet of 11 LEDs (logo, wheel, 5 left and 4 right underglow). SignalRGB
  also sets the device mode to software (class 0x00 id 0x04, 0x03), and back to hardware (0x00) on exit.
  We don't: on our rig software mode stopped the buttons and wheel (#75), so it stays in
  hardware mode. That frames show in hardware mode is still to be confirmed (#23).
- **Hand back on exit**: switch the lighting back to a hardware effect.

### Corsair iCUE LINK System Hub (USB 1B1C:0C3F)

**Status: planned.** The driver exists but the app does not open the hub until a hardware test
(#23); see "Cooling risk" below.

Sources, checked December 2026:

- **[S]** SignalRGB 2.5.86 plugin `Corsair/Modern_Corsair/Corsair_ICUE_Link_Hub.js` ("Bragi"
  protocol). The areas cited are its `ModernCorsairProtocol` class (command, property, handle,
  endpoint and data-type tables; the `SetProperty`, `OpenHandle`, `CloseHandle`, `ReadFromEndpoint`,
  `ReadFromEndpointMultiple`, `WriteToEndpoint`, `SendRGBData`, `WriteLighting`, `StreamLighting`,
  `CheckError`, `FetchFanRPM`, `FetchTemperatures` and `SetFanSpeeds` methods) and the plugin's own
  `Validate`, `Initialize`, `Shutdown`, `fetchLinkDevices` and `findLinkAdapterStrips` functions.
- **[O]** OpenRGB, `Controllers/CorsairICueLinkController/` on gitlab.com/CalcProgrammer1/OpenRGB:
  `CorsairICueLinkProtocol.h` (command bytes, data types, buffer sizes, device table) and
  `CorsairICueLinkController.cpp` (how requests are built and replies parsed).

Every constant the driver uses (`BragiProtocol.cs`, `LinkHubDevice.cs`, `LinkHubDriver.cs`):

| Fact | Value we use | Source |
|---|---|---|
| USB vendor / product | 1B1C / 0C3F | [S] plugin vendor id and product list |
| HID collection | interface 0, usage page 0xFF42, usage 0x01 | [S] `Validate`. **Confirmed on our rig (probe)**: MI_00 is FF42:0001 |
| Report size | from the HID descriptor (512 + report id) | [S] `FindBufferLengths`; [O] 513-byte write buffer. **Confirmed on our rig (probe)**: 513-byte input and output reports, unnumbered (report id 0) |
| Smallest report we accept | 64 | ours (a safety floor, not a protocol fact) |
| Hub device id | 0x01 | [S] every call in `Initialize` passes 0x01; [O] byte 2 of every request is 0x01 |
| Request header | byte 0 report id 0, byte 1 zero, byte 2 device id, byte 3 command, arguments from byte 4 | [S] all request builders; [O] request builder |
| Commands | set property 0x01, get property 0x02, close handle 0x05, write endpoint 0x06, stream (continuation) 0x07, read endpoint 0x08, check handle 0x09, open endpoint 0x0D, ping 0x12 | [S] command table; [O] protocol header (all but 0x09 and 0x12) |
| Mode property | 0x03; 1 = hardware, 2 = software | [S] property and mode tables; [O] software/hardware mode commands |
| Set property arguments | property, 0x00, value as 3 bytes little-endian | [S] `SetProperty`; [O] mode commands |
| Get property arguments | property as 2 bytes little-endian | [S] `ReadProperty` |
| Handles | 0 lighting, 1 background, 2 auxiliary | [S] handle table |
| Open endpoint arguments | handle, endpoint | [S] `OpenHandle`; [O] open commands |
| Close handle arguments | 0x01, then the handle | [S] `CloseHandle`; [O] close command |
| Read endpoint argument | handle | [S] `ReadFromEndpoint`; [O] read command |
| Endpoints | fan RPM 0x17, fan speeds 0x18, LEDs on 3-pin adapters 0x20, temperatures 0x21, lighting 0x22, child devices 0x36 | [S] endpoint table; [O] all but 0x20 |
| Write endpoint layout | handle, length (4 bytes LE), data type (2 bytes LE), data | [S] `WriteToEndpoint`, `WriteLighting` (9-byte header); [O] same order |
| Length counts the data type bytes | yes (+2) | [S] the data type is inserted before the length is taken; [O] length is data + 2 |
| Stream (continuation) layout | handle, then data (5-byte header) | [S] `StreamLighting`, `SendRGBData` |
| Data type of a lighting frame | 0x0012 | [S] data-type table, `SendRGBData`; [O] set-colour data type |
| Data type of a fan speed write | 0x0007 | [S] `SetFanSpeeds`; [O] set-speed data type |
| Lighting frame | open endpoint 0x22 on handle 0 and leave it open; RGB triples for every lit child in hub order | [S] `SendRGBData`; [O] |
| Lighting flag | device id OR 0x08 on the **first** packet of a frame only | [S] `WriteLighting`. [O] never sets it. **Unconfirmed whether it is needed — verify in #23** (code TODO) |
| Continuation packets | plain device id | [S] `StreamLighting`; [O] |
| Reply after a continuation | we wait for one | [O] reads a reply after every packet; [S] doesn't read. **Unconfirmed — verify in #23** (code TODO) |
| Status "ok" | 0 | [S] `CheckError` treats 0 as no error |
| LEDs per child | QX fan (type 0x01) 34, LX fan (0x02) 18, RX RGB MAX (0x03) 8 | [O] device table |
| LS adapter | type 0x05; its LED count comes from endpoint 0x20, not the type | [O] device table (type 5, adapter model, 0 LEDs); [S] `fetchLinkDevices` treats type 5 as the ARGB adapter |
| Child record | 8 bytes, type at +2, model at +3, id length at +7, then the id; id length 0 = empty port | [O] child list parser |
| Readings (0x17, 0x21) | count, then per channel 3 bytes with the value (16-bit LE) in bytes 1–2; temperature in tenths of °C | [S] `FetchFanRPM`, `FetchTemperatures` |
| Fan speed record | channel, 0x00, percent, 0x00 after the data type and a count | [S] `SetFanSpeeds`. **Not sent by us yet** (`SetDuty` refuses until #23) |
| Timeouts | 500 ms per reply, 100 ms when closing handles that may not be open | ours |

**Unconfirmed — verify in #23** (each has a TODO in the code; behaviour not changed on guesses):

- **Reply layout.** **Settled by the probe (confirmed on our rig, [probe-our-rig.md](probe-our-rig.md)):**
  the hub's reports are 512 bytes plus report id 0, and our buffers (like [S]'s 513-byte reads) carry
  the id at index 0, while [O]'s 512-byte reads have it stripped by hidapi. Both sources therefore
  agree, in our numbering: status at 4, data type at 5–6, payload from 7. `BragiProtocol` now uses
  those offsets. Still unconfirmed: the command echo (we check byte 3, mirroring the request's
  command byte; no source checks an echo) and the payload offset of follow-up reads (below). A wrong
  guess fails safely: the hub doesn't open. The entry stays planned for the cooling risk.
- **Child list header.** [O] has the records straight after the count; we expect a count and a
  reserved byte. [S] scans the reply for records instead of parsing it.
- **Second read of a long child list.** We take its payload from byte 4, as [S] does (it
  drops the first 4 bytes of the second read). That is where a first read has its status byte, so
  follow-up reads carry no status: the driver checks only that the reply answers the read and has
  a payload, never the status (neither [S] nor [O] checks one there). Still unconfirmed until #23.
- **Reading status byte.** We treat a non-zero first byte of a reading as "no reading"; [S] ignores it.
- **3-pin adapter LEDs (0x20).** We read a count and 16-bit LED counts; [S] scans for
  "sections, 0, LED count" groups instead.
- **Plain RX RGB fans.** [O] lists them as type 0x0F (8 LEDs); we don't know that type yet, so they
  get no zone (and the TODO notes that unknown lit types would shift later children).
- **Handle 2 for reads.** [S] reads endpoints on handles 0 and 1 and names 2 "auxiliary"; [O] uses 1.
- **Mutex.** [S] says it uses Corsair's shared mutex; its name is not in the plugin.

**Cooling risk.** In software mode the hub may stop running its stored fan and pump curves. [S]
keeps writing fan speeds the whole time it holds the hub in software mode (a state machine that sets
speeds, polls temperatures and polls RPM), lets the fans spin up in hardware mode before taking over,
and hands back hardware mode on shutdown. That is why the entry stays planned until #23 shows what
the fans do in software mode without speed writes.

- **Hand back on exit**: hardware mode ([S] `Shutdown`; [O] on close).
- **On our PC**: the hub reports one LS adapter (22 LEDs, 2 sections).

### GPU: Gigabyte RTX 3060 Ti cards (PCI 10DE:2486 / 2489 / 24C9, subsystem 1458:xxxx)

Sources, checked December 2026:

- **[S1]** SignalRGB 2.5.86 plugin `GigaByte/Gigabyte_Gen1_GPU.js` ("Gigabyte Vision GPU",
  single zone): its probe function `GigabyteVisionGpuCheck`, the register and mode tables, the
  `determineWriteLength`, `setMode` and `WriteRGB` methods, and the card list (PCI and subsystem ids
  with the controller address).
- **[S2]** SignalRGB 2.5.86 plugin `GigaByte/Gigabyte_Gen2_GPU.js` ("Gigabyte Master GPU",
  multi-zone): its probe function and `Scan`, `setMode`, `UpdateStandardLED`, `BuildLEDs`,
  `WriteBlockSafe`, the per-LED card library and the card list.
- **[O]** OpenRGB `Controllers/GigabyteRGBFusionGPUController/GigabyteRGBFusionGPUController.cpp`
  (single zone) and `Controllers/GigabyteRGBFusion2GPUController/GigabyteRGBFusion2GPUController.cpp`
  (multi-zone).

| Fact | Value we use | Source |
|---|---|---|
| Transport | block writes with no register byte, over the card's I²C (NvAPI) | [S1], [S2] (writes "without register") |
| Probe | write 0xAB padded to the packet length, read 4 bytes; valid if byte 0 is 0xAB and byte 1 is 0x10, 0x11, 0x12 or 0x14 | [S1], [S2] `GigabyteVisionGpuCheck`. [O] has no probe |
| Probe on every listed address | yes, no exceptions | ours. [S2] skips the probe for address 0x50; none of our entries lists 0x50, and we don't skip it |
| Mode command | 0x88 | [S1], [S2] register tables |
| Colour command | 0x40 | [S1], [S2] register tables |
| Static mode | 0x01 | [S1], [S2] mode tables |
| Single zone: mode packet | 0x88, 0x01, speed 0x05, brightness 0x63 | [S1] `setMode`; [O] same order (mode, speed, brightness) |
| Single zone: colour packet | 0x40, R, G, B | [S1] `WriteRGB`; [O] |
| Single zone: packet length | 8 bytes at addresses 0x32 and 0x62, else 4, zero padded | [S1] `determineWriteLength`; [O] pads to 8 at 0x62 |
| Multi zone: mode packet | 0x88, 0x01, speed 0x06, brightness 0x63, 0x08, zone number counted **from 1** | [S2] `setMode` called with the LED index + 1 from `UpdateStandardLED`; [O] zone + 1 in byte 5 |
| Multi zone: flag 0x08 in the mode packet | sent | [S2]. [O] sends 0 for static mode. **Unconfirmed which the card needs — verify on hardware** (#23) |
| Multi zone: colour packet | 0x40, R, G, B, zone counted **from 0** | [S2] `UpdateStandardLED`. [O] uses other registers for zones 0–2 and a 1-based zone in this packet. **Unconfirmed — verify on hardware** (#23) |
| Multi zone: packet length | always 8 | [S2] `WriteBlockSafe`; [O] |
| Multi zone: zones without a list | 4 ("Zone 1" … "Zone 4") | [S2] `BuildLEDs` for cards without a per-LED layout |
| Multi zone: at most 8 zones | 8 | ours (a sanity cap) |

Cards and addresses (all from the card lists in [S1] and [S2]):

| Card | PCI device | Subsystem | Address(es) | Probe |
|---|---|---|---|---|
| RTX 3060 Ti Eagle OC | 2486 | 405B | 0x32, 0x63 | yes |
| RTX 3060 Ti Eagle OC LHR | 2489 | 405B | 0x32, 0x63 | yes |
| RTX 3060 Ti Eagle OC Rev 2.0 LHR | 2489 | 4060 | 0x63 | yes |
| RTX 3060 Ti Gaming OC | 2486 | 405A | 0x62 | yes |
| RTX 3060 Ti Gaming OC Rev 2.0 | 2489 | 405A | 0x32, 0x62 | yes |
| RTX 3060 Ti Gaming OC D6X | 24C9 | 40CD | 0x62 | yes |
| RTX 3060 Ti Gaming OC Pro (Rev 1.0) | 2486 | 405E | 0x62 | **no** — [S1] notes this card fails the probe at both packet lengths and skips it, so our entry is **planned** (never written to unidentified) |
| RTX 3060 Ti Gaming OC Pro Rev 3.0 | 2489 | 405E | 0x62 | yes ([S1] only skips the probe for device 2486) |
| RTX 3060 Ti Vision OC LHR | 2489 | 4077 | 0x63 | yes |
| AORUS RTX 3060 Ti Master | 2486 | 4051 | 0x66 | yes |
| AORUS RTX 3060 Ti Elite Rev 2 LHR | 2489 | 4076 | 0x70 | yes |

**Unconfirmed — verify on hardware (#23):** [S2] drives the AORUS 3060 Ti Elite Rev 2 (4076) with its
per-LED method, not the zone packets above, so whether our 4-zone packets light it is untested.

Because of the unconfirmed multi-zone rows above (flag byte, colour-packet zone numbering, the Elite
Rev 2's per-LED method), both AORUS entries (Master 4051, Elite Rev 2 4076) are **planned** until a
hardware test (#23).

### ASUS Aura USB controller (USB 0B05:1939, "AULA3")

Source: `Asus/Motherboard Controllers/Asus_Motherboard_Controller.js`.

- **Transport**: HID interface 2, 65-byte reports starting with 0xEC. **Confirmed on our rig
  (probe)**: MI_02, vendor usage page FF72 (usage 00A1), 65-byte input and output reports with
  report id 0xEC.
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

- **Transport**: SMBus byte writes over the card's I²C (NvAPI), address 0x49. The address and
  registers are unconfirmed until #23. **Confirmed on our rig (probe)**: NVAPI lists one GPU with
  deviceId 0x2C0210DE and subSystemId 0xF32310B0 (each `(device << 16) | vendor`), and our I²C
  host's matching selects it.
- **Setup**:

  | Register | Value | Meaning |
  |---|---|---|
  | 0xE0 | 0x00 | Control |
  | 0x60 | 0x01 | Direct mode |
  | 0x6F | 0x64 | Brightness 100 |

- **Per frame**: registers 0x6C/0x6D/0x6E = R/G/B. Single zone in direct mode.
- **Leaves direct mode on its own**: seen on our rig, 0xE0 read 0x01 and the card glowed although its
  colour registers held black; writing 0x00 back made it hold again. The cause is unknown, so the
  driver checks 0xE0 and 0x60 every 5 s, also while dark, and repeats the setup if either changed.
- **Caution**: wrong I²C writes can damage hardware, so only write to this address after matching
  the exact subsystem id.
