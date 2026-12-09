# OBSO HW Assistant: effects and lighting UX research

Date: 2026-12-09. Scope: how SignalRGB, OpenRGB and its Effects Plugin, Artemis, Aurora, the vendor suites and WLED model effects, what OBSO should copy, and how to do it without losing the "lightweight" promise. Sources are numbered [n] and listed at the end. CPU figures marked *(est.)* are engineering estimates, not measurements.

---

## 0. Key findings

1. **The main problem is the geometry, not the number of effects.** Every app that looks good on a per-key keyboard samples effects at each LED's physical position. SignalRGB uses a 2D canvas with LED coordinates per device [1][3][4]. Artemis has a surface editor and per-LED brushes that receive an `SKPoint` render point [8][9]. Aurora uses keyboard layout JSONs with key rectangles [12]. OpenRGB's per-zone `StepEffect` over matrix maps is the closest to OBSO today, and it is also the weakest model [6][7].
2. **Composition matters more than catalogue size.** Artemis (layers, folders, blend modes, conditions, data bindings), Aurora (25 layer types, including Interactive, Ambilight and Audio Visualizer) [11], Razer Chroma Studio (effect layers and groups) [16], iCUE (lighting layers) [17], Aura Creator (layers plus a timeline) [19] and WLED 16 (overlapping segments with 17 blend modes) [13] all let users stack a base effect, a reactive overlay and an indicator layer.
3. **Effects are showcased live.** SignalRGB has a Discover page with tags, effect detail pages with a preview, and a Library of installed effects [5]. Vendor suites draw the actual device and animate it as you change settings. A plain text list is the main reason OBSO's effects feel "lacking".
4. **SignalRGB's flexibility is costly.** Its effects are HTML pages running in QtWebEngine (or Ultralight) [1][2]. Users report QtWebEngine at 10–30% CPU while gaming [20]. OBSO can match the canvas model with native per-LED evaluation at under 1% of a core *(est.)*.

---

## A. Comparison of effect models

| | **OBSO today** | **SignalRGB** | **OpenRGB + Effects Plugin** | **Artemis** | **Aurora** | **Vendor suites (Razer / iCUE / Armoury / G HUB)** | **WLED** |
|---|---|---|---|---|---|---|---|
| Spatial model | 1D strip per zone | Global 2D canvas (example 320×200). Devices are placed, rotated and scaled on it, and each device has `vLedPositions` in grid units [1][3][4] | Per zone: linear zones are 1D, matrix zones use a (x,y) matrix map. No global physical layout [6][7] | Global 2D "surface" with device layouts. Layer shapes and bounds sit on the surface; `PerLedLayerBrush.GetColor(led, renderPoint)` [8][9] | Per-key keyboard layout JSON (key rectangles), plus virtual groups for other devices [12] | Device-native: per-key grid or zones. Aura Creator and iCUE work on a device canvas [17][19] | 1D segments or 2D matrix segments. Segments can overlap with blend modes (v16) [13] |
| Effect authoring | C# pure function | HTML/JS canvas page; controls declared as `<meta property type=number/hue/boolean/color/textfield/list>` [2] | C++ `RGBEffect::StepEffect(zones)`; Speed, Slider2, colours, FPS, custom JSON settings [7] | C# plugins: LayerBrush (whole canvas), PerLedLayerBrush, LayerEffect (post-filter), Modules (data) [9] | C# layer handlers plus a Script layer [11] | Fixed presets; Razer, iCUE and Aura also offer layer editors | C++ mode function plus a metadata string such as `"Fire 2012@Cooling,Spark rate,,2D Blur,Boost;;!;1;pal=35,sx=64..."` that names the sliders, colours, palette and dimension [14] |
| Parameters | Speed, Intensity, Palette, Brightness | Free-form per effect | Speed, Slider2, colour list, random colour, brightness, temperature and tint [7] | Typed layer properties, keyframes, data bindings [8] | Per-layer properties | Colour, speed, direction, brightness (Aura: per brick, plus angle) [19] | Speed, Intensity, up to 3 custom sliders, 3 checkboxes, 3 colour roles, palette (~70 built in) [13][14] |
| Layers / blend | None | One effect at a time (game integrations sit on top) | "Layers" and "Mask" effects exist as effects [6] | Full stack: folders, layers, blend modes, effects, conditions [9] | Ordered layers, top wins; overlay layers tied to a process [11] | Razer: effect layers and groups [16]. iCUE: lighting layers [17]. Aura: layers plus a timeline [19] | Overlapping segments with 17 blend modes [13] |
| Reactive (keys) | No | Some effects | No (no input) | Yes, via input plugins and data model | Interactive and Particle (Interactive) layers; MouseKeyHook plus raw input [10][11] | Yes: Razer Reactive and Ripple [16], iCUE Type Lighting [18], G HUB | n/a |
| Audio | No | `engine.audio.freq` (200 bins), `.level`, `.density` [4] | Several audio effects (VU, Bubbles, Visualizer port) [6] | Via plugins | Audio Visualizer layer [11] | Razer Audio Meter [16], G HUB Audio Visualizer [21], Aura "Music" [19] | Sound-reactive effects marked ♪/♫ [13] |
| Screen capture | No | Screen Ambience; NVIDIA capture API when available; frame-rate setting [22] | Ambient effect (average colour or screen-to-matrix) [6] | Ambilight brush [9] | Ambilight layer [11] | Razer Ambient Awareness [16], G HUB Screen Sampler [21], Aura Adaptive Color [19] | n/a (handled by external hosts) |
| Per-key correctness | Wrong (161 LEDs on a 1D strip) | Good | Grid-correct, not physically correct | Good | Good | Good on own hardware | n/a |
| Cost | Very low | High (web renderer) [20] | Low to moderate | Moderate (Skia canvas, .NET) | Moderate | Heavy suites | Runs on an ESP32 |

