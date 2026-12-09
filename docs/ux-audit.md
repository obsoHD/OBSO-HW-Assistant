# UX audit

A pass over every page of the app (tracked in #37), looking for what made it feel like several
tools instead of one: hierarchy, spacing, inconsistent controls and colours, unclear copy, missing
empty and error states, keyboard and screen-reader support, contrast, scaling and small windows.

How it was checked: the Release build run without administrator rights and with no device or fan
enabled (so nothing was written to hardware). The pages before the pass were looked at on a 200 %
display, the result on a 125 % display, at the default window size and at the minimum
(920 × 640), with Tab-only navigation and with the Windows UI Automation tree (the names a screen
reader reads). The app stays as light as before: no new
dependencies, no new timers or polling, no animation.

## Across the app

| Problem | Change |
|---|---|
| **No keyboard focus anywhere.** Every style set `FocusVisualStyle` to nothing, and the window cancelled keyboard focus for all radio buttons and check boxes (to stop pages jumping on click). Toggles, segmented controls, mode cards, theme cards and the sidebar could not be reached with Tab at all. | Focus is allowed again; only the click-triggered scroll is suppressed. Every interactive style has a 2 px focus ring (`Focus`, #B58CFF, at least 3:1 on every surface). Text fields show the same ring. |
| Colours, font sizes and spacing were literals repeated in each page and in code (the same amber in four places, chips built by hand twice). | `Theme.xaml` has tokens: surfaces, text, status colours (ok / warn / error / info / neutral, each with its background), a type ramp (26 / 22 / 15 / 14 / 13.5 / 12.5 / 12 / 11) and a spacing scale (page padding, section gap, row gap, the 52 px indent under a toggle). Pages and code use the tokens. |
| Each page built its header and first-card spacing slightly differently (Settings had no intro, Discord 16 px, others 0). | Shared `H1`, `PageIntro` (capped at a readable 760 px), `Section`, `Caption`, `ItemTitle`, `Label`, `Hint`, `WarnBanner` / `ErrorBanner` / `OkBanner`, `EmptyState`, `StatusChip` + `ChipText`. Every page: title, one-line intro, sections 12 px apart. |
| `Muted` text (#8a8980) dropped to 4.2:1 on hover surfaces. | `Muted` is #9a9990: at least 4.9:1 on every surface it sits on. |
| Drop-downs and the "This is a pump" check box used the light Windows look on the dark app. | Dark `ComboBox` and `CheckBox` templates. |
| Tooltips didn't wrap; some repeated the label. | Tooltips wrap at 340 px; tooltips now add information (what On/Off does, what a status means, what a field accepts). |
| Icon-only and generic controls had no useful screen-reader name ("×", "←", "Remove", an unnamed slider, a theme card read as nothing). | `AutomationProperties.Name` (or `LabeledBy`) on every icon-only button, slider, text field, drop-down, toggle without a label, theme card, status row and chart, naming the thing it acts on ("Remove point 2", "Brightness of Razer Basilisk V3", "Theme for eldenring.exe"). |
| Disabled controls looked the same as enabled ones. | Buttons, toggles, sliders, fields and drop-downs fade to 45 % when disabled. |
| In rows with a field and a button (Download, Add game, hotkeys) Tab reached the button before the field. | Tab order follows reading order. |

## Sidebar and tray

- "Current mode" read like a general app mode; it's the CPU power mode. Now **CPU MODE** in the caption style.
- The page list has a screen-reader name ("Pages").
- Tray: "More themes…" opened the Lighting page, not the theme catalog. Renamed **All themes…**.

## Monitors

| Problem | Change |
|---|---|
| Three words for one thing: "Add monitor", "Edit tiles", "No monitors yet" (and "monitor" also means a display). | **Tile** everywhere: + Add tile, Edit tiles, Add a tile, No tiles yet. |
| Without administrator rights the tiles just showed "–" with no reason; the warning only appeared on a total sensor failure. | A warning banner says which sensors need administrator rights and how to get them; a total failure gets its own banner. |
| A tile whose sensor isn't on this PC showed its raw id ("cpu.temp") as the tooltip. | The tooltip says there's no reading right now and shows the id in brackets. |
| Arrow and Remove buttons in edit mode had no names; the tile name box had no label. | Named after the tile they act on. |
| The sensor search said "0 sensors" with no hint. | Says whether sensors haven't loaded yet or nothing matches. |

## CPU power modes

- The auto-Power status sat in the page header, away from the toggle it describes, and said "Power mode (manual override)" when the user had in fact changed mode. It's now a plain sentence under the toggle ("No game running right now.", "Elden Ring is running, so Power mode is on.").
- Mode cards have names and descriptions for screen readers.
- The measurement footnote reads as a sentence instead of an equation list.

## Fans

| Problem | Change |
|---|---|
| "Looking for fans…" stayed forever when no fans could be read (e.g. without administrator rights). | Once the sensors have been read, an empty list says **No fans found** and why. Loading and sensor errors use the same empty-state card. |
| Live speed sat between the name and the controls, so a long fan name and "1,234 RPM (matched by position) · 45 %" fought for the same row at the minimum width. | The speed moves under the fan name; the name trims with a tooltip. |
| Banners and chips used hand-made colours. | Shared banner and chip styles; each banner has a title and a "what to do" sentence. |
| Toggles ("OBSO controls" on every card), curve sliders and the × button had identical or missing names. | Named per fan and per point. |

## Lighting

| Problem | Change |
|---|---|
| The intro said native drivers were still in development, though devices can be lit now. | Says that devices switched on under Devices are lit from here and everything else keeps its own software. |
| **No devices found** was one grey line pointing to the README. | An empty-state card that explains why (administrator rights, or a device OBSO doesn't know yet). **Copy hardware report** and **Request a device ↗** sit under the list for every case, so the header only holds Rescan. |
| When another RGB program held devices, every device row repeated the full multi-sentence instructions already shown in the banner. | Rows say "SignalRGB controls this device. How to free it is in the note above." |
| Status chips (LIT, IN USE ELSEWHERE, DRIVER PLANNED…) didn't say what they meant. | Each chip has a tooltip explaining it. |
| Long device, theme and game names could push controls off the row. | Names trim with a tooltip. |
| Theme cards had a fixed width, leaving a ragged gap on the right. | A small `CardGrid` panel shares the row between as many 200 px+ columns as fit (gallery and catalog window). |
| The schedule row read "From [ ] until [ ] brightness [slider] 30 %" and didn't wrap. | "From [ ] until [ ] at [slider] 30 % brightness", wrapping on a narrow window; each field is named. |
| Game exe field had no label; "Add" didn't say what it added. | **Game exe name** label and **Add game**, with a tooltip saying it starts with the active theme. |
| Known bug: setting a game theme for the running game after picking another theme while playing didn't apply until the next session. | `GameThemeOverride.GameThemeSet` ends the pick for that game, so the new mapping applies at once (test in `QolLogicTests`). |

The catalog window ("Get more themes") uses the same intro, status colours and card grid; Preview
and Install buttons are named after the theme.

## Discord status

| Problem | Change |
|---|---|
| At the minimum window size the editor had under 300 px beside the fixed 330 px preview, cutting off the status type buttons. | Below 860 px the preview moves under the editor; the type buttons wrap. |
| Most fields had visual labels only (or none, in the image and button grids). | Every field has a screen-reader name; status rows are named after their status. |
| "Your own message board on Discord" and the image hint were hard to parse. | Plainer intro and hint; the preview captions say they're a preview. |

## Settings

- No intro, and a different first-section spacing from every other page: now the same header.
- Field labels for the game lists are linked to their boxes and have examples.
- Hotkey boxes are named after their action and say that Tab moves on (the box records every other key).
- The update banner and errors use the shared colours.
- The page stays at a readable 760 px width on purpose: it's a form.

## Checked and left as is

- **Scaling and window size.** At 125 % and at the minimum window size no page clips or overlaps now (Discord was the only one that did). Layout is in device-independent units, so 150 % only changes how much fits, not the arrangement.
- **Charts.** The history charts and fan curve charts draw their own text; only their muted grey was updated to the new token. They are named for screen readers but their values aren't exposed as text; the tiles above carry the same numbers.
- **Discord preview colours** stay Discord's own, since the point is to look like Discord.
- **Page names** ("Monitors", "CPU power modes"…) are the module names used in Settings, the tray and the README; renaming them is a bigger change than this pass.
- **Theme card size** stays at about 200 px minimum so the LED preview stays readable; the preview animation is unchanged (30 fps, only while the page is shown).
