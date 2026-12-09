# Read-only probe of our rig

Output of `tools/HwProbe` on our own PC, December 2026, run without elevation while SignalRGB and
Armoury Crate were running. The same text is the "Driver details" section of the in-app hardware
report (Lighting → copy hardware report).

**Nothing was opened for reading or writing, nothing was sent to any device.** The probe only enumerates: HID facts are what Windows already
holds for each collection (HidP_GetCaps lengths and the descriptor HidSharp rebuilds from the same
cached data); no HID stream is opened and no report is read, written or requested. NVAPI is only
asked for NvAPI_Initialize, NvAPI_EnumPhysicalGPUs and NvAPI_GPU_GetPCIIdentifiers; the I²C
functions are not even looked up (`NvApiGpuInfo`). "Would pick" lines run the drivers' own endpoint
and GPU selection code on these facts without opening anything.

Report lengths are as Windows gives them: they always include the report id byte, also for
devices that don't number their reports (report id 0).

## Output

```text
**Driver details** (read-only probe: nothing opened for reading or writing, nothing sent to any device)
- ASUS Aura LED Controller (AULA3) (asus-aura-usb-aula3, protocol asus-aura-usb, USB 0B05:1939)
  - MI_02: usage FF72:00A1; report bytes in 65, out 65, feature 0; report ids in EC, out EC, feature -
  - driver needs: input and output reports of 65 bytes (64 + report id)
  - driver tries, in order: MI_02
  - driver would pick: MI_02 (if the device answers its identify query)
- Corsair iCUE LINK System Hub (corsair-icue-link-hub, protocol corsair-bragi, USB 1B1C:0C3F)
  - MI_00: usage FF42:0001; report bytes in 513, out 513, feature 0; report ids in 00, out 00, feature -
  - MI_01: usage FF42:0002; report bytes in 33, out 0, feature 0; report ids in 00, out -, feature -
  - driver needs: usage page FF42, input and output reports of at least 64 bytes
  - driver tries, in order: MI_00
  - driver would pick: MI_00 (if the device answers its identify query)
- Gainward GeForce RTX 5080 Phoenix (gainward-rtx5080-phoenix, protocol gpu-i2c-pny, PCI 10DE:2C02, subsystem 10B0:F323)
  - NVAPI: 1 physical GPU(s)
  - GPU 0: deviceId 0x2C0210DE (10DE:2C02), subSystemId 0xF32310B0 (10B0:F323), revision 0xA1, extDeviceId 0x00002C02
  - I2C host would pick: GPU 0 (ids match the scan; the bus was not opened)
- Razer Basilisk V3 (razer-basilisk-v3, protocol razer-hid, USB 1532:0099)
  - MI_00: usage 0001:0002; report bytes in 9, out 0, feature 0; report ids in 00, out -, feature -
  - MI_00 COL03 COL01: usage 000C:0001; report bytes in 3, out 0, feature 0; report ids in 01, out -, feature -
  - MI_00 COL03 COL02: usage 0001:0080; report bytes in 2, out 0, feature 0; report ids in 02, out -, feature -
  - MI_01 COL01: usage 0001:0006; report bytes in 16, out 0, feature 0; report ids in 01, out -, feature -
  - MI_01 COL02: usage 000C:0001; report bytes in 16, out 0, feature 0; report ids in 02, out -, feature -
  - MI_01 COL03: usage 0001:0080; report bytes in 16, out 0, feature 0; report ids in 03, out -, feature -
  - MI_01 COL04: usage 0001:0000; report bytes in 16, out 0, feature 0; report ids in 04, out -, feature -
  - MI_01 COL05: usage 0001:0000; report bytes in 16, out 0, feature 0; report ids in 05, out -, feature -
  - MI_02: usage 0001:0006; report bytes in 9, out 2, feature 0; report ids in 00, out 00, feature -
  - MI_03: usage 000C:0001; report bytes in 0, out 0, feature 91; report ids in -, out -, feature -
  - driver needs: feature report of 91 bytes (90 + report id)
  - driver tries, in order: MI_03
  - driver would pick: MI_03 (if the device answers its identify query)
- Razer BlackWidow V4 (razer-blackwidow-v4, protocol razer-hid, USB 1532:0287)
  - MI_00: usage 0001:0006; report bytes in 9, out 2, feature 0; report ids in 00, out 00, feature -
  - MI_00 COL03 COL01: usage 000C:0001; report bytes in 3, out 0, feature 0; report ids in 01, out -, feature -
  - MI_00 COL03 COL02: usage 0001:0080; report bytes in 2, out 0, feature 0; report ids in 02, out -, feature -
  - MI_01 COL01: usage 0001:0006; report bytes in 22, out 2, feature 0; report ids in 01, out 01, feature -
  - MI_01 COL02: usage 000C:0001; report bytes in 22, out 0, feature 0; report ids in 02, out -, feature -
  - MI_01 COL03: usage 0001:0080; report bytes in 22, out 0, feature 0; report ids in 03, out -, feature -
  - MI_01 COL04: usage 0001:0000; report bytes in 22, out 0, feature 0; report ids in 04, out -, feature -
  - MI_01 COL05: usage 0001:0000; report bytes in 22, out 0, feature 0; report ids in 05, out -, feature -
  - MI_02: usage 0001:0002; report bytes in 9, out 0, feature 0; report ids in 00, out -, feature -
  - MI_03: usage 0001:0000; report bytes in 0, out 0, feature 91; report ids in -, out -, feature -
  - MI_04: usage 0059:0001; report bytes in 0, out 0, feature 51; report ids in -, out -, feature 01,02,03,04,05,06
  - driver needs: feature report of 91 bytes (90 + report id)
  - driver tries, in order: MI_03
  - driver would pick: MI_03 (if the device answers its identify query)
```