**What to take from each**
- SignalRGB: the canvas with placed devices; declarative controls; a Discover / Library split with tags.
- Artemis: per-LED brushes evaluated at a point; layers with blend modes; conditions and data bindings; "adaption hints" so one profile fits other devices.
- Aurora: layer types worth having (Interactive, Particle-interactive, Percent bar, Toggle key, Timer key, Shortcut Assistant, Ambilight).
- WLED: a compact metadata string that drives the whole UI; palettes as a first-class axis; 1D/2D/♪ flags on every effect.
- Vendor suites: a live device mock-up as the main UI element.

---

## B. Recommended architecture

### B.1 Geometry ("LED map", no bitmap)
- **Global canvas** in normalised units (0..1 in x; y keeps the aspect ratio). Each device has a placement transform (position, rotation, scale, mirror), as in SignalRGB layouts [3].
- **Device layout** gives each LED a local position plus metadata. On layout change the engine bakes everything into flat **structure-of-arrays** per device: `float X[], Y[]` (global), `float T[]` (0..1 along the strip or ring), `float Angle[], Radius[]` (polar about the device centre), `ushort KeyId[]`, `uint GroupMask[]`.
- **Layout primitives:**
  - Keyboard: key rectangles; centre = LED position.
  - Strip: polyline; LEDs evenly spaced, T = arc length.
  - Fan or ring: circle; Angle known, T = angle / 2π.
  - Single-LED device: one point.
  - Matrix panel: grid.
- **Effects declare a space:** `Linear` (uses T, so every current 1D effect keeps working on every device), `Planar` (uses X,Y), `Polar` (Angle/Radius, centre configurable), `Keyed` (uses KeyId, for reactive effects and indicators).
- **New signature:**
  ```csharp
  void Render(in EffectFrame f, in LedGeometry g, Span<Rgb> leds)
  ```
  `g` holds `ReadOnlySpan<float>` views. Effects that need state (fire heat field, particles) get a preallocated `EffectState` sized at bind time.
- **No full-resolution bitmap.** Evaluating per LED costs O(LED count), about 161 + ~100 LEDs on this system. SignalRGB paints a 320×200 canvas (64,000 pixels) and then samples it; that is roughly 250× more pixel work per frame for the same result.
- **Grid-simulation effects** (Fire, Matrix rain, Game of Life) keep a small internal field, e.g. 24×8, and sample it bilinearly at the LED positions.

