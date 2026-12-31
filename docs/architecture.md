# Architecture

OBSO HW Assistant is a Windows tray app (WPF, .NET 10) built from **feature modules** on top of a
small **SDK** that holds everything hardware-independent.

```
ObsoHwAssistant.slnx
├─ src/Obso.HwAssistant.Sdk        Public contracts, no UI, no Windows APIs
│  ├─ Lighting/Rgb.cs              Colour type, blending
│  ├─ Lighting/Effects.cs          ILightingEffect + built-in effects
│  ├─ Lighting/LightingTheme.cs    Theme model + strict validator (ThemeFile), layers
│  ├─ Lighting/Geometry.cs         LED layouts, placements, the canvas (LedPoint)
│  ├─ Lighting/KeyLayout.cs        Key-geometry files (devices/layouts) + strict reader
│  ├─ Lighting/Layers.cs           Layer masks and blend modes
│  ├─ Lighting/LightingEngine.cs   The render thread
│  ├─ Fans/                        FanCurve, presets, FanCurveFollower, FanController (see fans.md)
│  └─ Devices/Devices.cs           IDeviceDriver, ILightingDevice, DeviceCatalog
├─ src/ObsoHwAssistant             The app
│  ├─ Core/AppModule.cs            Base class for features
│  ├─ AppController.cs             Hosts modules, runs the 3-second loop
│  ├─ Modules/Monitoring           Core: sensors (LibreHardwareMonitor), dashboard, charts
│  ├─ Modules/Lighting             Core: themes, previews, device scan engine, conflict detection
│  ├─ Modules/Fans                 Core: fan curves for motherboard headers and hubs
│  ├─ Modules/Cpu                  Extra: power-plan CPU modes, auto Power for games
│  ├─ Modules/Discord              Extra: Rich Presence status board
│  ├─ Services                     Settings, game detection, startup task, power API
│  ├─ Tray                         Tray icon and menu
│  └─ Views, MainWindow            Shell and Settings
├─ tests/Obso.HwAssistant.Sdk.Tests
├─ devices/                        Device database; devices/layouts: key geometry
└─ themes/                         Built-in themes (embedded into the exe)
```

## The loop

Every 3 seconds `AppController`:

1. runs each running module's `CollectInBackground()` on a worker thread (slow reads such as sensors);
2. detects a running game, only if a module that uses it is on;
3. raises `GameStarted` / `GameEnded` when that changes;
4. calls each module's `OnTick()` on the UI thread;
5. raises `Changed`, which visible pages and the tray use to refresh.

A module failing in one step doesn't stop the others.

## Modules

A module is a feature the user can switch on and off in **Settings → Features**. Core modules (Monitors, Lighting) are on by default; extras (`IsExtra => true`: CPU power modes, Discord status) are off by default and listed separately.

```csharp
public sealed class MyModule(AppController app) : AppModule(app)
{
    public override string Id => "my-feature";          // settings key: never change once shipped
    public override string Name => "My feature";
    public override string Description => "One line for the Features list.";

    protected override void OnStart() { /* open devices, connect */ }
    protected override void OnStop()  { /* release everything OnStart took */ }

    public override void CollectInBackground() { /* worker thread */ }
    public override void OnTick() { /* UI thread */ }

    public override FrameworkElement? CreatePage() => _page ??= new MyPage(App);
}
```

Register it in `AppController`'s constructor (the `Modules` list sets the sidebar order). Rules:

- **Off means off.** When stopped, a module holds no handles, threads, timers or connections.
- **Pages refresh only while visible.** Subscribe to `App.Changed` in `Loaded` and unsubscribe in
  `Unloaded`; the Lighting page also starts and stops its animation timer there.
- **No per-tick growth.** Anything kept over time is capped (for example, history keeps 30 minutes
  and drops the per-sensor map).

## Lighting

