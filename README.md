<img src="docs/telementor-icon.svg" width="96" alt="Telementor icon">

# Telementor

*Learn from faster laps.*

A small iRacing overlay: a live delta bar plus speed and throttle/brake traces
compared against a reference lap on the same kind of tires, dry or wet. Reference laps come from your own driving, from
`.ibt` files on disk, from Garage 61 CSV exports you've downloaded, or straight from Garage 61 if you log in.
Without that login it never connects to Garage 61. Otherwise the only online service it uses is GitHub, to check this
project's releases for updates (you can turn that off), and it has no NuGet dependencies (the irsdk reader is built in).

![Telementor overlay: delta bar, throttle and brake traces over the shaded reference lap, and the gear panel](docs/overlay.png)

*The overlay in demo mode: bright lines are your live throttle and brake, the shaded areas are the reference lap.*

> **iRacing must run in borderless or windowed mode.** Exclusive fullscreen draws over every other
> window, so the overlay won't be visible. In iRacing, **Alt+Enter switches to exclusive fullscreen**, not
> borderless. For borderless, use windowed mode with the border turned off (see below).
> In borderless mode the sim makes itself always-on-top, so Telementor attaches the overlay to the sim window to stay above it.

### Borderless iRacing settings

A borderless window that is also **maximized** hides the overlay, so iRacing has to be un-maximized and sized to the
screen instead. With iRacing **closed** (it rewrites the file when it exits), edit
`Documents\iRacing\rendererDX11Monitor.ini` and set these lines, using your own monitor's resolution for the width and height:

```ini
fullScreen=0
border=0
windowedMaximized=0
windowedXPos=0
windowedYPos=0
windowedWidth=1920
windowedHeight=1080
```

The window then fills the screen with no border and covers the taskbar, and the overlay shows on top.
Make a copy of the file before you change it so you can go back.

## Install