### B.2 Layers
- A profile holds an ordered list of `Layer { Effect, Params, Mask, BlendMode, Opacity, Enabled, Bindings[] }`.
  - **Blend modes:** Normal, Add, Screen, Multiply, Max/Lighten, Overlay, Mask/Stencil (WLED v16 ships 17 modes [13]; this handful covers most uses).
  - **Mask:** a precomputed bitset or byte-weight array per device, built from device selection, key groups (WASD, F-row, numpad, arrows, modifiers, number row, logo and underglow) or a painted selection.
- **Compositing** runs in a reusable `float` or `Rgb16` scratch buffer per device. A layer whose mask misses a device is skipped for that device.
- **Bindings** (Artemis data bindings, simplified):
  - Any numeric parameter can be driven by an input source through a curve (min/max/smoothing). Example: Speed ← CPU load; Intensity ← audio bass.
  - **Conditions:** a layer can be on or off by predicate (process in foreground, sensor above threshold, Caps Lock on, time of day). This covers Aurora's "overlay when process runs" [11] and Artemis conditions.

### B.3 Input sources (all write lock-free double buffers; the render thread only reads)

| Source | How | Payload to effects | CPU cost *(est.)* |
|---|---|---|---|
| Time | Stopwatch | t, dt | ~0 |
| Sensors | Existing pipeline (1–2 Hz) | Named 0..1 values | Already paid |
| Keys | **Raw Input** (`RegisterRawInputDevices`, `RIDEV_INPUTSINK`, message-only window); VK/scan code → KeyId via layout | Fixed ring of the last 64 `KeyEvent{KeyId, X, Y, t, down/up}`; per-key "last pressed" array; WPM | ~0 (event-driven) |
| Audio | WASAPI loopback, shared mode, event-driven (supported since Win10 1703) [23]; 1024-point FFT at ~60 Hz into 16–32 log bands, plus RMS level, beat or onset flag and auto-gain | `AudioFrame{Bands[32], Level, Bass, Mid, Treble, Beat}` | ~0.3–1% of one core. FFT ≈ 60 × 1024-point per second, negligible; most of the cost is the capture thread waking every 10 ms. Stop capture when no layer uses audio |
| Screen | DXGI Desktop Duplication or Windows.Graphics.Capture. Downscale **on the GPU** (CopySubresourceRegion plus mip generation, or a tiny shader) to ~32×18, then read back ~2 KB. 20–30 fps | `ScreenFrame{Grid[32×18], Edges, Dominant}`; Planar effects sample the grid at LED X,Y | ~1–3% of a core plus a little GPU. Full-frame CPU readback at 4K (33 MB per frame) is the trap to avoid |
| System | Foreground process, lock keys, notifications, clock | Flags and strings | ~0 |

**Render loop**
- One thread on a fixed tick (30 fps by default, 60 optional).
- Order per tick: snapshot inputs → evaluate layers per device → blend → gamma/brightness → hand frame to device writers (existing).
- Zero allocations: struct params, preallocated spans, no LINQ or closures, `ArrayPool` only at bind time.
- Effect evaluation over ~300 LEDs × 3 layers × 60 fps ≈ 54k cheap evaluations per second, well under 0.5% of a core *(est.)*. USB/HID writes stay the dominant cost.

### B.4 Layout data for the BlackWidow V4

**What is needed:** `matrixIndex (row, col) → key (VK / scan code, label) → physical rectangle in mm`, plus the non-key LEDs (the media keys and dial, logo, and the left and right underglow bars).

> **Discrepancy to settle first:** OpenRGB describes the V4 as an extended matrix of **8 rows × 23 cols** with separate left and right light-bar zones [24]. OBSO currently uses 7×23 (161). Check which row holds the underglow before building the map.

**Sources, in order of preference**

1. **Derive it ourselves (recommended).**
   - **Calibration wizard:** light matrix cell *i*, the user presses that key (or "none" / "not a key"). Raw Input gives the VK, which fills `matrix → key`.
   - **Physical positions:** standard key geometry in 0.25u units (19.05 mm pitch). Write a small JSON for the V4 ANSI and ISO variants by hand. This is our own data with no licence encumbrance.
2. **Windows Dynamic Lighting / LampArray.** Razer lists the BlackWidow V4 as Dynamic Lighting compatible [25].
   - `LampArray.GetLampInfo(i).Position` gives each lamp's position in metres, and `GetIndicesForKey(VirtualKey)` gives VK → lamp [26].
   - Read it **once** as a geometry source (VK → position). It does not give Razer matrix indices, so it still needs the wizard or a VK match.
   - Do not drive lights through it: Razer recommends turning Dynamic Lighting off when it conflicts with Chroma [25].
