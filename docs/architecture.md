# Architecture

OBSO HW Assistant is a Windows tray app (WPF, .NET 10) built from **feature modules** on top of a
small **SDK** that holds everything hardware-independent.

```
ObsoHwAssistant.slnx
├─ src/Obso.HwAssistant.Sdk        Public contracts, no UI, no Windows APIs
│  ├─ Lighting/Rgb.cs              Colour type, blending
│  ├─ Lighting/Effects.cs          ILightingEffect + built-in effects
│  ├─ Lighting/LightingTheme.cs    Theme model + strict validator (ThemeFile)
│  └─ Devices/Devices.cs           IDeviceDriver, ILightingDevice, DeviceCatalog
├─ src/ObsoHwAssistant             The app
│  ├─ Core/AppModule.cs            Base class for features
│  ├─ AppController.cs             Hosts modules, runs the 3-second loop
│  ├─ Modules/Monitoring           Core: sensors (LibreHardwareMonitor), dashboard, charts
│  ├─ Modules/Lighting             Core: themes, previews, device scan engine, conflict detection
│  ├─ Modules/Cpu                  Extra: power-plan CPU modes, auto Power for games
│  ├─ Modules/Discord              Extra: Rich Presence status board
│  ├─ Services                     Settings, game detection, startup task, power API
│  ├─ Tray                         Tray icon and menu
│  └─ Views, MainWindow            Shell and Settings
├─ tests/Obso.HwAssistant.Sdk.Tests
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
speed, brightness and an optional sensor value. They keep no state and allocate nothing per frame, so
one effect instance can drive every device. The on-screen previews use exactly the same code that
device drivers will use.

### The engine

`LightingEngine` (SDK) paints every open device from one background thread:

```
theme ──► ThemeLook per device kind (theme, or its `parts` override)
             │
engine thread, every frame:  for each device → for each zone → effect.Render(buffer) → SetZone
                             then device.Flush()
```

- Zone buffers are allocated once, when a device is attached; a frame allocates nothing (tested).
- Animated looks run at the configured fps (default 30); still ones (static, sensor) twice a second.
- No devices attached → no thread.
- A device that fails `MaxFailures` frames in a row is dropped and reported; the others keep going.
- `Pause(blackout)` on sleep and lock, `Resume()` after.

The Lighting module owns the engine: it opens devices whose driver is in `DriverRegistry`, feeds the
sensor reading, and checks every ~15 s which other RGB programs are running (`RgbConflicts`). A
device another program is using is not opened; the UI says which program to close.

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
and add it to `DriverRegistry.All`. If the device's vendor software is common, add its process names
to `RgbConflicts.Known`. A driver must identify the device before writing to it, never
probe unknown addresses, and return the device to its own mode on `Dispose`.

## Settings

`%APPDATA%\ObsoHwAssistant\settings.json`, saved atomically (temp file, then move). Unknown fields are
ignored and missing ones get defaults, so older and newer versions can share the file. User themes
live in `%APPDATA%\ObsoHwAssistant\themes`.

## Security boundaries

The app runs elevated. See [SECURITY.md](../SECURITY.md); in short: no runtime code loading, themes
are validated data, downloads are https-only and size-capped, and the startup task should point at an
exe in `Program Files`.