Download `Telementor-Setup-<version>.exe` from the
[latest release](https://github.com/githuian/Telementor/releases/latest) and run it. It installs for your
Windows user into `%LocalAppData%\Programs\Telementor` (no admin rights needed) and bundles .NET, so nothing
else is required. The installer isn't code-signed, so SmartScreen may warn you: choose *More info → Run anyway*.
Upgrading keeps your settings and saved laps in `%LocalAppData%\Telementor`. When they exist, the installer
shows an *Existing settings* page where you can untick either one to start fresh. Unticked items are moved to a
`backup-<date>` folder there, never deleted. Uninstall from Windows Settings → Apps. It asks whether to delete
your settings and laps too, and the default is to keep them. For silent installs, `/RESETSETTINGS` and
`/RESETLAPS` reset settings or laps on install, and `/DELETESETTINGS` deletes them on uninstall. Without these
switches, everything is kept.

### Making a release

Bump `<Version>` in `src/Telementor/Telementor.csproj`, commit, then push a matching tag:

```bash
git tag v0.2.0
git push origin v0.2.0
```

The `Release` GitHub Actions workflow builds the installer and publishes the release. To build the installer
locally (needs the .NET 8 SDK and [Inno Setup 6](https://jrsoftware.org/isinfo.php)):

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

## Build and run

Requires the .NET 8 SDK on Windows.

```bash
dotnet build -c Release
```

```bash
dotnet run --project src/Telementor -c Release
```

You can pass an `.ibt` or Garage 61 `.csv` path as the first argument to load it as the reference at startup:

```bash
src/Telementor/bin/Release/net8.0-windows/Telementor.exe "C:\Users\me\Documents\iRacing\telemetry\lap.ibt"
```

## Using it

The app runs from the tray icon; the top of its menu shows the version (and *Debug build* for Debug builds). The overlay is click-through, so it never steals input from the sim.

| Action | How |
| --- | --- |
| Move/resize the overlay | **Ctrl+Shift+L** (or tray → *Unlock overlay*) unlocks it and adds an orange border. Drag anywhere inside to move it, or drag an edge or the bottom-right corner to resize, then press it again to lock. The position is saved. If another app already owns a hotkey, a tray notification says so; use the tray menu instead. |
| Hide/show the overlay | **Ctrl+Shift+H**, or double-click the tray icon. The overlay also hides by itself whenever iRacing isn't in a session, and comes back when you join one (tray → *Show when not in a session* keeps it on screen). While unlocked it stays visible so you can position it. |
| Find laps on Garage 61 | Tray → *Search Garage 61: {track} · {car}* (e.g. *Search Garage 61: Circuit de Spa-Francorchamps (Grand Prix) · Mazda MX-5 Cup*) opens Garage 61's lap search in your browser, filtered to the session's track and car. Outside a session it reads *Open Garage 61 search* and opens the unfiltered search. If Telementor doesn't know Garage 61's IDs for the combo yet, it opens the unfiltered search: pick the track and car there, copy the address bar, then choose tray → *Save Garage 61 link for this track/car (from clipboard)*. |
| Find a track guide | Tray → *Find a track guide on YouTube: {track} · {car}* opens a YouTube search in your browser for a guide to the session's track, layout and car. It needs a session, because that's where the track and car come from. |
| Get the fastest lap from Garage 61 | Tray → *Log in to Garage 61…*, approve access in your browser, and pick your team under *Garage 61 team*. In a session, tray → *Download the fastest Garage 61 lap now* gets the fastest lap by a teammate, or by anyone else Garage 61 lets Telementor see, and makes it the reference. It also happens by itself when you join a session (tray → *Download the fastest Garage 61 lap when joining a session*, on by default), see [Garage 61 laps](#garage-61-laps). |
| Drive against its ghost in iRacing | In a test, time trial or time attack session, Telementor also saves that lap's ghost file for iRacing, see [iRacing ghosts](#iracing-ghosts). iRacing makes you load it yourself: *Settings*, search *comparison*, *Load Comparison Data*, and pick the file starting with *Telementor*. |
| Overlay a Garage 61 lap | Download the lap's telemetry CSV from Garage 61, then go to tray → *Load reference from Garage 61 CSV…* (opens in your laps folder if you set one, otherwise `Downloads`). The lap stays the reference across sessions and restarts until you pick another one. If the session's track length differs from the lap's by more than 3%, a tray notification warns you. |
| Use the fastest Garage 61 lap automatically | Keep Garage 61 CSV exports in `Downloads` or anywhere in the laps folder, sorted into subfolders however you like (e.g. `gt4\bmw\`). When you join a track/car, Telementor picks the fastest one for it as the reference (tray → *Auto-pick fastest Garage 61 lap (Downloads + laps folder)*, on by default; *Pick fastest Garage 61 lap now* reruns it, and waits up to 6 s for a file that's still downloading or in use). A file matches when its name contains every word of iRacing's car name and track/layout name (case, accents and punctuation ignored) and the lap's GPS track length is within 3% of the session's. A Garage 61 lap you loaded by hand for the same track is kept. With no match, your personal best is used. |
| Load a reference from an `.ibt` | Tray → *Load reference from .ibt…* (opens in your laps folder if you set one, otherwise `Documents\iRacing\telemetry`). The fastest valid lap in the file is used. |
| Choose the laps folder | Tray → *Laps folder: …* picks the folder (default `%LocalAppData%\Telementor\laps`). New personal bests are saved there, and it's searched with all its subfolders, see [Laps folder](#laps-folder). |
| Use the fastest `.ibt` or saved lap in the laps folder | Happens automatically when you join a track/car; tray → *Find fastest .ibt / saved lap in laps folder* reruns it and uses what it finds. |
| Compare to your best | Tray → *Use my best lap* |
| Compare to your last lap | Tray → *Use last lap* |
| Throttle sign | Tray → *Throttle sign* (on by default). A big green **THROTTLE** sign appears in the middle of the sim's window for just under a second as you pass a point where the reference lap gets back on the throttle, then fades away completely. *Throttle sign appears at …% throttle* sets how far the reference's pedal has to go: 10, 25, 50 (default), 75 or 90%, or any `ThrottleCuePercent` from 10 to 95 in `settings.json`. Downshift blips, short taps, part throttle below that level and easing off without releasing the pedal don't trigger it, and it stays off in the pits. It hides with the overlay. While the overlay is unlocked and you aren't driving, a faint sign shows where it will be. In pinnable mode it's a second window, *Telementor throttle sign*, which the brake sign shares. |
| Brake sign | Tray → *Brake sign* (on by default). Works like the throttle sign and appears in the same place: a big red **BRAKE** sign as you pass a point where the reference lap starts braking. *Brake sign appears at …% brake* sets how far the reference's pedal has to go: 10 (default), 25, 50, 75 or 90%, or any `BrakeCuePercent` from 10 to 95 in `settings.json`. Higher levels show it later and skip corners that need little brake. Short dabs don't trigger it. If both signs are due at once, the newer one is shown. |
| Line radar (experimental) | Tray → *Line radar* (off by default). A small window with a view from above: you in white, the reference and the line it drove in blue, and how many metres left or right of it you are. It starts below the middle of the sim's window; unlock the overlay to drag it elsewhere or resize it by its bottom right corner. It hides with the overlay, and in pinnable mode it's listed as *Telementor line radar*. It needs a reference with positions, which Garage 61 laps and `.ibt` laps have but laps Telementor recorded itself don't. iRacing doesn't report your own position live, so it's worked out from speed, heading and lap distance: it takes about 20 s of driving to settle, and is then normally within about 0.25 m. |
| Show/hide the speed chart | Tray → *Show speed chart* (off by default, remembered per car; when off, the throttle/brake trace uses the full height) |
| Shaded reference traces | Tray → *Shade under reference traces* (on by default; turn it off to draw the reference as plain lines) |
| Speed units | Tray → *Speed in mph* (km/h by default) |
| Off-track rule | Tray → *Off-track invalidates lap* (on by default) |
| Pin the overlay in VR | Tray → *Pinnable window (for VR window pinning)*. The overlay becomes a normal app window (with a taskbar button) so tools like Pimax's window pinning or OpenKneeboard can list it. It's no longer attached to the sim window, so on the desktop it may fall behind a borderless sim. |
| Start with Windows | Tray → *Start with Windows* (off by default; adds Telementor to your user's startup apps, no admin needed) |
| Try it without iRacing | Tray → *Demo mode (fake iRacing session)*, or start with `Telementor.exe --demo`. A made-up car laps a made-up 3.6 km track so you can see the overlay, deltas and personal bests; real iRacing is ignored until you turn it off. Demo laps are saved as `demo_telementor_demo.json` in the laps folder. |
| Updates | Telementor checks GitHub for a newer release 15 seconds after it starts and every 12 hours (tray → *Check for updates automatically*, on by default), or when you choose tray → *Check for updates now*. When one is found, a notification appears (held back until you leave an iRacing session) and tray → *Install update X.Y.Z…* shows up. Installing downloads the setup file, checks it against the release's size and SHA-256, installs it silently keeping your settings and laps, and restarts Telementor. |
| See saved laps | Tray → *Open laps folder* (opens the folder you chose) |

### What the overlay shows

- **Delta bar:** live elapsed time minus the reference time at the same lap-distance %. Green means
  you're ahead and red means you're behind; the bar fills completely at ±2 s. `INVALID` appears when
  the current lap won't count.
- **Reference:** the reference lap time and where it came from (`Local PB`, `Last lap`, `IBT …`, `G61 <driver>`),
  with its tires: `Dry tires`, `Wet tires` or `tires unknown`. The line turns orange when the lap was on the other kind of
  tires than the ones fitted now.
- **Speed trace and throttle/brake traces:** they cover 150 m behind to 500 m ahead of the car. The
  reference is drawn dimmed and your live inputs bright, and the traces wrap across start/finish.
  The car's automatic downshift blips are left out: your live throttle never shows more than the pedal
  itself (iRacing's `ThrottleRaw`), and short throttle spikes at a downshift while braking are hidden in the
  reference, including ones the driver made by foot. Files on disk aren't changed.

## Dry and wet tires

Telementor reads which tires are fitted from iRacing, and only picks laps on the same kind: dry laps for dry tires,
wet laps for wets. Different dry compounds count as the same. When you swap between dry and wet tires, it looks for a
new reference right away.

- Personal bests are kept separately for dry and wet tires.
- `.ibt` files hold the tires of each lap.
- Garage 61 CSVs don't say which tires were used. While you're logged in to Garage 61, Telementor looks them up by
  the lap ID in the file name. That works only for laps Garage 61 lets the app see (yours and your teammates').
- Laps whose tires aren't known, such as those saved by version 1.1.0 or older, are used as before on dry tires.
  On wets they're only used when there's no wet lap.

A reference you chose yourself from the tray menu stays, whatever the tires, until you choose another or change track
or car. *Use my best lap* follows the tires.

## Garage 61 CSV import

Garage 61 exports one lap per file, sampled at 60 Hz, with `Speed`, `LapDistPct`, `Throttle`, `Brake`, `Gear`, `SteeringWheelAngle` and GPS columns, but no time column. Telementor rebuilds elapsed time from the row number, using the lap time in the file name (`… - 07.48.607 - id.csv`), and measures the track length from the GPS points. If the rows don't match a steady sample rate, it falls back to integrating distance over speed. The file is only read from disk. The search menu item only hands a link to your browser.

## Garage 61 laps

*Download the fastest Garage 61 lap now* picks the fastest lap that:

- was driven by someone else: a teammate in the chosen Garage 61 team, or anyone whose laps Garage 61 lets Telementor see,
- is on the session's track and layout, in the same car, with the same setup type (open or fixed),
- was on the same kind of tires as yours now, dry or wet,
- is from the current season, and
- is a clean, full lap whose telemetry you're allowed to see.

While you're logged in, this also happens by itself when you join a session and when you swap between dry and wet tires. The
automatic lap only replaces a reference that Telementor chose, and only when it's faster. Turn it off with tray →
*Download the fastest Garage 61 lap when joining a session*.

Garage 61 limits apps to your own and your teammates' laps until it approves them for searching every lap you can see.
Telementor doesn't have that approval yet, so for now you get your teams' laps. Once it does, the search widens by itself,
without an update. To stay with the chosen team, turn off tray → *Look beyond my team (as far as Garage 61 allows)*.

There's no fallback to older seasons, the other setup type or other tires. If nothing fits, or Garage 61 can't be reached, your current reference stays, and a notification says why if you asked for the lap yourself. The lap is the reference until you pick another one, change track or car, or restart Telementor. Downloads are kept in `%LocalAppData%\Telementor\garage61` and reused; the automatic pick from `Downloads` and the laps folder doesn't look there, because it can't tell open from fixed setups.

You log in on Garage 61's own page in your browser, so Telementor never sees your password. It asks only for *driving data* (your laps and your teammates'), and only reads. The login is stored encrypted for your Windows user in `garage61-login.dat`, never in the settings or the log. Telementor contacts Garage 61 only while you're logged in: to find and download laps, and to look up the tires of CSV laps it considers. *Log out of Garage 61* deletes the login from your computer.

### iRacing ghosts

The lap's ghost, if Garage 61 has one, is saved in `Documents\iRacing\lapfiles\<track>` as `Telementor <lap time> <driver>_<car>.blap`. By itself that happens only in test, time trial and time attack sessions; *Download the fastest Garage 61 lap now* does it in any session. Turn it off with tray → *Save the lap's ghost for iRacing too*.

Apps can't load a ghost into iRacing, so do that part in the sim:

1. Open *Settings*, search for *comparison*, and click *Load* next to *Load Comparison Data*.
2. Pick the file starting with *Telementor*. Its name is also in the tray menu as *Load in iRacing: …*; click that to see the file in its folder.
3. Turn on the reference car.

Saved ghosts stay until you delete them.

## Personal bests

Every valid lap that beats the stored best for the current track/car combo is saved to:

```
{laps folder}\{TrackID}_{CarPath}.json       on dry tires
{laps folder}\{TrackID}_{CarPath}_wet.json   on wet tires
```

The laps folder is `%LocalAppData%\Telementor\laps` unless you chose another one. Changing it doesn't move
laps that are already saved; copy them into the new folder (any subfolder works) to keep using them.

A saved lap is only ever replaced by a faster one. A file that isn't a valid lap (damaged, for example) is kept as
`{TrackID}_{CarPath}.json.unreadable-<date>` when a new personal best takes its place. If a personal best can't be
saved, say because the laps folder's drive is unplugged, a notification says why, and Telementor tries again when
it closes or when you choose another laps folder.

When the session's combo changes, that file is loaded as the reference automatically. If you loaded
an `.ibt` reference for the same combo, it is kept. Laps loaded from `.ibt` files are never written
over your personal best.

A lap counts as valid only if all of these hold:

- it started at the start/finish line
- the car was never on pit road
- the car never went off track (`PlayerTrackSurface == OffTrack`; you can turn this rule off)
- telemetry never had a gap of more than 1 s
- there were no backward or teleport jumps in lap distance (resets and tows restart the lap as invalid)

Laps are resampled onto a 2000-point lap-distance grid (time, speed, throttle, brake, gear, steering).

## Laps folder

When you join a track/car (and when you choose a new laps folder), Telementor searches the laps folder
**and all its subfolders** for that track and car:

- Garage 61 CSV exports (`Garage 61 - … .csv`), matched as described above, together with the top level
  of `Downloads`
- `.ibt` telemetry files recorded with the same track and car
- saved laps named `{TrackID}_{CarPath}.json` or `{TrackID}_{CarPath}_wet.json`

The fastest Garage 61 lap becomes the reference when auto-pick is on. Otherwise the fastest `.ibt` or saved lap
does, but only when it's faster than your personal best. A lap you picked yourself is kept.

Reading a whole `.ibt` is slow, so the first search reads only each file's header to learn its track and car,
and fully scans only the files for the current one. What it learns is cached in
`%LocalAppData%\Telementor\ibt-index.json` (by path, size and modified time), so later searches only open new
or changed files.

Settings (overlay bounds, units, options) are stored in `%LocalAppData%\Telementor\settings.json`, with the
previous save next to it as `settings.json.bak`. If the main file is missing or can't be read, the backup is used
and a notification says so. An unreadable file is kept as `settings.json.unreadable-<date>`. To reset the
settings by hand, quit Telementor and delete both `settings.json` and `settings.json.bak`. If a save fails, a
notification says so.

The overlay's position and size are saved per car (by iRacing `CarPath`). While it's unlocked, any move or resize
is saved automatically: half a second after you stop dragging, or two seconds after a move by a keyboard shortcut
or another program. Locking saves it too. Moves Windows makes when the screens change, for example when a monitor
turns off, aren't saved, and the overlay goes back to its saved position. While the saved position is on a screen
that's off, the overlay sits at the top left instead, and only moving it there replaces the saved position.

When you switch cars, the overlay jumps to that car's saved bounds, and a tray notification says the saved position
was loaded for that car. A car you haven't placed yet keeps the overlay where it is, and a notification says that
car has no saved position yet. To save the position for that car, unlock the overlay, move it if you like, and lock
it again.

Until a car is loaded, the overlay sits where you last put it with no car loaded, or at the bottom centre of the
primary screen if you never have.

## Layout

```
src/Telementor/
  Telemetry/   irsdk header/var parsing, live memory-map reader, .ibt reader, session YAML
  Laps/        LapRecorder (shared by live + .ibt), LapData (2000-bin grid), LapStore,
               LapLibrary (laps-folder search + .ibt index), Garage 61 CSV import and auto-pick
  Overlay/     click-through topmost window, OnRender-based renderer, Win32 interop
  Assets/      Telementor.ico (generated by tools/make-icon.py; same design as docs/telementor-icon.svg)
  AppController.cs, TrayIcon.cs, Settings.cs, Program.cs
```

## Garage 61 search links

Garage 61 numbers tracks and cars with its own IDs, not iRacing's. Telementor ships a table that maps
iRacing `TrackID`/`CarID` to them in `src/Telementor/Assets/Garage61Map.json`, and links you save from
the tray are kept in `settings.json` and take priority. A saved link also teaches the track and the car
separately, so later combos that reuse either one need less setup.

To regenerate the table (needs a Garage 61 personal access token; the app never uses it):

```powershell
$env:GARAGE61_TOKEN = '<your token>'
powershell -ExecutionPolicy Bypass -File tools\make-garage61-map.ps1
```