3. **Aurora `kb_layouts`** (Plain Keyboard ANSI/ISO/... JSONs) are **MIT** [10][12]. They are usable as generic key geometry with attribution, but they are not BW V4 specific.
4. **Artemis** is PolyForm Noncommercial 1.0.0 (the same licence as OBSO) [27]. Its code and its workshop layouts could be reused with the Required Notice, but RGB.NET is **LGPL-2.1** [28]. Check each layout file's terms.
5. **Do not copy (GPL):**
   - OpenRGB `RazerDevices.cpp` keymaps (GPL-2) [24]
   - OpenRGB Effects Plugin (GPL-2) [7]
   - openrazer (GPL-2)
   - WLED code and palettes (EUPL-1.2, copyleft) [14]

   Reading them to cross-check facts (dimensions, PIDs) is fine. Do not transcribe their tables. Our current matrix knowledge should already come from our own protocol work.

---

## C. Prioritised effect catalogue (~44)

**Priority:** P1 = do with the canvas change; P2 = next; P3 = later.
**Inputs:** T time · P palette · S speed · I intensity · K keys · A audio · Sc screen · Se sensor · Sy system.
**Status:** Keep = works as is through `Linear` space; Upg = rewrite as Planar/Polar; New.

### Ambient

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Static | Keep | P1 | Solid colour | P |
| Gradient | New | P1 | Linear, radial or sweep gradient at any angle (the Artemis colour brushes [9]) | P, angle |
| Breathing | Keep | P1 | Fade in and out through the palette | T, P, S |
| Colour cycle | Keep | P1 | Whole device moves through the palette | T, P, S |
| Aurora | Upg | P1 | Curtains of 2D noise drifting across the canvas | T, P, S, I |
| Lava lamp | Upg | P2 | 2D metaballs | T, P, S |
| Plasma | Upg | P2 | Classic 2D sine plasma | T, P, S |
| Twinkle / Starlight | Keep | P1 | Random LEDs fade in and out (Razer Starlight) | T, P, I |
| Candle | Keep | P2 | Per-device flicker | T, P |
| Sunrise | Keep | P3 | Slow warm ramp, optionally tied to the clock | T, Sy |

### Motion

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Wave | Upg | P1 | Colour bands travel in any direction across all devices | T, P, S, angle |
| Rainbow | Upg | P1 | Rainbow with linear, radial or spiral modes | T, S, angle |
| Spiral / Pinwheel | New | P2 | Rotating arms around a centre point (fans look great) | T, P, S |
| Visor / Sweep | New | P2 | Bright bar sweeps across and back (OpenRGB Visor [6]) | T, P, S |
| Comet | Upg | P2 | Head with a tail along strips, or a 2D path on the keyboard | T, P, S |
| Scanner | Keep | P3 | Knight Rider style (Linear) | T, P, S |
| Ripple | Upg | P1 | Rings expand from random points | T, P, S, I |
| Matrix rain | New | P2 | Green glyph trails fall down the key columns (WLED Matrix [14]) | T, P, S, I |
| Noise flow | New | P2 | Smooth Perlin flow field | T, P, S |
| Starfield / Warp | New | P3 | Stars stream out from the centre | T, P, S |
| Bouncing balls | Keep | P3 | 1D physics on strips | T, P |
| Disco | Keep | P3 | Random blocks | T, P |
| Popcorn | Keep | P3 | Pops along strips | T, P |
| Fireworks | Upg | P2 | 2D bursts with gravity | T, P, I |
| Police | Keep | P3 | Red and blue halves alternate (Planar: left/right) | T |
| Heartbeat | Keep | P3 | Lub-dub pulse | T, P |

### Nature

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Fire | Upg | P1 | Heat field rises from the bottom row of keys | T, P, S, I |
| Rain | Upg | P2 | Drops fall down columns and splash | T, P, I |
| Ocean | Upg | P2 | Pacifica-style layered waves | T, P |
| Lightning | Keep/Upg | P3 | Flashes, with a 2D bolt on the keyboard | T, I |
| Snow | New | P3 | Slow drifting flakes | T, P |
| Fireflies | New | P3 | Wandering soft glows | T, P |