Effects are **pure functions**: `Render(frame, leds)` fills a span of `Rgb` from the time, palette,
speed, brightness and an optional sensor value (canvas effects also get each LED's position, see
[Lighting canvas and layers](#lighting-canvas-and-layers)). They keep no state and allocate nothing per frame, so
one effect instance can drive every device. The on-screen previews use exactly the same code that
device drivers will use.

### The engine

`LightingEngine` (SDK) paints every open device from one background thread:

```
theme ──► ThemeLook per device kind (theme, or its `parts` override)
             │
engine thread, every frame:  for each device → for each zone → effect.Render(points, buffer) → SetZone
                             then device.Flush()           (layered themes: see below)
```

- Zone buffers are allocated once, when a device is attached; a frame allocates nothing (tested).
- Animated looks run at the configured fps (default 30); still ones (static, sensor) twice a second.
- No devices attached → no thread.
- A device that fails `MaxFailures` frames in a row is dropped and reported; the others keep going.
  A device that stopped itself for safety (`ISafetyTrip.TripReason` set) is dropped on its first
  failed frame.
- `Pause(blackout)` on sleep, lock, screen off or "lights off", `Resume()` when none of those
  applies any more (the Lighting module decides from all of them together).
- Paused with blackout, every device is sent black once. A device that falls back to its own
  lighting when it isn't written to (`IKeepAlive`, e.g. the LINK hub, every 5 s) is sent black again
  at its `KeepAliveInterval` (`RenderKeepAlive`; the thread wakes in time for the next one), and a
  device attached meanwhile is sent black once. A keep-alive device's black frames fail and drop it
  like normal frames; other devices' black-frame failures aren't counted (the next normal frame
  reports them). A safety trip drops any device at once. Paused without blackout, nothing is sent.
- Brightness is theme × `MasterBrightness` × `GlobalBrightness` (the dimming schedule) × the
  device's own brightness (`SetDeviceBrightness`, per slot); all are read without allocating.

The app keeps a hidden window for the whole run (`Services/SystemWindow`) for messages that need a
window handle: display on/off (`GUID_CONSOLE_DISPLAY_STATE`) and global hotkeys (`RegisterHotKey`).
The main window can't hold them because it's destroyed when the user closes it.

The Lighting module owns the engine: it opens devices whose driver is in `DriverRegistry`, feeds the
sensor reading, and checks every ~15 s which other RGB programs are running (`RgbConflicts`). A
device another program is using is not opened; the UI says which program to close. Opening and
closing devices talks to hardware, so it runs on one background worker, one job at a time; the
results are handed back to the UI thread, and stopping the module waits up to 3 s for jobs in flight.

### Lighting canvas and layers

Effects used to see each zone as a 1-D strip, so a per-key keyboard (the BlackWidow V4 is one
7 × 23 = 161 LED zone) showed motion jumping from row to row and lighting matrix cells that have no
key. The engine now knows where every LED physically is. The design notes are in
[research/effects.md](research/effects.md), section B.

**Geometry** (`Lighting/Geometry.cs`, `Lighting/KeyLayout.cs`)

- `LedLayout`: one zone's LEDs in device-local millimetres (`LedSpot`: x, y, present, key name) plus
  the zone's size and shape. Providers: `Strip` (a line, 16.7 mm pitch), `Ring` (a fan: LED 0 at the
  top, clockwise), `Matrix` (rows × cols, row-major), `FromKeys` (a key-geometry file) and `Default`
  (rings for fan hubs, strips for everything else).
- Key geometry lives in `devices/layouts/<id>.json`, named by a device entry's optional `"layout"`
  field. `KeyLayoutFile.Parse` is strict like the device and theme readers: 128 KB cap, no comments,
  no trailing commas, no unknown fields, every key name, matrix cell and coordinate checked, no cell
  used twice. A key's LED sits at the centre of its rectangle (key units, 1u = 19.05 mm); cells with
  no key are not present and the engine keeps them black. Underglow LEDs (`edge`) are spread around
  the outline. `verified: false` means the matrix cells have not been checked on the hardware.
- `DeviceGeometry`: a device's zone layouts stacked top to bottom, plus the device id masks can name.
  `DeviceGeometry.For(entry, zones, keyLayout)` picks the key layout, else the entry's
  `rows` × `rowLength` grid, else the default. A zone whose LED count doesn't match falls back to the
  default (`FitTo`), so a wrong layout file can't make the engine read past a buffer.

**The canvas.** One shared unit square (x right, y down; at scale 1 one unit is a metre). Each device
has a `Placement` (centre x/y, scale, clockwise rotation). Until a surface editor exists,
`LightingCanvas.AutoArrange` places devices by kind: keyboard centre-bottom, mouse and headset to the
right, GPU, motherboard and memory centre-top, fans left-top, strips along the top; further devices of
a kind sit beside the first and big ones are shrunk to fit. `LightingEngine.SetPlacement` pins a
device; `null` hands it back to the arrangement.

`LightingCanvas.Bake` turns geometry and placement into one `LedPoint` per LED: canvas x/y (0..1),
zone-local u/v (0..1), radius and angle about the zone centre (rings), position along the zone t,
index, key name, shape and the present flag. The engine bakes on `Attach`, `Remove`, `SetPlacement`,
`SetGeometry` and `SetTheme` (under its gate lock, as one immutable `Baked` snapshot per device that
a frame reads once), never per frame.

**Effect spaces.** `ILightingEffect` gained three default members, so existing effects and themes are
untouched:

```csharp
EffectSpace Space => EffectSpace.Strip;                    // or Canvas
IReadOnlyList<EffectParam> Params => EffectParams.For(this); // knobs for the effect gallery
void Render(in EffectFrame f, ReadOnlySpan<LedPoint> points, Span<Rgb> leds) => Render(f, leds);
```

The engine always calls the positional `Render`. A strip effect falls through to its 1-D drawing and
produces exactly the same bytes as before (golden-tested). Wave, Rainbow, Ripple, Plasma, Aurora,
Fire, Comet and Scanner are canvas effects: they draw from `LedPoint` x/y, so a wave crosses the
keyboard column by column and carries on into the mouse and fans. Their 1-D `Render` is unchanged
and still drives the strip previews. `EffectFrame.Direction` (degrees, 0 = right, 90 = up) steers
moving canvas effects; `LightingCanvas.Along` / `Across` project a point onto it. Fire rises from the
bottom of each device (v), or along a strip (t).

`EffectParam` lists each effect's knobs (palette, speed unless still, intensity with its meaning,
direction for canvas effects that move one way) for the gallery UI; it is metadata only, never read
while rendering. Three more default members describe an effect for the gallery and the engine:
`Category` (`Ambient`, `Motion`, `Nature`, `Party`, `Sensor`, `Keyboard`), `Inputs` (flags: `Sensor`,
`Keys`, `Audio`, `Screen`, `LockState`; none for most) and `IsStill` (looks the same until an input
changes: the engine refreshes such a theme slowly and the gallery hides its speed knob).

