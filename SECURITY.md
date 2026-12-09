# Security policy

OBSO HW Assistant runs **with administrator rights** (sensors and power settings need them) and talks
directly to hardware. We treat security bugs as the most important kind of bug.

## Reporting a vulnerability

**Please don't open a public issue for security problems.**

Report privately through GitHub: **Security → Report a vulnerability** on this repository
(<https://github.com/obsoHD/OBSO-HW-Assistant/security/advisories/new>).

Include what you found, how to reproduce it and the version you tested. We'll acknowledge the report
within 7 days, keep you updated, and credit you in the release notes unless you'd rather stay
anonymous.

## Supported versions

Only the latest release gets security fixes.

## How the app is built to stay safe

- **No secrets in the repo.** Nothing in this repository needs a key or token. The Discord Application
  ID is entered by each user and stored only in their own `%APPDATA%\ObsoHwAssistant\settings.json`.
  CI scans every push and the full history with [gitleaks](https://github.com/gitleaks/gitleaks), and
  GitHub secret scanning with push protection is enabled.
- **No third-party code is loaded at runtime.** Device drivers and effects are compiled into the app.
  An elevated process that loads plugin DLLs would hand admin rights to whoever can drop a file, so
  plugins will only ever ship through this repository.
- **Themes are data, never code.** Theme files are JSON validated by a strict parser
  (`ThemeFile.Parse`): 64 KB limit, schema version, id pattern, at most 16 colours, known effects
  only. Imported and downloaded themes are re-serialised and saved under a name derived from their
  validated id, so a file can't escape the themes folder.
- **The theme catalog is fixed, verified and size-limited.** "Get more themes" reads one hard-coded
  https address (this repository's `catalog/` folder on `main`); it is not a setting, redirects are
  refused, and index entries can only name `themes/<id>.json` under that address. The index is capped
  at 256 KB and 500 entries, a theme at 64 KB, with a 10 second timeout and no cookies. Each theme's
  SHA-256 and size must match the index before the file is parsed or saved, and then it goes through
  the same strict theme validation as any import. Themes are data only, nothing in the catalog is
  code, and everything in it was reviewed in a pull request. The app contacts the catalog only while
  the window is open; no background requests, and the request carries just `OBSO-HW-Assistant/<version>`
  as its user agent.
- **Downloads are https only** with a size cap, a timeout and a redirect limit, and they must stay on
  https after redirects.
- **The update check is opt-in and never installs anything.** It is off by default. When the user
  turns it on, the app sends at most one GET a day to a fixed address,
  `https://api.github.com/repos/obsoHD/OBSO-HW-Assistant/releases/latest`, with only a
  `User-Agent: OBSO-HW-Assistant/<version>` header: no redirects, 10 s timeout, 64 KiB response
  limit. Only the version number is read from the answer. A newer version is announced with a link to
  the fixed release page; the app never downloads or runs an update itself.
- **Nothing is written to hardware unless the user switched it on.** Device detection only reads the
  Windows device list. A driver opens a device only after the user switches that device on, and it
  identifies the device with a read-only query before its first write. Drivers whose protocol isn't
  confirmed ("planned" in `devices/`) are never opened. A hidden developer setting
  (`lighting.allowUntestedDrivers`) exists for hardware testing only.
- **GPU I²C writes go only to the exact card.** The bus is opened only for the card whose chip and
  subsystem ids match a device entry. Writes go only to the addresses listed in that entry, and the
  controller is probed first where the protocol allows it. No other address is ever probed.
- **Fans are controlled only when the user opts in per fan.** Fans are handed back to BIOS or hub
  control on exit, crash, sign-out or when switched off. A fan goes to 100 % if its temperature
  sensor is lost or reads 90 °C or more. After an unclean exit, the app refuses to control fans until
  the user acknowledges a warning (see `docs/fans.md`).
- **Other software's services are controlled only from a fixed allow-list, recorded and reversible.**
  "Take over" stops and sets to Manual (never Disabled) only the services named for that program in
  `RgbConflicts.Known`, and closes only its listed lighting processes, after the user confirms a list
  of exactly what will happen. The original start types are saved before anything changes and are
  restored on hand-back, when Lighting is turned off, or by the uninstaller (`--hand-back-all`).
  `settings.json` is user-writable while the app is elevated, so saved records are re-checked
  against the allow-list on load and again right before use. Services are addressed by key name
  only (never a display name). A process is closed only if its name and start time still match what
  the user confirmed, so a reused process id can't redirect it. A closed program is started again
  only from a plain path to its own exe under Program Files (never ProgramData), with no links along the
  way, through Explorer, without admin rights.
- **Files in user-writable folders are handled as hostile.** Settings and user themes are per-user
  state and stay in `%APPDATA%\ObsoHwAssistant`, which any program running as the user can change
  while the app runs elevated. Every read, write, rename and delete there goes through `SafeFile`: no
  junction or symbolic link anywhere from `%APPDATA%` down to the file, the root's real location
  checked on its handle. `%APPDATA%` comes from HKCU, so its path is not trusted either: its real
  location must be on a local fixed drive (no UNC or device paths), outside Windows, Program Files and
  ProgramData, and either inside the user's own profile folder (from HKLM `ProfileList`) or a folder
  the user owns, with no integrity label above Medium, that the user can write to (deny entries and
  OWNER RIGHTS honoured), since a program running as the user could already write there. The decision
  is pinned at start, so re-pointing a link while the app runs is refused. folders held open against renaming during the operation, and
  every file created, opened, renamed and deleted relative to the held folder's handle rather than
  by path, so a folder turned into a junction mid-operation redirects nothing. No writing over a link
  or a hard-linked file, writes through a new random temp file that is flushed and then renamed into
  place, and size-capped reads. `settings.json` is read up to 1 MB with a limited JSON depth; a file
  that can't be used is renamed aside, never deleted, and defaults are used; one that couldn't be
  opened is renamed aside before the first save. The fan-control marker, which is machine-wide, lives
  in `%ProgramData%\ObsoHwAssistant` with an explicit admin-only ACL; anything else of that name is
  renamed aside and the folder made again. The startup task is registered through the Task Scheduler
  API from a string, with no file on disk. See `docs/architecture.md`, "Where files live", including
  the known limit that the user can redirect `%APPDATA%` itself.
- **Dependencies** are audited on every build (NuGet audit fails the build on known-vulnerable
  packages) and kept current by Dependabot. CI actions are pinned to commit SHAs.
- **Code scanning** with CodeQL runs on every pull request and weekly.

## Known risk: where you install the app

"Start with Windows" registers a scheduled task that launches the exe **with highest privileges** at
sign-in. If the exe lives in a folder your normal user account can write to (for example
`%LOCALAPPDATA%\Programs`), any program running as you could replace it and get admin rights at the
next sign-in.

**Install the app under `C:\Program Files\`**, which only administrators can change. Development
builds (anything under a `bin` folder) never register the startup task.
