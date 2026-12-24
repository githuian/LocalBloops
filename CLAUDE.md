# Telementor: notes for Claude

An iRacing overlay: C# .NET 8 WPF, with a WinForms tray icon. The app is in `src/Telementor`, the Inno Setup
installer script in `installer/`, helper scripts in `tools/`. See README.md for what the app does.

## Building and running

- `dotnet build -c Debug` in `src/Telementor`. Output: `bin/Debug/net8.0-windows/Telementor.exe`.
- Only one copy can run at a time (single-instance mutex), and a running copy locks its exe (MSB3021/MSB3027).
  Stop Telementor before building or launching another build.
- `Telementor.exe --demo` starts a fake iRacing session (also in the tray menu), so the overlay can be tested
  without the sim.
- `dotnet test tests/Telementor.Tests` runs the tests (Windows only; the release workflow runs them too). They use
  a fake Garage 61 on this computer, never the real one.
- Logs and settings are in `%LOCALAPPDATA%\Telementor` (`log.txt`, `settings.json`, `ibt-index.json`,
  `garage61-login.dat` (encrypted), `garage61\` (team laps), and
  `laps\` unless `LapsFolder` in settings points elsewhere).

## Releasing

1. Pick the version (see below) and set `<Version>` in `src/Telementor/Telementor.csproj`.
2. Commit "Bump version to X.Y.Z", tag `vX.Y.Z`, push `main` and the tag.
3. The tag runs `.github/workflows/release.yml`, which builds the installer and publishes a GitHub release with
   `Telementor-Setup-X.Y.Z.exe`. Watch it with `gh run watch` and check the asset is attached.

The app's update check (`Updater.cs`) reads `releases/latest` from the public GitHub API without a token, so the
repo must stay public and the asset name must stay `Telementor-Setup-*.exe`. It runs the installer with
`/SILENT /RELAUNCH`; `installer/Telementor.iss` restarts the app on `/RELAUNCH`. To try the update flow, build
with an older version (`dotnet build -c Debug -p:Version=0.0.1`); the check runs 15 s after startup.

### Version numbers

Choose the bump from what changed since the last tag (`git log vLAST..HEAD`):

- Any user-visible new feature: bump minor and reset patch (0.2.8 → 0.3.0). A release that mixes features and
  fixes counts as a feature release.
- Only fixes and small tweaks: bump patch (0.3.0 → 0.3.1).
- Stay on 0.x until the owner decides it's ready for 1.0.0.

When asked to "release" without a number, apply this rule and say which version was picked and why. A version
the user names wins. Releases before 0.3.0 used patch bumps for features too; they are not renumbered.

## Gotchas

- Git Bash `sed -i` can turn CRLF files into LF. Prefer the Edit tool, or rewrite files keeping their line endings.
- iRacing's `Documents\iRacing\rendererDX11Monitor.ini` must only be edited while iRacing is closed (it rewrites
  the file on exit) and must keep CRLF line endings. README's "Borderless iRacing settings" has the working values.
- Never enter Garage 61 API tokens or other secrets; `tools/make-garage61-map.ps1` reads `GARAGE61_TOKEN`, which
  the user sets themselves.