Twinkle, Rain, Lightning, Fireworks and Popcorn became canvas effects too, but draw strip and
single-LED zones (`EffectKit.IsLinear`) with their old 1-D code, so strips keep their exact bytes
(golden-tested); on keyboards, fans and grids they seed randomness by position (`EffectKit.Seed`), so
two fans no longer twinkle in step, or work within the zone's canvas rectangle (`EffectKit.Bounds`).
The 2-D set (`AmbientEffects.cs`, `CanvasMotionEffects.cs`, `SkyWaterEffects.cs`) follows the same
rules: pure, hashed randomness, no allocation per frame.

**Lock keys.** `EffectFrame.LockState` carries which of Caps, Num and Scroll Lock are on. The SDK
never reads the keyboard: the app's Lighting module polls `GetKeyState` for those three toggles four
times a second on the UI thread and calls `LightingEngine.SetLockState`, which wakes the engine on a
change. `LockKeysEffect` lights the `caps`, `numlock` and `scrlk` keys accordingly and is meant as a
`max`-blended layer.

**Layers.** A theme may have `layers`: up to 8, drawn bottom to top. Each layer has its own effect,
palette, speed, intensity and direction (anything left out comes from the theme), an opacity, a
blend mode (`normal`, `add`, `multiply`, `screen`, `max`; see `Compositor`) and a mask: `all`, device
kinds (the `parts` names), device ids from the device database, key names, or key groups (`@wasd`,
`@arrows`, `@frow`, `@numbers`, `@numpad`, `@macros`, `@underglow`). A theme without layers is its
single effect, exactly as before, so every existing theme and the catalog load unchanged; a theme
can't have both `layers` and `parts`.

```
per device, per zone:  clear buffer
  for each layer:  mask says none here? skip
                   effect.Render(frame at brightness 1, points, scratch)
                   Compositor.Blend(buffer, scratch, mask weights, opacity, blend)
  × theme × master × global × device brightness;  absent cells → black;  SetZone
```

Masks are resolved to per-LED weights (`LayerMasks.For`) when the theme or the devices change. The
scratch buffer per zone is allocated with the slot, so a layered frame allocates nothing either.
A theme is "still" (refreshed twice a second) only if every layer is.

**Cost.** One thread, zero allocation per frame (`LayerTests.A_frame_allocates_nothing` measures
`GC.GetAllocatedBytesForCurrentThread` over 300 frames with the 161-LED keyboard, a mouse, a four-fan
hub, a GPU and a motherboard: 313 LEDs). Measured in Release on the development PC: a single canvas
Wave about 0.02 ms per frame; six stacked layers (aurora, ripple, comet, fire, plasma, static keys)
about 0.3 ms, under 1 % of one core at 30 fps. USB writes stay the dominant cost.