### Reactive (needs Raw Input, opt-in)

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Key ripple | New | P1 | A ring expands from the pressed key | K, P, S |
| Key afterglow | New | P1 | Pressed key lights up then fades (Razer Reactive, iCUE Type Lighting) | K, P, decay |
| Key sparks | New | P2 | Particles burst from the key (Aurora Particle-interactive [11]) | K, P |
| Line wave | New | P3 | A vertical bar shoots out from the key | K, P |
| Typing heat | New | P2 | WPM drives intensity or colour of the whole board | K |
| Lock / toggle indicators | New | P1 | Caps/Num/Scroll and Win-lock keys (overlay layer) | Sy |

### Audio (WASAPI loopback, opt-in)

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Spectrum bars | New | P1 | EQ bars mapped to key columns; strips as a horizontal spectrum | A, P |
| VU meter | New | P2 | Level fills strips and fans | A, P |
| Beat pulse | New | P1 | Bass hit flashes or brightens everything | A, P |
| Beat ripple | New | P2 | Each beat spawns a ring | A, P |

### Screen

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Screen ambience | New | P2 | Screen grid sampled at each LED's canvas position (edges to strips) | Sc |
| Dominant colour | New | P2 | One smoothed colour for everything | Sc |

### Sensor / system

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Sensor colour | Keep | P1 | Value maps to a gradient | Se |
| Load bars | New | P2 | CPU/GPU load or temperature as a bar on the number row or a strip (Aurora Percent layer) | Se |
| Alert flash | New | P2 | Threshold crossed, so blink red (as a condition layer) | Se |
| Clock | New | P3 | Hour and minute keys lit | Sy |
| Timer / Pomodoro | New | P3 | Progress bar on the F-row | Sy |

### Game / app

| Effect | Status | Pri | What it does | Inputs |
|---|---|---|---|---|
| Shortcut highlight | New | P2 | Per-process key sets light up, e.g. WASD in games or the Ctrl combos in an editor (Aurora Shortcut Assistant) | Sy, K |
| Key-group static | New | P1 | Paint fixed colours on groups (WASD, arrows) as an overlay | n/a |
| Game state | New | P3 | Health or ammo bars through official game state integration (e.g. CS2 GSI) only; never memory reading | game feed |

---

## D. UI/UX for showcasing effects

### What the best apps do
- **SignalRGB:** a Discover page with categories and tag search; an effect detail page with a preview; an Installed Library with playlists; the layout canvas shows the devices [3][5].
- **Vendor suites:** a device render that animates live as you edit. Razer and iCUE: a layer list next to it. Aura Creator: a timeline with draggable effect "bricks" and per-brick colour, speed and angle [19].
- **WLED:** a searchable effect list; palettes shown as gradient strips; 1D/2D/♪ flags; live "peek" of the LEDs; sliders labelled per effect from metadata [13][14].
- **Artemis:** device-surface view with the layer tree, property panel and timeline. Powerful but intimidating; a good model for an "Advanced" mode only.

### Recommendation for OBSO's Lighting page

**1. Stage (top, ~40% height)**
- Draws the user's actual layout: keyboard silhouette with keycaps from the layout JSON, strips as lines, fans as rings.
- Fed by the **same engine output** that goes to hardware (a virtual sink), so preview and desk never disagree.
- Hovering a gallery card plays that effect **on the stage as a preview**, without sending it to hardware, with a clear "Previewing" pill.
- Implementation: one `WriteableBitmap` or `DrawingVisual` updated at ≤30 fps, paused when the page is hidden.

**2. Gallery (bottom left)**
- Category chips: All · Favourites · Recent · Ambient · Motion · Nature · Reactive · Audio · Screen · System · Game. Search box.
- Cards (~180×110):
  - Mini keyboard plus a strip rendered by the engine on a generic layout.
  - **Static frame at rest; animates on hover** (only the hovered card runs, at 20 fps).
  - Star toggle for favourites.
  - Input badges as icons (keyboard, audio, screen, sensor) and a small "2D" or "1D" badge.
- Cache thumbnails per effect, regenerated only when the palette changes.

