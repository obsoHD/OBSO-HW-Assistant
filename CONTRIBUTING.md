# Contributing

Thanks for your interest in OBSO HW Assistant!

## License and contributor terms

The project is licensed under [PolyForm Noncommercial 1.0.0](LICENSE.md): free for noncommercial
use, and only OBSO Digital s.r.o. may license it commercially.

So that this stays possible, **by opening a pull request you agree that**:

- you wrote the contribution yourself, or otherwise have the right to submit it;
- OBSO Digital s.r.o. may use, change, relicense and distribute your contribution under any terms,
  including commercial ones, alongside the rest of the project;
- you keep the copyright in your contribution and can use it elsewhere as you like.

If you can't agree to that, please open an issue describing the change instead.

## Branches

- `main` is the released code. It only changes through a release pull request from `develop`.
- `develop` is where work lands. Open pull requests against `develop`.
- Both are protected: changes go through pull requests with passing checks (build and tests, secret
  scan, and on `main` also CodeQL), history is linear, and force-pushes and deletion are blocked.

## Ways to help now

- **Report bugs** with the bug template: Windows version, hardware, what you did, what happened.
- **Request hardware support** with the hardware template. USB vendor and product ids
  (Device Manager → device → Details → Hardware Ids) are the most useful thing you can give us.
- **Make themes.** A theme is a small JSON file; see [docs/themes.md](docs/themes.md). Share it in an
  issue, or attach it to a hardware or feature discussion.

## Development

Requirements: Windows 10/11, the [.NET 10 SDK](https://dotnet.microsoft.com/download), and for
sensors the PawnIO driver (installed by [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)).

```powershell
dotnet build ObsoHwAssistant.slnx
dotnet test ObsoHwAssistant.slnx
```

The app needs administrator rights for sensors and power settings. To try the UI without them, run
the debug build as invoker; sensor tiles will show "–":

```powershell
$env:__COMPAT_LAYER = 'RunAsInvoker'; .\src\ObsoHwAssistant\bin\Debug\net10.0-windows\win-x64\ObsoHwAssistant.exe
```

Read [docs/architecture.md](docs/architecture.md) before adding a feature or a driver.

## How work flows

1. Every change starts from an **issue** that says what and why.
2. Work happens on a **branch** named `feat/…`, `fix/…` or `docs/…`.
3. Open a **pull request** that links the issue (`Closes #12`). CI must pass: build with warnings as
   errors, tests, secret scan and CodeQL.
4. Squash or rebase merge into `main`; `main` always builds.

### Rules that keep the project safe

- Never commit secrets, real settings files, logs or dumps. The secret scan will fail the build.
- No runtime loading of external code. Drivers and effects are compiled in.
- Don't copy code from projects whose license we can't take (for example GPL-2.0-only projects
  such as OpenRGB). Protocol knowledge is fine; implementations must be our own.
- Device drivers must identify a device before writing to it, and hand control back on exit.
- Anything parsed from outside (themes, downloads, device replies) is validated with size limits.

### Style

- Follow `.editorconfig`; the build runs the .NET analyzers.
- Comments explain *why*, not *what*.
- UI text is short, plain and specific.
