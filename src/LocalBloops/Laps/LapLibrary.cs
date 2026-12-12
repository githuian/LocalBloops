using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using LocalBloops.Telemetry;

namespace LocalBloops.Laps
{
    /// <summary>
    /// Searches the laps folder, with all its subfolders, for the fastest lap of a track/car:
    /// saved laps named {combo}.json and iRacing .ibt files. (Garage 61 CSVs are found by Garage61AutoPick.)
    ///
    /// Reading a whole .ibt is slow, so the first search reads only each file's header to learn its
    /// track/car, and fully scans only the files of the combo being searched for. What it learns is kept in
    /// %LOCALAPPDATA%\LocalBloops\ibt-index.json, keyed by path, size and modified time, so later searches
    /// only open new or changed files.
    /// </summary>
    public sealed class LapLibrary
    {
        public sealed class IndexEntry
        {
            public long Size { get; set; }
            public long ModifiedTicks { get; set; }
            public string ComboKey { get; set; } = "";
            /// <summary>Fastest valid lap; 0 = none; -1 = not scanned yet.</summary>
            public double BestLap { get; set; } = -1;
            public bool OffTrackInvalidates { get; set; }
        }

        public sealed class Result
        {
            public LapData? Best { get; set; }
            /// <summary>File the best lap came from.</summary>
            public string? Path { get; set; }
            public bool FromIbt { get; set; }
            public int SavedLaps { get; set; }
            public int IbtFiles { get; set; }
            public int IbtMatching { get; set; }
        }

        private readonly string _indexPath;
        private readonly object _lock = new object();
        private readonly SemaphoreSlim _searchGate = new SemaphoreSlim(1, 1);
        private Dictionary<string, IndexEntry>? _index;

        public LapLibrary(string? indexPath = null)
        {
            _indexPath = indexPath ?? System.IO.Path.Combine(AppPaths.Root, "ibt-index.json");
        }

        public Result FindBest(string folder, string comboKey, bool offTrackInvalidates, CancellationToken ct)
        {
            var res = new Result();
            if (string.IsNullOrEmpty(comboKey) || !Directory.Exists(folder)) return res;

            _searchGate.Wait(ct);
            try
            {
                LoadIndex();
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive,
                };

                // Saved laps: {combo}.json in any subfolder.
                foreach (var path in Directory.EnumerateFiles(folder, comboKey + ".json", options))
                {
                    ct.ThrowIfCancellationRequested();
                    res.SavedLaps++;
                    var lap = LapStore.LoadFile(path);
                    if (lap != null && (res.Best == null || lap.LapTime < res.Best.LapTime))
                    {
                        res.Best = lap;
                        res.Path = path;
                        res.FromIbt = false;
                    }
                }

                string? ibtPath = null;
                double ibtTime = double.MaxValue;
                LapData? ibtLap = null;
                bool dirty = false;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var path in Directory.EnumerateFiles(folder, "*.ibt", options))
                {
                    ct.ThrowIfCancellationRequested();
                    res.IbtFiles++;
                    seen.Add(path);
                    FileInfo fi;
                    try { fi = new FileInfo(path); } catch { continue; }

                    IndexEntry? e;
                    lock (_lock) _index!.TryGetValue(path, out e);
                    if (e == null || e.Size != fi.Length || e.ModifiedTicks != fi.LastWriteTimeUtc.Ticks)
                    {
                        e = new IndexEntry { Size = fi.Length, ModifiedTicks = fi.LastWriteTimeUtc.Ticks };
                        try
                        {
                            using var ibt = IbtFile.Open(path);
                            e.ComboKey = ibt.Session.ComboKey;
                        }
                        catch (Exception ex)
                        {
                            Log.Info($"Laps folder: can't read {path}: {ex.Message}");
                            e.BestLap = 0;
                        }
                        lock (_lock) _index![path] = e;
                        dirty = true;
                    }

                    if (!string.Equals(e.ComboKey, comboKey, StringComparison.OrdinalIgnoreCase)) continue;
                    res.IbtMatching++;

                    if (e.BestLap < 0 || e.OffTrackInvalidates != offTrackInvalidates)
                    {
                        LapData? lap = null;
                        try { lap = FastestInIbt(path, offTrackInvalidates); }
                        catch (Exception ex) { Log.Info($"Laps folder: scanning {path} failed: {ex.Message}"); }
                        e.BestLap = lap?.LapTime ?? 0;
                        e.OffTrackInvalidates = offTrackInvalidates;
                        dirty = true;
                        if (lap != null && lap.LapTime < ibtTime)
                        {
                            ibtTime = lap.LapTime;
                            ibtPath = path;
                            ibtLap = lap;
                        }
                    }
                    else if (e.BestLap > 0 && e.BestLap < ibtTime)
                    {
                        ibtTime = e.BestLap;
                        ibtPath = path;
                        ibtLap = null; // known from the index; read it only if it wins
                    }
                }