**3. Quick controls (bottom right)**
- Generated from each effect's parameter metadata, like SignalRGB meta tags or WLED strings [2][14]:
  - Palette strip picker with presets plus a custom palette
  - Speed and Intensity
  - Direction dial (for angle effects)
  - Effect-specific sliders and toggles
- One-click "Randomise palette". Changes apply live.

**4. Apply flow**
- Primary button **Apply to: [All devices ▾]**. The dropdown lists devices and key groups.
- Choosing a key group creates a layer with that mask.
- "Add as layer" is a secondary action.

**5. Layers drawer (collapsed by default, "Advanced")**
- Stack of layers with eye toggle, opacity, blend mode and mask.
- Mask editing by painting keys on the stage (click or drag across keys; group presets).
- Conditions and bindings as a simple "When…" and "Drive [param] from [source]" row.

**6. Trust and performance cues**
- Audio, Screen and Reactive cards show a one-time consent sheet that explains what is captured and that nothing is stored.
- A status chip shows "Audio capture on" or "Key input on" while active.
- An optional render-cost readout (ms per frame) in a diagnostics corner.

---

## E. Risks

**Licences**
- **Do not copy code or data tables** from OpenRGB and OpenRGB Effects Plugin (GPL-2) [7][24], openrazer (GPL-2), WLED (EUPL-1.2) [14] or RGB.NET source (LGPL-2.1) [28]. Re-implement algorithms from descriptions; ideas and effect names are not protected.
- Aurora (MIT) material can be reused with the MIT notice [10].
- Artemis is PolyForm NC 1.0.0 [27], which is compatible, but keep its Required Notice and check per-file provenance.
- Palettes from cpt-city / FastLED collections have mixed licences. Author our own palettes.
- SignalRGB effects are proprietary or community-licensed per file. Do not bundle them.

**Performance**
- The main risks are:
  - per-frame allocations (closures, LINQ, boxing params)
  - WPF preview redraw cost (many animated cards)
  - screen capture done on the CPU
- Mitigations: one render thread; previews only for the visible and hovered card; GPU downscale before readback; inputs fully stopped when no layer needs them.
- Budget target: <1% of a core at idle effects, <3% with screen ambience *(est.)*.

**Keypress capture in an elevated app**
- A `WH_KEYBOARD_LL` hook in an admin process is functionally a system-wide keylogger running with elevation.
  - It sits **in the input path**: Windows times out slow LL hooks and can silently drop them, and a stalled render or GC pause adds input latency to every game.
  - Security tools and anti-cheat products flag this pattern. Corsair publicly notes that RGB and macro software "tends to raise a red flag" with anti-cheat [29]. No public source names `WH_KEYBOARD_LL` specifically, so treat that as a risk to manage, not a proven fact.
  - Aurora relies on such hooks (MouseKeyHook) [10].
- **Recommendation:** use **Raw Input** (`RIDEV_INPUTSINK` on a message-only window).
  - It is passive, does not inject into other processes, and does not delay input delivery.
  - Keep it **opt-in and off by default**.
  - Map scan codes straight to LED indices and discard them. Never log, store or send key identities. Keep only timestamps and positions for effects; WPM is a count.
  - Offer "pause reactive effects while [process list] is foreground" for players who worry about anti-cheat.
- If uncertain, ship reactive effects in a later milestone; the canvas and layers bring most of the visual gain.

**Audio capture**
- WASAPI loopback works in shared mode only and captures the full system mix [23]. DRM-protected streams are silent.
- When nothing is playing the endpoint may deliver no packets, so treat timeouts as silence.
- Cost is low (see B.3), but start the stream only while an audio layer is active.

**Screen capture**
- Exclusive-fullscreen and HDR content can fail or look washed out; SignalRGB tells users to use borderless and turn off HDR [22]. Protected video captures as black.
- Windows.Graphics.Capture may show a capture border unless it is disabled where supported.
- Make screen effects explicitly opt-in.

---

