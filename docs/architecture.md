# Architecture

OBSO HW Assistant is a Windows tray app (WPF, .NET 10) built from **feature modules** on top of a
small **SDK** that holds everything hardware-independent.

```
ObsoHwAssistant.slnx
├─ src/Obso.HwAssistant.Sdk        Public contracts, no UI, no Windows APIs
│  ├─ Lighting/Rgb.cs              Colour type, blending
│  ├─ Lighting/Effects.cs          ILightingEffect + built-in effects
│  ├─ Lighting/LightingTheme.cs    Theme model + strict validator (ThemeFile)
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
- `Pause(blackout)` on sleep, lock, screen off or "lights off", `Resume()` when none of those
  applies any more (the Lighting module decides from all of them together).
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
| Settings, user themes | `%APPDATA%\ObsoHwAssistant` | Per user: each Windows user has their own settings, the uninstaller's `--hand-back-all` reads the uninstalling user's takeover records from there, and the uninstaller offers to remove that folder. |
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
user switched the device on; the Lighting page says the driver is waiting for a hardware test. The
Corsair iCUE LINK hub is held back this way because taking over its lighting may stop its stored fan
and pump curves (#23).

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