**Not done yet** (separate tasks): a layer editor and a surface editor for placements. The key
calibration pass is below ([Key calibration](#key-calibration)).

### Stage and effect gallery

The lights switch and the stage stay in view at the top of the Lighting page; Themes, Effects, Devices
and "Games and schedule" are tabs below them (research notes: [research/effects.md](research/effects.md), section D):

- **Stage.** A picture of a PC on a desk: a case seen through its glass side with the cooler, memory,
  graphics card and fans where they normally sit, and the keyboard and mouse in front. `PcScene` (SDK)
  decides where each zone and LED goes, as pure, tested functions. It is only a picture: effects still
  see the canvas positions, so it doesn't change what the hardware shows. What is plugged into a
  board's ARGB header can't be detected, so the first one is drawn as the CPU cooler and labelled with
  the header's name until the user picks what it is on the device's card (cooler, 1 to 12 fans, strip or
  nothing; `lighting.connected`, picture only). The picture adapts to the PC: any number of any device
  kind gets its own place. A second column of fans widens the case and further ones are seen edge-on,
  graphics cards share the slots, monitors, speakers and unknown devices stand beside the case and widen
  the picture. A new kind needs a `DeviceKind`, a `SceneSlot` with a place in `PcScene` and a shape in
  `LightingStage.Scene`; a test fails if a kind has no place. Pointing at a device card outlines its part; clicking a part opens its card. With
  nothing detected it shows an example keyboard and fan. `Controls/LightingStage` draws the parts once
  as vectors and the light from one `WriteableBitmap`, filled by `LedRaster` (SDK): each LED's pixels
  and coverage are worked out when the layout or size changes, so a frame is a clear plus one pass,
  without allocating, and is skipped when the colours didn't change (still themes cost nothing).
- **Live colours** come from the engine itself: with `LightingEngine.MirrorFrames` on, each frame is
  copied (under a per-device lock, no allocation) into a buffer that `CopyFrame` reads, so the stage
  shows exactly what was sent, including brightness, dimming and lights-off. The page turns the
  mirror on only while it is shown.
- **Previews.** Clicking a theme or an effect only shows it on the stage; Apply sends it to the devices
  and Cancel drops it. They are drawn by `StagePreview` (SDK): a `LightingEngine` with `Manual = true` (no thread)
  painting virtual twins of the stage's devices, so layers, masks and canvas positions behave exactly
  as on the hardware, and nothing is ever sent to a device. A "PREVIEW" pill says so. When no device
  is lit, the stage simulates the active theme the same way ("SIMULATED").
- **Timing.** One `CompositionTarget.Rendering` handler, subscribed only while the page is loaded,
  visible and the window not minimised; the stage is redrawn at most 30 times a second, the one
  animated card thumbnail 20. Measured in Release on the development PC (harness outside the repo):
  a stage frame with 5 devices and 260 LEDs (preview render, raster and bitmap copy) takes about
  0.2 ms before the PC scene and 0.96 ms with it; `LedRaster` alone at 900 × 260 pixels about 0.5 ms with every LED lit
  (`EffectGalleryTests`). Even with WPF's own composition on top, that is well under 1 % of the CPU.
  Allocation tests measure with `Allocations.Measure` (best of three runs): a collection started by
  another test can make the per-thread counter jump by a few KB although nothing was allocated.
- **Gallery.** `EffectGallery` (SDK) lists the effects with their own `Category` and `Inputs` and a
  one-line summary; cards show input badges (sensor, keys, audio, screen, lock keys) and "2D" for
  canvas effects. Cards show a
  still thumbnail (a compact 60 % keyboard and a fan ring, `PreviewRigs.Thumbnail`, at the brightest
  of a few moments) that animates only while pointed at or focused; group chips with counts,
  Favourites (stored as `lighting.favouriteEffects`, repaired on load by `EffectFavourites.Repair`)
  and a search box filter them.
- **Controls** are built from `ILightingEffect.Params`: palette (swatches with a colour picker,
  presets from the library's themes, shuffle), speed, intensity labelled with its meaning, a direction
  dial for canvas effects, the sensor for the sensor effect. **Apply to** picks all devices, one lit
  device, or a key group (`@wasd`, `@arrows`, `@frow`, `@numbers`, `@numpad`, `@underglow`; offered
  when a lit keyboard has those keys). `ThemeComposer.Apply` (SDK) turns that into a theme: the effect
  alone, or the current theme as the bottom layer(s) with the effect as a masked layer on top (a layer
  with the same mask is replaced; a theme's parts become masked layers; at most 8 layers). The result
  shows on the devices at once and is saved as the user theme `my-lighting` ("My lighting") 0.7 s
  after the last change; "Save as theme" keeps a named copy.

### Key calibration

"Calibrate keys…" on a lit keyboard's Devices row (#60; steps for the hardware test in
[hardware-test.md](hardware-test.md)) checks which matrix cell lights which key:

- **Session** (`KeyCalibration`, SDK, pure): visits every cell of the built-in layout's matrix row by
  row, optionally one extra probe row, and records key name / not a key / underglow (numbered in the
  order found) / skip, with undo. A key name can be recorded once. `BuildLayout` takes each key's
  rectangle from the built-in file by name (unknown keys, e.g. media keys, go in a column right of the
  board), keeps the built-in key or underglow on skipped and unreached cells unless that key was found
  elsewhere, orders underglow by its number, marks the result `verified` only after a full pass
  without skips, and validates it with the strict `KeyLayoutFile` rules. `Diff` lists moved, added and
  removed keys, underglow and row changes.
- **Engine**: `BeginCalibration(device, extraRow)` makes that one device show every LED dim and the
  cell from `SetCalibrationCell` white, bypassing theme and layers but still through `SetZone` /
  `Flush` on the engine thread, scaled by master × global × device brightness (so lights-off, dimming
  and pausing apply). Other devices keep their theme. `EndCalibration` hands it back on the next frame.
- **Extra row**: a driver may implement `IMatrixRowProbe` (the Razer driver does): send one row, at
  most one past its matrix, with its normal frame packet (Razer: class 0x0F id 0x03; the custom-frame
  effect is set with storage 0x00, nothing is written to flash) and report the reply status.
  `ProbeExtraRow` sends that row black between frames; cells of an accepted extra row are lit through
  the same call during calibration and turned dark at the end (and on blackout).
- **Keys** are read only from the calibration window's own `PreviewKeyDown` while it has focus, marked
  handled; nothing but the key's layout name is kept. `KeyNames` (SDK) maps the virtual key plus
  Windows' extended flag (read from `ComponentDispatcher.CurrentKeyboardMessage`) to layout names, so
  numpad Enter and the numpad with Num Lock off are told apart; a test checks it covers every key of
  every shipped layout that Windows reports. Keys Windows doesn't report (macro keys, Fn, logo) are
  clicked on the picture (`LightingStage.HitTest`).
- **Storage**: Save writes `%APPDATA%\ObsoHwAssistant\layouts\<layout-id>.json` through `SafeFile`
  (`KeyLayoutOverrides`). `DeviceScanner.LayoutFor` prefers that file only if it parses with the
  strict layout reader (128 KB cap) and has the built-in file's id and matrix size; otherwise the
  built-in layout is used and the reason is traced and shown as a tooltip. A result with keys in the
  probe row is saved without that row (the device is driven with the entry's `rows`); Export JSON
  (a file the user picks, written to a temp file and moved over it) keeps it for a device-file change.

### Taking over from other RGB software

Detecting a conflict is only half of it: the user can also let OBSO **take over** a device from the
other program, and **hand it back** later. Opt-in, precise and fully reversible:

- **Precise.** Each `RgbApp` in `RgbConflicts.Known` has a stable `Id` (`signalrgb`, `asus-aura`,
  `razer-synapse`, `corsair-icue`, …; records are keyed on it, never on the display name) and lists
  only its *lighting components*: `Processes` (what counts for detection), `Services` (Windows
  service **key** names a takeover stops; a display name never matches, because the app checks
  `ServiceController.ServiceName` and `OpenService` only takes key names) and `Close` (user-mode
  processes a takeover closes; `*` wildcards for helpers like ASUS's `Aac…Hal_x86`). A suite's other
  parts don't count: `ArmouryCrate.Service` running alone is not a conflict, `LightingService` or an
  Aura HAL helper is. Names not yet seen on a real PC are listed in `Unverified` (for services: the
  key name is assumed, e.g. Razer's and Corsair's); a name that isn't installed is simply skipped.
- **Planned, then confirmed.** `TakeoverPlan.Build` (SDK, pure) turns the allow-lists, the current
  service states and the process list (with each matching process's start time) into exact actions:
  stop a service and set it to Manual if it starts with Windows (never Disabled), close a process
  (asked to close, killed after a few seconds). The Lighting page shows `Describe()` plus the app's
  `Untouched` text in a confirmation dialog. After the user confirms, the plan is built again and cut
  down to what was shown (`Within`): the dialog may have been open for minutes.
- **The right process.** Windows reuses process ids. `IProcessControl.Close` re-reads the process
  behind the id immediately before closing or killing it and refuses unless its name and (when the
  plan has it) start time still match.
- **Recorded first.** `TakeoverRecord.For` captures the original start types (from an earlier
  takeover of the same app if there is one, so a second takeover never records our own Manual) and the
  closed programs' exe paths (from `Process.MainModule`). `RgbTakeover` saves it to
  `lighting.takeovers` in settings *before* `TakeoverRunner.Execute` changes anything, so a crash
  halfway can still be handed back.
- **Handed back.** `TakeoverRunner.HandBack` restores every service's start type first (except one
  the user has set to Disabled since: that's their choice), then starts the ones that were running,
  then offers to start the closed program again (through Explorer, not elevated). Triggers: the Hand
  back button (Lighting page, Settings), turning the Lighting feature off (setting
  `lighting.handBackWhenOff`, default on), and uninstalling: the installer runs
  `ObsoHwAssistant.exe --hand-back-all` (headless) before removing the startup task. That hands back
  the takeovers in the settings of **the account that runs the uninstaller**; if another administrator
  account uninstalls, the user should hand back from Settings first (the Settings card says so).
  `--hand-back-all` writes what it did, including "nothing to hand back", to the trace output.
- **Kept off.** While Lighting runs and a takeover is active, the existing ~15 s conflict poll kicks
  `TakeoverSet.KeepOff` as its **own background task** (one at a time, an `Interlocked` busy flag): a
  taken-over service that is running again (Armoury Crate restarts `LightingService`) is stopped, a
  closed program that came back is closed, at most once per 30 s per item (`KeepOffGuard`), with a
  tray notice. Stopping a service can take seconds, so it never runs on the shared 3 s tick that fans
  and sensors depend on. No extra timer. Setting `lighting.keepOthersOff`.
- **No race with hand-back, no frozen window.** `TakeoverSet` holds the records the guard watches,
  under a short list lock that is never held while a service or process is touched, so adding a
  record from the UI thread never waits on a guard pass. A separate pass gate keeps hand-back and
  guard passes apart: a hand-back takes its record out of the list *first*, then waits for a pass in
  progress, so the guard can't stop a service that is being started again; a pass that finds a
  hand-back running skips its turn. A failed hand-back puts the record back so it can be retried. Take-over and hand-back run on the thread pool, never on the
  UI thread.
- **Safe to read back.** The app is elevated and `settings.json` is user-writable, so
  `Takeovers.Repair` drops anything on load that isn't in the allow-lists (unknown app ids, other
  services, start types other than Automatic / Automatic (Delayed) / Manual, unsafe exe paths), and
  the runner checks the allow-list again right before each action. A program is started again only
  from a plain path to its own exe under Program Files or Program Files (x86) (not ProgramData, where
  anyone can create folders; no `..`,
  no `" ' , ; %`), and only if no folder on the way is a junction or symbolic link at launch time.
- **Service control.** Status, stop and start use `System.ServiceProcess.ServiceController`. The start
  type is changed with `ChangeServiceConfig` / `ChangeServiceConfig2` (P/Invoke, the API services.msc
  uses; the handle is opened with `SERVICE_CHANGE_CONFIG` only): `ServiceController` can't change it,
  `sc.exe` would mean building and parsing command lines, and writing the registry `Start` value
  directly bypasses the SCM until a reboot. Tests never touch real services: the SDK talks to
  `IServiceControl` / `IProcessControl`, and tests use fakes.

**Windows Dynamic Lighting** drives devices with a HID LampArray endpoint (usage page 0x59, e.g. the
BlackWidow V4's `MI_04`). Windows keeps "Use Dynamic Lighting on my devices" in
`HKCU\Software\Microsoft\Lighting`, DWORD `AmbientLightingEnabled` (not a documented API; seen on our
rig and in public guides), plus a value of the same name per device under `Lighting\Devices\<device
path>`. `DynamicLighting.Controls` counts it as a conflict only for a device whose VID/PID has a
Devices key that isn't switched off on its own while the global switch is on. "Turn off for OBSO"
writes 0 and records the old value as a `TakeoverRecord` with id `windows-dynamic-lighting`; the
dialog warns that Windows may only notice after a sign-out. Hand-back writes the old value back only
if the switch is still 0 (as OBSO left it), so a change the user made since is kept.

### Drivers

Drivers are compiled into the app and listed in `DriverRegistry.All`; nothing is loaded at runtime.
They implement:

```csharp
public interface IDeviceDriver
{
    string Id { get; }
    string Name { get; }
    IReadOnlyList<HardwareId> Supports { get; }   // e.g. USB 1532:0287
    ILightingDevice? Open(DetectedDevice device);
}

public interface ILightingDevice : IDisposable
{
    IReadOnlyList<LightingZone> Zones { get; }    // name + LED count
    void SetZone(int zone, ReadOnlySpan<Rgb> leds);
    void Flush();
}
```

To add hardware: add a `CatalogEntry` to `DeviceCatalog`, write the driver against these interfaces,
and add it to `DriverRegistry.All`. If the device's vendor software is common, add its lighting
components (processes, services, what to close) to `RgbConflicts.Known`. A driver must identify the device before writing to it, never
probe unknown addresses, and return the device to its own mode on `Dispose`.

## Sensors

LibreHardwareMonitor's driver access is process-wide, so the app opens it once: `SensorService`
(owned by `AppController`) hands the one `SensorHub` to Monitors and Fans, opens it lazily on a worker
thread and closes it when the last of them stops. All calls into it are serialised by a lock.

## Fans

The Fans module runs its own 1 Hz control thread (`FanController` in the SDK), separate from the
3-second loop: read CPU, GPU and motherboard sensors (and hub probes), step each controlled fan's
curve, write only what changed. Writes never happen on the UI thread. See [fans.md](fans.md).

## Settings

`%APPDATA%\ObsoHwAssistant\settings.json`, saved atomically (temp file, then move). Unknown fields are
ignored and missing ones get defaults, so older and newer versions can share the file. User themes
live in `%APPDATA%\ObsoHwAssistant\themes`.

The file is untrusted input (see below): it is read only up to 1 MB, parsed with a maximum depth of 16,
and nulls are repaired field by field. A file that can't be read as settings is renamed to
`settings.json.corrupt-<date>-<time>` (never deleted) and the app starts from defaults. If the file is
there but can't be opened (in use, access denied, a link on the way), the app runs on defaults and the
first save renames the unread file to `settings.json.unread-<date>-<time>` before writing, so defaults
never replace settings the app never saw.

### Where files live

| What | Where | Why |
| --- | --- | --- |
| Settings, user themes, calibrated key layouts (`layouts\`) | `%APPDATA%\ObsoHwAssistant` | Per user: each Windows user has their own settings, the uninstaller's `--hand-back-all` reads the uninstalling user's takeover records from there, and the uninstaller offers to remove that folder. |
| Fan-control marker (`fan-control.active`) | `%ProgramData%\ObsoHwAssistant` | Machine-wide: the fans belong to the PC, so another user signing in must see the unclean-exit warning too. |
| Startup task definition | nowhere on disk | Registered through the Task Scheduler COM API (`ITaskFolder.RegisterTask`) with the XML as a string, so there is no file that `schtasks` reads and another program could swap first. |

**Per-user state stays per user.** Moving settings to an admin-only folder would mix every user's
settings into one machine-wide file and break hand-back and uninstall, so they stay in `%APPDATA%`,
which any program running as the user can change while the app runs elevated. That folder is treated
as hostile instead. Every read, write, rename and delete there goes through `SafeFile` (SDK,
`Obso.HwAssistant.Sdk.IO`):

- every folder from the root (`%APPDATA%`) down to the file must not be a junction, symbolic link or
  other reparse point;
- on Windows, the root's real location is read from its open handle (`GetFinalPathNameByHandle`) and
  checked as described in [A redirected %APPDATA%](#a-redirected-appdata) below, and each folder below
  it is opened relative to its held parent's
  handle (`NtCreateFile` with `OBJ_DONT_REPARSE` and `FILE_OPEN_REPARSE_POINT`), without delete
  sharing, and held for the whole operation;
- every file operation then works relative to the held folder's handle, never by path: the temp file
  is created there, the rename goes through `NtSetInformationFile` with that folder as root directory,
  deletes are POSIX-semantics deletes on a no-follow handle. So even a held folder that is emptied and
  turned into a junction in place mid-operation redirects nothing (there is a test that stages exactly
  that);
- an existing target that is a link or has more than one hard link is refused;
- writes go to a new random temp file in the same folder (create-new), are flushed to disk and then
  renamed over the target; the old file is untouched if anything fails, and the temp file is deleted;
- reads check the size, link and hard-link count on the handle they then read from, and never read
  past the limit;
- deletes and renames act on a link itself, never on what it points to.

**Machine state lives in an admin-only folder.** `%ProgramData%\ObsoHwAssistant` is created with an
explicit, non-inherited ACL: Administrators and SYSTEM full control, Users read. Anyone can create
folders in ProgramData, so an existing one is used only if it is a real folder owned by
Administrators, SYSTEM or TrustedInstaller that only those can change. Anything else of that name (a
folder another account made, a junction, a file) is renamed to `ObsoHwAssistant.untrusted-<date>-<time>`
without being followed, a fresh folder is created, and the event is traced (`AdminOnlyFolder`). A
fan-control marker counts only once that check has passed.

#### A redirected %APPDATA%

Some people's `%APPDATA%` legitimately isn't where its path says: `C:\Users` moved to another drive
behind a junction, `AppData\Roaming` junctioned elsewhere, or a profile on a `subst` drive. Refusing
every such root would mean those users can never save settings (#52), so `%APPDATA%` (and only it:
`SafeFile.AllowRedirectedRoot`, called by `AppSettings`) may be redirected, under one rule.

The threat is a program running as the same user, *without* admin rights, steering the elevated app's
writes into a folder only administrators can write. It can do that two ways: with a link at or above
`%APPDATA%`, or simply by changing `%APPDATA%` itself, which comes from
`HKCU\...\User Shell Folders` and is writable by the user. So the path is not trusted either: the
root is opened following links, its real location is read from the held handle, and, redirected or
not:

- a UNC or device path (`\\server\share`, `\\?\`, `\\.\`), as the root's path or as its real location
  (a mapped drive resolves to UNC), is refused, and so is anything not on a local fixed drive;
- a real location inside `%windir%`, `%ProgramFiles%`, `%ProgramFiles(x86)%` or `%ProgramData%` is
  refused;
- a real location inside the **user's own profile folder** is accepted. That folder is read from
  `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\<user SID>\ProfileImagePath` (only
  administrators can change it), with environment variables expanded and its own links resolved, so
  a moved `C:\Users` still matches. This is where ordinary users' `%APPDATA%` is;
- anywhere else, the folder must be **owned by the current user** (not Administrators, SYSTEM or
  TrustedInstaller), carry no mandatory integrity label above Medium, and its ACL must let the user
  create files: an allow entry for the user, OWNER RIGHTS, Everyone, Authenticated Users, Users or
  INTERACTIVE, no deny entry for any of those that takes write away (deny wins over allow), and no
  OWNER RIGHTS entry that leaves the owner without write. A program running as the user can then
  already write there without elevation, so steering the elevated app there gains it nothing. This
  is a deliberately simple rule rather than a full access check against the user's unelevated token.
  Owner, ACL and label are read from the same handle the app then works under, so they can't be
  swapped in between.

So `C:\`, another user's `Roaming`, or `\\127.0.0.1\C$\Windows\System32` set as `%APPDATA%` are all
refused.

The decision is made on the first file operation (the settings load at start) and **pinned for the
process**: once accepted, every later operation must find the root's handle at that same real folder,
so pointing the link somewhere else while the app runs is refused (`RootIsLink`); once refused
(`RootUntrusted`), it stays refused until the next start. Folders below the root are held and checked
exactly as before. Other roots (`%ProgramData%`, test roots) keep the strict rule: any link at or above
the root is refused. The profile, drive, owner/ACL/label and protected-folder lookups sit behind
`IRootTrustProbe`, so tests cover all of the above, and a swap after acceptance, without admin rights.

When saving fails this way the app says where `%APPDATA%` really points and refers to
[README → Troubleshooting](../README.md#troubleshooting).

**Known limit.** A `%APPDATA%` pointed (through HKCU) at a folder the user owns and can write, outside
the profile and the system folders, is used. That gives an unelevated program nothing it doesn't
already have. The app only ever writes its own fixed file names with its own content under
`ObsoHwAssistant` there.

### Untested drivers (developer override)

A device entry whose `support` is `planned` is never opened, even if a driver for it exists and the
user switched the device on; the Lighting page says the driver is waiting for a hardware test.

The Corsair iCUE LINK hub was held back this way until its lighting was tested on one QX fan (#23). It
is now `preview`, but taking over its lighting (software mode) may still stop its stored fan and pump
curves: that fan had no power, so fan speeds in software mode are unverified. The driver guards against
this itself (`LinkHubDevice`):

- It refuses a hub with any child it doesn't know (a pump or AIO above all), reading the child list
  before switching modes when the hub allows it, so such a hub is usually never touched.
- It notes fan speeds before the switch (or just after, if they read as invalid) and refuses the hub
  if they can't be read at all. Fans at or below 300 rpm then (unpowered) are not watched.
- Every couple of seconds (from `Flush`, and from a timer while no frames are sent) it reads the speeds
  again. A watched fan that reads 0, has no reading, or is below 300 rpm (or 60 % of its starting
  speed, if lower) on two checks in a row (counted per fan: two fans each bad once don't add up),
  or three failed reads in a row (a failed read leaves the per-fan counts alone), hands the hub back
  to hardware mode and sets `TripReason` (`ISafetyTrip`). `Flush` then throws with the reason, so the
  engine drops the device on that first frame. While lighting is paused frames are rare (one black
  keep-alive every 5 s) or none, so the
  Lighting module also polls `TripReason` on its UI tick (every 3 s, never waiting on the hub) and
  drops a tripped device itself. Either way the device shows as failed with the reason, a notice is
  shown, and it is not reopened on rescans until the user switches it off and on.
- Left without lighting writes for a short while, the hub drops out of software mode and shows its
  own lighting (seen at night with the lights off). It is an `IKeepAlive` (5 s, which held it dark
  all night in a test), so the engine keeps sending it black while paused dark. A frame after a gap
  of 6 s or more (system sleep, a stall), or after a failed frame, first re-enters software mode and
  reopens the lighting endpoint, so lighting comes back on resume. The hub's exact timeout is not
  known yet (#23).
- A refusal is a `DeviceRefusedException` from `Open`: shown as failed with its reason and not retried
  on each rescan. A refused hub that was never switched is left as it was found.

The developer setting below also lets it keep a hub with unknown children or unreadable speeds; the
speed check still runs on the fans it can watch.

For **hardware testing only**, a developer can lift this by editing `settings.json` by hand:

```json
"lighting": { "allowUntestedDrivers": true }
```

It is off by default, has no switch in the UI and isn't written back unless it is on. Don't turn it on
for normal use: an untested driver may send bytes a device doesn't expect.

## Security boundaries

The app runs elevated. See [SECURITY.md](../SECURITY.md); in short: no runtime code loading, themes
are validated data, downloads are https-only and size-capped, files in user-writable folders are
handled through `SafeFile` (see [Where files live](#where-files-live)), and the startup task should
point at an exe in `Program Files`.