## Sources
1. SignalRGB "Meet the Canvas" / Lightscripts: https://docs.signalrgb.com/lightscripts and https://docs.signalrgb.com/developer/lightscripts.md
2. SignalRGB Meta Tags (control types): https://docs.signalrgb.com/developer/lightscripts/meta-tags-.md
3. SignalRGB Layouts guide: https://docs.signalrgb.com/guides/device-configuration/about-layouts.md ; LED positions: https://docs.signalrgb.com/developer/plugins/tutorial/mapping-led-positions.md
4. SignalRGB Audio Visualizer API: https://docs.signalrgb.com/developer/lightscripts/audio-visualizer.md
5. SignalRGB Discover / Library: https://docs.signalrgb.com/quick-start/discover/ , https://docs.signalrgb.com/guides/effects-customization/about-effects-library
6. OpenRGB Effects Plugin overview: https://openrgb.org/plugin_effects.html ; effects directory: https://gitlab.com/OpenRGBDevelopers/OpenRGBEffectsPlugin/-/tree/master/Effects
7. OpenRGB Effects Plugin `RGBEffect.h` and LICENSE (GPL-2): https://gitlab.com/OpenRGBDevelopers/OpenRGBEffectsPlugin
8. Artemis repo (surface editor, keyframes): https://github.com/Artemis-RGB/Artemis
9. Artemis `PerLedLayerBrush.cs`, profile model (AdaptionHints, Conditions, DataBindings, FolderBlendMode): https://github.com/Artemis-RGB/Artemis/tree/master/src/Artemis.Core ; plugins (Color linear/radial/sweep brushes, Noise, Particle, Ambilight, Strobe, Filter, LedReveal): https://github.com/Artemis-RGB/Artemis.Plugins
10. Aurora repo (MIT; MouseKeyHook and raw input credits): https://github.com/Aurora-RGB/Aurora
11. Aurora layer reference: https://project-aurora.com/Docs/basic-topics/getting-started/ (links to /Docs/reference-layers/*)
12. Aurora keyboard layouts: https://github.com/Aurora-RGB/Aurora/tree/master/Project-Aurora/Project-Aurora/kb_layouts
13. WLED effects page: https://kno.wled.ge/features/effects/
14. WLED `FX.cpp` metadata strings, licence EUPL-1.2: https://github.com/wled/WLED/blob/main/wled00/FX.cpp
15. Razer Synapse 2 effect list: https://mysupport.razer.com/app/answers/detail/a_id/1714
16. Razer Chroma Studio (effects, layers): https://mysupport.razer.com/app/answers/detail/a_id/13870 , https://mysupport.razer.com/app/answers/detail/a_id/13713
17. Corsair iCUE lighting setup: https://help.corsair.com/hc/en-us/articles/360045171512-How-to-Set-up-device-lighting-in-CORSAIR-iCUE
18. Corsair lighting types (peripherals): https://corsair.com/explorer/gamer/keyboards/explaining-lighting-types-for-corsair-rgb-peripherals
19. ASUS Aura Creator: https://www.asus.com/support/faq/1040569/
20. SignalRGB CPU threads: https://forum.signalrgb.com/t/high-cpu-usage-from-qtwebengine-signal/3132 ; Ultralight renderer option: https://signalrgb.developerhub.io/changelogs/2-4-22
21. Logitech LIGHTSYNC (screen sampler, audio visualizer): https://www.logitechg.com/en-us/discover/technology/lightsync-rgb
22. SignalRGB Screen Capture: https://docs.signalrgb.com/guides/advanced-features/about-screen-capture.md
23. WASAPI loopback: https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording
24. OpenRGB Razer device table (BlackWidow V4 = extended matrix 8×23 plus light bars; GPL-2): https://github.com/CalcProgrammer1/OpenRGB/blob/master/Controllers/RazerController/RazerDevices.cpp
25. Razer Dynamic Lighting compatibility: https://mysupport.razer.com/app/answers/detail/a_id/13694 , https://mysupport.razer.com/app/answers/detail/a_id/13693
26. LampArray API: https://learn.microsoft.com/en-us/uwp/api/windows.devices.lights.lamparray
27. Artemis LICENSE (PolyForm Noncommercial 1.0.0): https://github.com/Artemis-RGB/Artemis/blob/master/LICENSE
28. RGB.NET (LGPL-2.1): https://github.com/DarthAffe/RGB.NET
29. Corsair on iCUE and anti-cheat: https://www.corsair.com/us/en/explorer/gamer/accessories/icue-and-anti-cheat-programs-explained/