                if (ibtPath != null && (res.Best == null || ibtTime < res.Best.LapTime))
                {
                    if (ibtLap == null)
                    {
                        try { ibtLap = FastestInIbt(ibtPath, offTrackInvalidates); }
                        catch (Exception ex) { Log.Info($"Laps folder: reading {ibtPath} failed: {ex.Message}"); }
                    }
                    if (ibtLap != null && (res.Best == null || ibtLap.LapTime < res.Best.LapTime))
                    {
                        res.Best = ibtLap;
                        res.Path = ibtPath;
                        res.FromIbt = true;
                    }
                }

                // Forget files that are gone from this folder.
                lock (_lock)
                {
                    string root = System.IO.Path.GetFullPath(folder).TrimEnd('\\') + "\\";
                    var gone = new List<string>();
                    foreach (var k in _index!.Keys)
                        if (k.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !seen.Contains(k)) gone.Add(k);
                    foreach (var k in gone) _index.Remove(k);
                    if (gone.Count > 0) dirty = true;
                }
                if (dirty) SaveIndex();

                Log.Info($"Laps folder search in {folder}: {res.SavedLaps} saved lap(s), {res.IbtMatching} of {res.IbtFiles} .ibt file(s) match {comboKey}; "
                    + (res.Best != null ? $"best {LapData.FormatLapTime(res.Best.LapTime)} from {res.Path}" : "no lap"));
                return res;
            }
            finally
            {
                _searchGate.Release();
            }
        }

        /// <summary>The fastest valid lap in an .ibt file, stamped with its track/car, or null.</summary>
        public static LapData? FastestInIbt(string path, bool offTrackInvalidates)
        {
            using var ibt = IbtFile.Open(path);
            var recorder = new LapRecorder(trackLive: false) { OffTrackInvalidates = offTrackInvalidates };
            LapData? fastest = null;
            recorder.LapCompleted += lap =>
            {
                if (lap.IsValid && (fastest == null || lap.LapTime < fastest.LapTime)) fastest = lap;
            };
            foreach (var frame in ibt.ReadFrames()) recorder.Add(frame);

            if (fastest != null)
            {
                Stamp(fastest, ibt.Session);
                if (fastest.TrackLengthMeters <= 0) fastest.TrackLengthMeters = ibt.Session.TrackLengthMeters;
            }
            return fastest;
        }

        /// <summary>Records which track/car a lap belongs to.</summary>
        public static void Stamp(LapData lap, SessionInfo s)
        {
            lap.ComboKey = s.ComboKey;
            lap.TrackName = s.TrackFullName;
            lap.CarName = s.CarScreenName;
            lap.TrackLengthMeters = s.TrackLengthMeters;
        }

        private void LoadIndex()
        {
            lock (_lock)
            {
                if (_index != null) return;
                Dictionary<string, IndexEntry>? loaded = null;
                try
                {
                    if (File.Exists(_indexPath))
                        loaded = JsonSerializer.Deserialize<Dictionary<string, IndexEntry>>(File.ReadAllText(_indexPath));
                }
                catch (Exception ex)
                {
                    Log.Info($"Laps folder: ignoring unreadable {_indexPath}: {ex.Message}");
                }
                _index = loaded != null
                    ? new Dictionary<string, IndexEntry>(loaded, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private void SaveIndex()
        {
            try
            {
                string json;
                lock (_lock) json = JsonSerializer.Serialize(_index);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_indexPath)!);
                string tmp = _indexPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _indexPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Info($"Laps folder: saving {_indexPath} failed: {ex.Message}");
            }
        }
    }
}
