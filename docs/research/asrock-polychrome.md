# ASRock Polychrome over SMBus (B450 Gaming K4)

Research for [#29](https://github.com/obsoHD/OBSO-HW-Assistant/issues/29), December 2026. SignalRGB
doesn't drive this board, so the facts come from the open-source OpenRGB project (GPL-2.0) at
gitlab.com/CalcProgrammer1/OpenRGB, read on its `master` branch. **No OpenRGB code is copied into
this project.** We take protocol facts only (addresses, register numbers, byte order) and write our
own implementation. The driver is `src/Obso.HwAssistant.Drivers/Asrock/`.

Sources, by area (all under `Controllers/ASRockSMBusController/` unless noted):

- **[D]** `ASRockSMBusControllerDetect.cpp`: detection and variant selection.
- **[V1]** `ASRockPolychromeV1SMBusController/` (controller header and source).
- **[V2]** `ASRockPolychromeV2SMBusController/` (controller header and source, plus its
  `RGBController_…` file for zones and modes).
- **[A]** `ASRockASRRGBSMBusController/` (header only).
- **[P]** `pci_ids/pci_ids.h`: which SMBus adapters detection runs on.
- **[F]** ASRock's forum and reviews of the B450 Gaming K4 (header count).

## What the controller is

One microcontroller on the board's SMBus that drives the RGB headers, the addressable header and
any onboard LEDs. It has no USB id; it is found by motherboard maker and model.

| Fact | Value | Source | Status |
|---|---|---|---|
| SMBus address | `0x6A`, the only one probed | [D] | Confirmed in source |
| Presence test | SMBus quick write to `0x6A` | [D] | Confirmed in source. We don't use it: our identify read does the same job |
| Board check | PCI subsystem vendor of the SMBus adapter is ASRock (`0x1849`) | [D], [P] | Confirmed in source. We match by board maker and model instead |
| Adapters | AMD FCH SMBus `1022:790B`, or Intel PCH SMBus devices | [P] | Confirmed in source |
| Firmware version | Register `0x00`, SMBus **block read**, exactly 2 bytes: major, minor. Any other length counts as "unknown" | [D] | Confirmed in source |
| Variant by major | 1 = "ASR RGB LED", 2 = Polychrome V1, 3 = Polychrome V2, anything else = not a Polychrome controller | [D] | Confirmed in source |
| B450 Gaming K4 variant | Not known. B450-era boards could be V1 or V2 | none | **Unconfirmed**: the driver reads it |
| Headers on the B450 Gaming K4 | 2 × 12 V RGB (RGB_LED1, RGB_LED2), 1 × 5 V addressable (ADDR_LED1) | [F] | Sources agree on the addressable header; one retailer lists the RGB count. Onboard LED zones unknown |

## Registers

Every transaction in [V1] and [V2] is an SMBus **block** transaction (register, count, data), never
a byte write.

| Register | V1 | V2 | We write it? |
|---|---|---|---|
| `0x00` | Firmware version (read) | Firmware version (read) | Never |
| `0x30` | Mode | Mode (one for the whole controller) | Yes: static (`0x11`) |
| `0x31` | Zone select | LED select | Yes |
| `0x32` | "Set all" (`0` = only the selected zone) | "Additional LED count" | Yes: V1 `0`, V2 a zero-length write, as [V2] does after a mode change |
| `0x33` | Zone sizes: 6 LED counts (read; written by [V1] to resize the ARGB header) | LED configuration: 6 LED counts (read) | **Never** (stored configuration) |
| `0x34` | — | Colour: R, G, B | V2 only |
| `0x35` | ARGB colour order (GRB) | ARGB colour order (GRB) | **Never** (stored setting) |
| `0x10`–`0x20` | One register per mode: the mode's colour (and speed) | One register per mode: the mode's speed | V1 only, and only `0x11` (static colour) |

Modes: off `0x10`, static `0x11`, breathing `0x12`, strobe `0x13`, spectrum `0x14`, random `0x15`, then
variant-specific effects (`0x16` is unused in both). We only use static.

Zones (index in the 6-byte configuration, and the value written to the select register on V1):

| Index | V1 | V2 |
|---|---|---|
| 0 | RGB LED 1 header | RGB LED 1 header |
| 1 | RGB LED 2 header | RGB LED 2 header |
| 2 | PCH | Audio |
| 3 | IO cover | PCH |
| 4 | Audio | IO cover |
| 5 | Addressable header | Addressable header |

A zone whose LED count reads 0 isn't there ([V1], [V2]: zones are built only for counts above 0).
The addressable header has a count of up to 100 LEDs but takes **one colour** for the whole header
([V2] says per-LED ARGB control isn't possible on these controllers).

### V1 sequence ([V1])

1. Per zone, to set static mode: "set all" `0x32` ← `00`; zone select `0x31` ← zone; mode `0x30` ← `11`.
2. To set a colour: zone select `0x31` ← zone; then the static mode's register `0x11` ← R, G, B.

### V2 sequence ([V2])

1. Once, to set static mode: mode `0x30` ← `11`; then a zero-length write to `0x32`.
2. To set a colour: LED select `0x31` ← LED; colour `0x34` ← R, G, B.
3. LED numbers: LEDs of present onboard zones are numbered one after another in zone order (a
   zone with 2 LEDs takes two numbers); the addressable header is always LED `0x19`.
   **Unconfirmed** whether the controller means "zone" or "LED" here; on a board where zones 0 and 1
   report one LED each (the usual case) both readings give the same numbers. We follow OpenRGB.

### Timing

OpenRGB waits 1 ms after every write. Our `ISmbusBus` leaves that to the host implementation, so
the driver never sleeps on the lighting thread.

Any SMBus host must also support a **zero-length block write** (count byte 0, no data): V2's static
mode setup writes one to `0x32`, as OpenRGB does.

## Writes and flash

- Neither [V1] nor [V2] has a "save" or "commit" register; nothing in OpenRGB writes one.
- But [V2] marks the controller as **saving its state on every update** (every mode is flagged
  "automatic save"). So each colour write may land in the controller's non-volatile memory, and
  writing at 30 fps could wear it. **Unconfirmed** what is stored and how often it may be written.
- ASRock's own tool can update this controller's firmware ([F]: "Updating RGB LED firmware"). We
  never go near that.

## Reaching the SMBus on an AMD B450 board

- The SMBus controller is in the AMD FCH (chipset), PCI `1022:790B`, a PIIX4-compatible controller
  reached through I/O ports. On Windows that needs a kernel driver: OpenRGB uses its own I/O
  driver (inpout32 or WinRing0, PawnIO in newer builds); nothing in user mode can reach it.
- The FCH has more than one SMBus port. Which one the Polychrome controller is on isn't stated in
  the sources (OpenRGB scans every adapter it registers). **Unconfirmed.**
- The bus is shared: LibreHardwareMonitor reads DIMM temperatures over the same SMBus, so a host
  must take the system-wide SMBus lock other tools use before every transaction.

### Does a dependency already give us SMBus?

LibreHardwareMonitorLib 0.9.6 itself exposes no SMBus API to us. It does, however, pull in
**RAMSPDToolkit-NDD 1.4.2** (used for DIMM temperatures), which publicly exposes an SMBus layer:
an SMBus manager that detects buses, PIIX4, i801, NCT6775 and PawnIO-backed bus classes, and the
usual Linux-style calls (byte data, block data and I²C block reads and writes) on each bus. It loads
WinRing0 or PawnIO itself. Checked by listing the package's public types, not by running it.

So a host *could* be written on top of it, but we haven't, because:

- we don't know yet whether its PawnIO SMBus modules allow writes, or whether it refuses writes
  to protect DIMM SPD data (it has a "SPD write protection" flag);
- it would have to share the bus and its driver with LibreHardwareMonitor's own use of it;
- it is a transitive dependency; using it directly makes it ours to vet (license, updates).

**The SMBus host is the missing piece.** Until one exists, the app registers the driver with no
host, and opening the board returns nothing.

## How the driver keeps this safe

1. **Only the board the entry names.** The entry matches by board maker and model; the driver also
   requires the detected device to be that board match, not a PCI or USB device.
2. **Only one address.** The entry's `smbusAddress` must be `0x6A`; anything else is refused before
   the bus is even opened. The driver only ever addresses `0x6A`.
3. **Identify before writing.** The firmware register is read first. Unless it returns exactly
   2 bytes with major 2 (V1) or 3 (V2), nothing is written. 1.x ("ASR RGB LED") is recognised but
   not driven: we have no zone map for it.
4. **Read the zone configuration** (exactly 6 bytes, or refuse) and light only zones that are both
   present and listed in the entry's `zones` (`0 1 5`: the two RGB headers and the addressable
   header; onboard zones 2–4 stay off the list until a read on the board shows them).
5. **Allow-list of registers.** V1 writes only `0x30`, `0x31`, `0x32` and `0x11`; V2 only `0x30`,
   `0x31`, `0x32` and `0x34`. Anything else throws before it reaches the bus, so the configuration
   (`0x33`), colour order (`0x35`) and firmware registers are never written.
6. **Few writes.** Colours are written only when they change, and at most every 100 ms on V1 and
   every **1 s on V2**, because V2 may save each update. One exception: an all-black frame is
   written at once, because the engine sends a single black frame when lighting pauses and the
   board must go dark.
7. **Stops on failure.** After 30 failed frames in a row the device stops writing and reports an
   error, like the GPU drivers.

## Before this can leave "planned"

- An SMBus host (see above), with the system-wide SMBus lock.
- A first run on the board that only **reads**: firmware version and zone configuration (registers
  `0x00` and `0x33`), to learn the variant and which zones exist.
- Settle the V2 LED numbering and the flash question. For V2, either confirm what the automatic
  save stores (and how many writes it tolerates) or limit it to static colours only (set once,
  no animation) before it leaves "planned".
- The host must support the zero-length block write V2 needs (see Timing).
