using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Telementor.Telemetry;

namespace Telementor.Laps
{
    /// <summary>
    /// Searches the laps folder, with all its subfolders, for the fastest lap of a track/car:
    /// saved laps named {combo}.json or {combo}_wet.json and iRacing .ibt files. (Garage 61 CSVs are found by Garage61AutoPick.)
    ///
    /// Reading a whole .ibt is slow, so the first search reads only each file's header to learn its
    /// track/car, and fully scans only the files of the combo being searched for. What it learns is kept in
    /// %LOCALAPPDATA%\Telementor\ibt-index.json, keyed by path, size and modified time, so later searches
    /// only open new or changed files.
    /// </summary>
    public sealed class LapLibrary
    {
        public sealed class IndexLap
        {
            public double Time { get; set; }
            public TireType Tires { get; set; }
        }

        public sealed class IndexEntry
        {
            public long Size { get; set; }
            public long ModifiedTicks { get; set; }
            public string ComboKey { get; set; } = "";
            /// <summary>Every valid lap; null = not scanned yet (or by a version that didn't keep the tires).</summary>
            public List<IndexLap>? Laps { get; set; }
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
            /// <summary>There are laps, but only on dry tires when wets are fitted now or the other way round.</summary>
            public bool OnlyOtherTires { get; set; }
        }

        private readonly string _indexPath;
        private readonly object _lock = new object();
        private readonly SemaphoreSlim _searchGate = new SemaphoreSlim(1, 1);
        private Dictionary<string, IndexEntry>? _index;

        public LapLibrary(string? indexPath = null)
        {
            _indexPath = indexPath ?? System.IO.Path.Combine(AppPaths.Root, "ibt-index.json");
        }

        /// <param name="now">The tires fitted now: laps on the other kind are left out.</param>
        public Result FindBest(string folder, string comboKey, bool offTrackInvalidates, TireType now, CancellationToken ct)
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

                // Saved laps: {combo}.json and {combo}_wet.json in any subfolder.
                bool anyLap = false;
                foreach (bool wet in new[] { false, true })
                foreach (var path in Directory.EnumerateFiles(folder, LapStore.FileName(comboKey, wet), options))
                {
                    ct.ThrowIfCancellationRequested();
                    res.SavedLaps++;
                    var lap = LapStore.LoadFile(path);
                    anyLap |= lap != null;
                    if (lap != null && Tires.IsBetter(lap, res.Best, now))
                    {
                        res.Best = lap;
                        res.Path = path;
                        res.FromIbt = false;
                    }
                }

                string? ibtPath = null;
                IndexLap? ibtBest = null;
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
                            e.Laps = new List<IndexLap>();
                        }
                        lock (_lock) _index![path] = e;
                        dirty = true;
                    }

                    if (!string.Equals(e.ComboKey, comboKey, StringComparison.OrdinalIgnoreCase)) continue;
                    res.IbtMatching++;

                    LapData? lap = null; // when known from the index, it's read only if it wins
                    if (e.Laps == null || e.OffTrackInvalidates != offTrackInvalidates)
                    {
                        var laps = new List<IndexLap>();
                        try { lap = BestInIbt(path, offTrackInvalidates, now, laps); }
                        catch (Exception ex) { Log.Info($"Laps folder: scanning {path} failed: {ex.Message}"); }
                        e.Laps = laps;
                        e.OffTrackInvalidates = offTrackInvalidates;
                        dirty = true;
                    }
                    anyLap |= e.Laps.Count > 0;
                    foreach (var l in e.Laps)
                    {
                        bool better = ibtBest == null
                            ? Tires.Match(l.Tires, now)
                            : Tires.IsBetter(l.Tires, l.Time, ibtBest.Tires, ibtBest.Time, now);
                        if (!better) continue;
                        ibtBest = l;
                        ibtPath = path;
                        ibtLap = lap;
                    }
                }

                if (ibtPath != null && (res.Best == null
                    || Tires.IsBetter(ibtBest!.Tires, ibtBest.Time, res.Best.Tires, res.Best.LapTime, now)))
                {
                    if (ibtLap == null)
                    {
                        try { ibtLap = BestInIbt(ibtPath, offTrackInvalidates, now); }
                        catch (Exception ex) { Log.Info($"Laps folder: reading {ibtPath} failed: {ex.Message}"); }
                    }
                    if (ibtLap != null && Tires.IsBetter(ibtLap, res.Best, now))
                    {
                        res.Best = ibtLap;
                        res.Path = ibtPath;
                        res.FromIbt = true;
                    }
                }

                res.OnlyOtherTires = res.Best == null && anyLap;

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
                    + (res.Best != null ? $"best {LapData.FormatLapTime(res.Best.LapTime)} ({Tires.Describe(res.Best.Tires)}) from {res.Path}" : "no lap"));
                return res;
            }
            finally
            {
                _searchGate.Release();
            }
        }

        /// <summary>
        /// The fastest valid lap in an .ibt file on the tires fitted now (Unknown: on any), stamped with its track/car.
        /// Null when there's none.
        /// </summary>
        /// <param name="all">Gets every valid lap's time and tires.</param>
        public static LapData? BestInIbt(string path, bool offTrackInvalidates, TireType now, List<IndexLap>? all = null)
        {
            using var ibt = IbtFile.Open(path);
            var recorder = new LapRecorder(trackLive: false) { OffTrackInvalidates = offTrackInvalidates };
            LapData? fastest = null;
            recorder.LapCompleted += lap =>
            {
                if (!lap.IsValid) return;
                lap.Tires = ibt.Session.TiresOf(lap.TireCompound);
                all?.Add(new IndexLap { Time = lap.LapTime, Tires = lap.Tires });
                if (Tires.IsBetter(lap, fastest, now)) fastest = lap;
            };
            foreach (var frame in ibt.ReadFrames()) recorder.Add(frame);

            if (fastest != null)
            {
                Stamp(fastest, ibt.Session);
                if (fastest.TrackLengthMeters <= 0) fastest.TrackLengthMeters = ibt.Session.TrackLengthMeters;
            }
            return fastest;
        }

        /// <summary>Records which track/car a lap belongs to, and what kind of tires it was on.</summary>
        public static void Stamp(LapData lap, SessionInfo s)
        {
            lap.ComboKey = s.ComboKey;
            lap.TrackName = s.TrackFullName;
            lap.CarName = s.CarScreenName;
            lap.TrackLengthMeters = s.TrackLengthMeters;
            lap.Tires = s.TiresOf(lap.TireCompound);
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
