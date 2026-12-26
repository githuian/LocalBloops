using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Telementor.Laps;

namespace Telementor
{
    public sealed class OverlayBounds
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    public sealed class Settings
    {
        /// <summary>
        /// Overlay bounds used when no car is known. The position counts only if <see cref="StartPositionSet"/>;
        /// the size is always the default for a car with no saved bounds yet.
        /// </summary>
        public double Left { get; set; } = 40;
        public double Top { get; set; } = 40;
        public double Width { get; set; } = 520;
        public double Height { get; set; } = 240;

        /// <summary>
        /// The user put the overlay at Left, Top while no car was known. Until then it starts at the bottom
        /// centre. A separate flag because every older settings file holds the default position, 40,40.
        /// </summary>
        public bool StartPositionSet { get; set; }

        /// <summary>Overlay bounds per car, keyed by iRacing CarPath.</summary>
        public Dictionary<string, OverlayBounds> CarBounds { get; set; } = new Dictionary<string, OverlayBounds>();

        /// <summary>Saved bounds for this car, or for when no car is known. Null when there are none yet.</summary>
        public OverlayBounds? GetBounds(string? carPath)
        {
            if (string.IsNullOrEmpty(carPath))
                return StartPositionSet ? new OverlayBounds { Left = Left, Top = Top, Width = Width, Height = Height } : null;
            return CarBounds != null && CarBounds.TryGetValue(carPath, out var b) ? b : null;
        }

        /// <summary>Stores bounds for the car, or for when no car is known.</summary>
        public void SetBounds(string? carPath, double left, double top, double width, double height)
        {
            if (string.IsNullOrEmpty(carPath))
            {
                Left = left;
                Top = top;
                Width = width;
                Height = height;
                StartPositionSet = true;
                return;
            }
            CarBounds ??= new Dictionary<string, OverlayBounds>();
            CarBounds[carPath] = new OverlayBounds { Left = left, Top = top, Width = width, Height = height };
        }

        /// <summary>"kmh" or "mph".</summary>
        public string SpeedUnit { get; set; } = "kmh";
        [JsonIgnore]
        public bool UseMph => string.Equals(SpeedUnit, "mph", StringComparison.OrdinalIgnoreCase);

        public bool OffTrackInvalidatesLap { get; set; } = true;

        /// <summary>Shade the area under the reference traces instead of drawing just a line.</summary>
        public bool FillReferenceTraces { get; set; } = true;

        /// <summary>Flash a THROTTLE sign mid-screen where the reference lap gets on the throttle.</summary>
        public bool ShowThrottleCue { get; set; } = true;

        /// <summary>How far the reference's throttle has to go for that, in percent (10 to 95).</summary>
        public int ThrottleCuePercent { get; set; } = 50;

        /// <summary>Flash a BRAKE sign mid-screen where the reference lap starts braking.</summary>
        public bool ShowBrakeCue { get; set; } = true;

        /// <summary>
        /// How far the reference's brake has to go for that, in percent (10 to 95). Lower than for the throttle:
        /// many corners need little brake, and the start of braking is what counts.
        /// </summary>
        public int BrakeCuePercent { get; set; } = 10;

        /// <summary>Show how far left or right of the reference line the car is.</summary>
        public bool ShowLineRadar { get; set; }

        /// <summary>Where the user put the line radar, in screen pixels; null for its default place.</summary>
        public OverlayBounds? LineRadarBounds { get; set; }

        public double MetersBehind { get; set; } = 150;
        public double MetersAhead { get; set; } = 500;
        public bool OverlayHidden { get; set; }

        /// <summary>Keep the overlay on screen while iRacing isn't in a session (off: it hides).</summary>
        public bool ShowOutsideSession { get; set; }

        /// <summary>Make the overlay a normal app window so VR window-pinning tools can list it.</summary>
        public bool PinnableWindow { get; set; }
        /// <summary>
        /// Speed chart visibility when no car is known, or for a car that hasn't set its own. Hidden by
        /// default. Saved under a new name because older versions wrote their default, "ShowSpeedChart":
        /// true, into every settings file, which would keep the chart on after an upgrade.
        /// </summary>
        [JsonPropertyName("ShowSpeedChartDefault")]
        public bool ShowSpeedChart { get; set; }

        /// <summary>Speed chart visibility per car, keyed by iRacing CarPath.</summary>
        public Dictionary<string, bool> CarShowSpeedChart { get; set; } = new Dictionary<string, bool>();

        public bool GetShowSpeedChart(string? carPath)
        {
            if (!string.IsNullOrEmpty(carPath) && CarShowSpeedChart != null && CarShowSpeedChart.TryGetValue(carPath, out var show))
                return show;
            return ShowSpeedChart;
        }

        public void SetShowSpeedChart(string? carPath, bool show)
        {
            if (string.IsNullOrEmpty(carPath))
            {
                ShowSpeedChart = show;
                return;
            }
            CarShowSpeedChart ??= new Dictionary<string, bool>();
            CarShowSpeedChart[carPath] = show;
        }

        /// <summary>Garage 61 CSV used as the reference; reloaded on startup.</summary>
        public string? Garage61Reference { get; set; }

        /// <summary>Garage61Reference was chosen by the auto-pick (so a faster download may replace it).</summary>
        public bool Garage61ReferenceAutoPicked { get; set; }

        /// <summary>On joining a track/car, use the fastest matching Garage 61 CSV in Downloads or the laps folder.</summary>
        public bool AutoPickGarage61 { get; set; } = true;

        /// <summary>
        /// Folder for laps: personal bests are saved here, and it's searched (with all subfolders) for
        /// Garage 61 CSVs, .ibt files and saved laps. Null or empty means the default, AppPaths.LapsDir.
        /// </summary>
        public string? LapsFolder { get; set; }

        [JsonIgnore]
        public string EffectiveLapsFolder => string.IsNullOrWhiteSpace(LapsFolder) ? AppPaths.LapsDir : LapsFolder!;

        /// <summary>Look for a newer release on GitHub at startup and twice a day.</summary>
        public bool CheckForUpdates { get; set; } = true;

        /// <summary>Slug of the Garage 61 team whose laps to use. The login itself is never kept in this file.</summary>
        public string? Garage61Team { get; set; }

        /// <summary>While logged in to Garage 61, get the fastest lap on joining a session.</summary>
        public bool AutoTeamLap { get; set; } = true;

        /// <summary>Look for that lap beyond the team too, as far as Garage 61 lets the app.</summary>
        public bool Garage61Everyone { get; set; } = true;

        /// <summary>Also save that lap's ghost file for iRacing, in sessions where iRacing can show it.</summary>
        public bool SaveGhosts { get; set; } = true;

        /// <summary>Garage 61 track IDs saved from search links, keyed by iRacing TrackID.</summary>
        public Dictionary<string, int> Garage61Tracks { get; set; } = new Dictionary<string, int>();

        /// <summary>Garage 61 car IDs saved from search links, keyed by iRacing CarID.</summary>
        public Dictionary<string, int> Garage61Cars { get; set; } = new Dictionary<string, int>();

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

        /// <summary>Settings this version doesn't know (saved by a newer one), kept so a save doesn't drop them.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; set; }

        /// <summary>What to tell the user when settings.json couldn't be used at startup; null when all was well.</summary>
        [JsonIgnore]
        public string? LoadProblem { get; private set; }

        /// <summary>Raised with the reason when saving starts to fail; not again until a save has worked.</summary>
        public event Action<string>? SaveFailed;
        private bool _saveFailing;

        private readonly object _saveLock = new object();
        private string _path = AppPaths.SettingsFile;
        private string? _lastWritten;
        /// <summary>There's a settings.json we couldn't read. It's set aside, not overwritten, by the next save.</summary>
        private bool _unreadFile;

        private static string BackupOf(string path) => path + ".bak";

        /// <summary>
        /// Reads settings.json, or the backup of the save before it when that can't be read. Defaults are
        /// used only when there's nothing readable, and even then the unreadable file is kept.
        /// </summary>
        public static Settings Load(string? path = null)
        {
            path ??= AppPaths.SettingsFile;
            var s = TryRead(path);
            if (s == null)
            {
                bool unread = File.Exists(path);
                s = TryRead(BackupOf(path));
                if (s != null)
                {
                    s.LoadProblem = "The settings file was missing or unreadable, so your settings were restored from the backup.";
                    Log.Info($"Settings restored from {BackupOf(path)}");
                }
                else
                {
                    s = new Settings();
                    if (unread)
                        s.LoadProblem = "The settings file couldn't be read, so Telementor started with default settings. "
                            + "The unreadable file is kept in the same folder.";
                    Log.Info($"No usable settings at {path}; using defaults");
                }
                s._unreadFile = unread;
            }
            s.Garage61Reference = AppPaths.AfterMove(s.Garage61Reference);
            s.LapsFolder = AppPaths.AfterMove(s.LapsFolder);
            s._path = path;
            return s;
        }

        /// <summary>Null when the file is missing or can't be used. A locked file is retried for about 3 s.</summary>
        private static Settings? TryRead(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (!File.Exists(path)) return null;
                    var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json);
                    if (s == null) throw new JsonException("The file holds no settings.");
                    Log.Info($"Settings loaded from {path} ({s.CarBounds?.Count ?? 0} car layouts)");
                    return s;
                }
                catch (Exception ex) when (attempt < 15 && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(200);
                }
                catch (Exception ex)
                {
                    Log.Error($"Loading settings from {path} failed", ex);
                    return null;
                }
            }
        }

        /// <summary>
        /// Writes a temporary file and swaps it in, so being closed or losing power mid-save leaves the old
        /// settings intact. The previous version is kept as settings.json.bak.
        /// </summary>
        public void Save()
        {
            string? problem = null;
            lock (_saveLock)
            {
                try
                {
                    string json = JsonSerializer.Serialize(this, Json);
                    if (json == _lastWritten && File.Exists(_path)) return;

                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    string temp = _path + ".tmp";
                    using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        f.Write(Encoding.UTF8.GetBytes(json));
                        f.Flush(flushToDisk: true);
                    }

                    if (_unreadFile && File.Exists(_path))
                    {
                        string aside = $"{_path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
                        File.Move(_path, aside);
                        Log.Info($"Kept the unreadable settings file as {aside}");
                    }
                    _unreadFile = false;

                    SwapIn(temp);
                    _lastWritten = json;
                    _saveFailing = false;
                }
                catch (Exception ex)
                {
                    Log.Error("Saving settings failed", ex);
                    if (!_saveFailing) problem = ex.Message;
                    _saveFailing = true;
                }
            }
            if (problem != null) SaveFailed?.Invoke(problem);
        }

        private void SwapIn(string temp)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(_path)) File.Replace(temp, _path, BackupOf(_path), ignoreMetadataErrors: true);
                    else File.Move(temp, _path);
                    return;
                }
                catch (Exception ex) when (attempt < 5 && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(50); // a virus scanner or backup tool has it open for a moment
                }
            }
        }
    }
}
