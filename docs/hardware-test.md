# Hardware test notes

Steps for the full test pass on our rig ([#23](https://github.com/obsoHD/OBSO-HW-Assistant/issues/23))
that need more than ticking a box. The checklist itself lives in that issue.

## Calibrating the BlackWidow V4 key layout

The BlackWidow V4 key layout (`devices/layouts/razer-blackwidow-v4.json`) was written from Razer's
public grid convention and is marked `verified: false`: until it is checked, a per-key effect may light
the wrong key. Calibration ([#60](https://github.com/obsoHD/OBSO-HW-Assistant/issues/60)) checks every
matrix cell on the real keyboard.

Before you start:

- Switch the keyboard on under **Lighting → Devices** (it must show **LIT**) and close Razer Synapse.
- Lights must be on (not dimmed to zero, screen on, not locked), and the keyboard's own brightness
  slider up: the calibration frame is scaled by the same brightness as the theme.
- Num Lock on is easiest; with it off, the numpad keys are still told apart from the navigation block.

Steps:

1. Click **Calibrate keys…** under the keyboard. A window opens.
2. Optional: tick **Probe for row 8** and click **Start**. OBSO sends one dark frame for an 8th row (the
   same unsaved frame packet it always sends) and reports whether the keyboard accepted it. If it did,
   row 8 is visited after the others. Write the answer (accepted / rejected / no answer) in #23.
3. One LED at a time lights bright white; everything else on the keyboard is dim. For each:
   - press the key that is lit (only this window reads it, and only while it is in front), or
   - **click the key on the picture**: needed for M1–M5, Fn, the Razer logo, media keys, and keys
     Windows acts on itself (Esc, Win), or
   - **Not a key** if nothing visible lit up, **Underglow** if a light under or around the keyboard lit
     up (number them in the order you find them; clockwise from the bottom-left corner if you can),
     **Skip** if unsure (the built-in file is kept for that cell).
   - **Undo** takes back the last answer. A key can be recorded only once.
   - **Ctrl+Shift+P** (or the toggle under the buttons) pauses key capture, so the buttons can be used
     with Tab, Space and Enter (and by screen readers); press it again to go on capturing.
   - The amber key on the picture is where the built-in file puts the lit cell; green keys are recorded.
4. **Finish…** (at any time; unreached cells keep the built-in file) shows what changed: moved, added
   and removed keys, underglow count and rows.
5. **Export JSON…** and attach the file to #23 (or open a pull request replacing
   `devices/layouts/razer-blackwidow-v4.json`; a full pass with no skips is marked `verified: true`).
   Then **Save** to use it on this PC: it goes to `%APPDATA%\ObsoHwAssistant\layouts\razer-blackwidow-v4.json`
   and the Devices card says "Key layout: calibrated on this PC" with **Reset to built-in**.
6. Check: the keyboard is back on its theme after the window closes, every other device kept its theme
   during the whole pass, and a wave crosses the keyboard column by column.

If row 8 had keys or underglow, Save keeps only the first 7 rows (OBSO drives the keyboard with the
row count in `devices/razer-blackwidow-v4.json`); the export has all 8, and the device file needs
`"rows": "8"` in a pull request before the 8th row can be used.

Known limit: Windows opens the Start menu after the Win key, so click Win on the picture instead.

## Corsair iCUE LINK System Hub

Tested so far: identify, software mode, the child list, the lighting endpoint and lighting frames, on
one QX fan (port 12, 34 LEDs; the colours showed), and handing the hub back to hardware mode on close.
The hub is now `preview`. Still to check, with a **powered** fan and the hub lit from **Lighting**:

1. Fan speeds keep following the hub's own curves while OBSO holds the hub in software mode (watch
   them in **Fans**, or in a tool you trust). Fan and temperature readings were invalid on all 16
   channels in the first test because the fan had no power.
2. Whether the child list and fan speeds can be read in hardware mode (the cooling guard tries that
   before switching; if the read fails it reads the child list and takes its baseline just after the
   switch instead).
3. Cooling guard: unplug a spinning fan's power while lit. Within a few seconds the hub should go back
   to its own fan curves and Lighting should show the device as failed with a "Cooling guard" message.
   Repeat with the lights switched off (tray menu) or the screen locked: the hub should still go back
   and show as failed within a few seconds, without the lights coming back on.

Limits of the guard: it only notices a fan that nearly stops (or stops reporting). If software mode
pins the fans at a fixed duty instead of following the curves, it won't notice; check that by warming
the PC up and watching the speeds rise (step 1). Pump behaviour is unverified: don't connect a pump or
AIO for this test (a hub with any device the driver doesn't know is refused anyway).
