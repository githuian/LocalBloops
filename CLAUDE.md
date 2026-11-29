# LocalBloops: notes for Claude

An iRacing overlay: C# .NET 8 WPF, with a WinForms tray icon. The app is in `src/LocalBloops`, the Inno Setup
installer script in `installer/`, helper scripts in `tools/`. See README.md for what the app does.

## Building and running

- `dotnet build -c Debug` in `src/LocalBloops`. Output: `bin/Debug/net8.0-windows/LocalBloops.exe`.
- Only one copy can run at a time (single-instance mutex), and a running copy locks its exe (MSB3021/MSB3027).
  Stop LocalBloops before building or launching another build.
- `LocalBloops.exe --demo` starts a fake iRacing session (also in the tray menu), so the overlay can be tested
  without the sim.
- Logs and settings are in `%LOCALAPPDATA%\LocalBloops` (`log.txt`, `settings.json`, `laps\`).

## Releasing

1. Pick the version (see below) and set `<Version>` in `src/LocalBloops/LocalBloops.csproj`.
2. Commit "Bump version to X.Y.Z", tag `vX.Y.Z`, push `main` and the tag.
3. The tag runs `.github/workflows/release.yml`, which builds the installer and publishes a GitHub release with
   `LocalBloops-Setup-X.Y.Z.exe`. Watch it with `gh run watch` and check the asset is attached.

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