## What it settles

| Question | Answer | Effect |
|---|---|---|
| Razer: control endpoint on interface 3 with 91-byte feature reports? | **Yes, both devices.** MI_03 is a single collection with 91-byte feature reports (90 + report id) and no input or output reports. Its usage differs: 0001:0000 on the BlackWidow V4, 000C:0001 on the Basilisk V3. | None needed: the driver filters on interface 3 and MI_03 is the only collection there, so its usage-page ordering can't pick a wrong one. |
| Razer: feature report id | HidSharp couldn't rebuild the feature items of MI_03 (no ids listed), so the id isn't shown; the length 91 = 90 + one id byte matches the protocol's report id 0. | None. |
| BlackWidow V4: anything else on the control path? | MI_04 is a HID **LampArray** (usage page 0x59: Windows Dynamic Lighting) with numbered feature reports 1–6. | Not used by us. If Windows' Dynamic Lighting is on it may also drive the keyboard; worth checking in #23. |
| ASUS AULA3: interface 2, 65-byte reports starting with 0xEC? | **Yes.** MI_02, vendor usage page FF72 (usage 00A1), 65-byte input and output reports, report id 0xEC both ways. | None: the driver picks MI_02. |
| Corsair LINK hub: interface 0, usage page FF42, 512 + report id? | **Yes.** MI_00 is FF42:0001 with 513-byte input and output reports and unnumbered reports (id 0). MI_01 (FF42:0002) is a second, input-only collection with 33-byte reports. | Driver picks MI_00. |
| Corsair: do our buffers include the report id? | **Yes.** Windows (and so HidSharp) exchanges 513-byte buffers with the report id 0 at index 0. SignalRGB reads 513 bytes with the id at index 0; OpenRGB reads 512 bytes after hidapi strips report id 0. Both then put the status at 4, the data type at 5–6 and the payload from 7 in our numbering. | `BragiProtocol` reply offsets moved one byte later (command echo 3, status 4, data type 5, payload 7). The follow-up read payload stays at 4, as SignalRGB reads it. The echo and follow-up positions remain unconfirmed. **The hub stays planned** (fan safety untested). |
| NVAPI id packing for the RTX 5080 | **Confirmed:** deviceId 0x2C0210DE = (device << 16) \| vendor, subSystemId 0xF32310B0 = (subsystem device << 16) \| subsystem vendor, revision 0xA1. One physical GPU. | None: `NvApiI2cHost` builds the same values; its matching (now `NvApiI2cHost.Select`, shared with the probe) selects GPU 0. |

## Still needs a real (write) test in #23

- Razer: that the devices answer the transaction-id search on MI_03, the BlackWidow's rolling id,
  the Basilisk's device mode switch, and handing back to hardware effects on exit.
- ASUS: firmware and config queries, direct mode, colour order of the ARGB header.
- Corsair: everything after enumeration: the command echo position (we check byte 3), **the
  follow-up read payload offset (we take it from byte 4, as SignalRGB does, although a first read has
  its status there)**, the lighting flag, replies after stream packets, the child list header, and above all what the fans
  and pump do in software mode.
- RTX 5080: that address 0x49 is the lighting controller on this card and the PNY register set
  lights it. The probe only shows the bus would be opened on the right GPU.
