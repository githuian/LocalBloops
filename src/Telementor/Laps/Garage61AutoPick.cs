using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Telementor.Telemetry;

namespace Telementor.Laps
{
    /// <summary>
    /// Finds the fastest Garage 61 CSV export on disk for the current track/car, in Downloads and in the
    /// laps folder (including its subfolders). Only reads files the user has downloaded; nothing is fetched.
    ///
    /// Garage 61 names its exports "Garage 61 - {driver} - {car} - {track (layout)} - {m.ss.fff} - {id}.csv",
    /// and its names differ a little from iRacing's ("Global Mazda MX-5 Cup" vs "Mazda MX-5 Cup"). A file
    /// matches when every word of iRacing's car name is in the file's car name, every word of iRacing's
    /// track name and layout is in the file's track name (case, accents and punctuation ignored), and
    /// the track length measured from the lap's GPS is within 3% of iRacing's.
    /// </summary>
    public static class Garage61AutoPick
    {
        private const double MaxLengthDiff = 0.03;
        private const int MaxFilesToOpen = 6;
        private const int MaxLookups = 20;

        // A lap picked right after downloading it may still be locked (browser, virus scan), empty or
        // half-written. Such files are retried for a while before settling for a slower lap.
        private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);

        /// <summary>What browsers append to the name while a download is running.</summary>
        private static readonly string[] PartialSuffixes = { ".crdownload", ".part", ".partial", ".opdownload" };

        public static string DefaultFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        /// <summary>A folder to look in, with or without its subfolders.</summary>
        public readonly struct SearchFolder
        {
            public SearchFolder(string path, bool recursive)
            {
                Path = path;
                Recursive = recursive;
            }

            public string Path { get; }
            public bool Recursive { get; }
        }

        /// <summary>Downloads (top level only, as before) and the laps folder with all its subfolders.</summary>
        public static SearchFolder[] FoldersFor(string lapsFolder) => new[]
        {
            new SearchFolder(DefaultFolder, recursive: false),
            new SearchFolder(lapsFolder, recursive: true),
        };

        /// <summary>"Downloads and E:\Laps (with subfolders)" for messages.</summary>
        public static string Describe(IEnumerable<SearchFolder> folders) =>
            string.Join(" and ", folders.Select(f => f.Path + (f.Recursive ? " (with subfolders)" : "")));

        public sealed class Candidate
        {
            public Candidate(string path, string driver, string car, string track, double lapTime, string id, bool downloading = false)
            {
                Id = id;
                Downloading = downloading;
                Path = path;
                Driver = driver;
                Car = car;
                Track = track;
                LapTime = lapTime;
            }

            public string Path { get; }
            public string Driver { get; }
            public string Car { get; }
            public string Track { get; }
            public double LapTime { get; }
            /// <summary>Garage 61's lap ID; empty when the name has none.</summary>
            public string Id { get; }
            public TireType Tires { get; set; }
            /// <summary>The browser hasn't finished this file (it still has its temporary name).</summary>
            public bool Downloading { get; }
        }

        public sealed class Pick
        {
            public Pick(string path, Garage61Csv.Result result, int matches)
            {
                Path = path;
                Result = result;
                Matches = matches;
            }

            public string Path { get; }
            public Garage61Csv.Result Result { get; }
            /// <summary>How many files matched by name and tires (before the track-length check).</summary>
            public int Matches { get; }
        }

        /// <summary>Exports in the folders whose names match the session's track and car, fastest first.</summary>
        public static List<Candidate> FindCandidates(IEnumerable<SearchFolder> folders, SessionInfo session)
        {
            var result = new List<Candidate>();
            if (!session.HasCombo) return result;

            var carWords = Words(session.CarScreenName.Length > 0 ? session.CarScreenName : session.CarPath);
            var trackWords = Words(session.TrackDisplayName + " " + session.TrackConfigName);
            if (carWords.Count == 0 || trackWords.Count == 0) return result;

            // The laps folder may be Downloads itself or sit inside it: count each file once.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders)
            {
                if (string.IsNullOrEmpty(folder.Path) || !Directory.Exists(folder.Path)) continue;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = folder.Recursive,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive,
                };
                try
                {
                    foreach (var path in Directory.EnumerateFiles(folder.Path, "Garage 61 - *", options))
                    {
                        string name = Path.GetFileName(path);
                        string? partial = PartialSuffixes.FirstOrDefault(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));
                        if (partial != null) name = name.Substring(0, name.Length - partial.Length);
                        if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) continue;
                        if (partial != null && !IsFresh(path)) continue; // an abandoned download
                        if (!seen.Add(Path.GetFullPath(path))) continue;
                        var meta = Garage61Csv.ParseFileName(Path.GetFileNameWithoutExtension(name));
                        if (meta.Car.Length == 0 || meta.Track.Length == 0) continue;
                        if (!carWords.IsSubsetOf(Words(meta.Car)) || !trackWords.IsSubsetOf(Words(meta.Track))) continue;
                        result.Add(new Candidate(path, meta.Driver, meta.Car, meta.Track, meta.LapTime, meta.Id, partial != null));
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"Garage 61 auto-pick: can't list {folder.Path}", ex);
                }
            }

            // Fastest first; files without a lap time in the name go last.
            return result.OrderBy(c => c.LapTime > 0 ? c.LapTime : double.MaxValue).ToList();
        }

        /// <summary>
        /// The fastest matching export that loads and whose GPS track length agrees with the session.
        /// Opens at most a few files, fastest first. Pick is null when nothing fits. A file that isn't
        /// ready yet (just downloaded) is waited for, so this can block for a few seconds. Unreadable
        /// names the fastest matching file that had to be skipped because it couldn't be read.
        /// Laps on wet tires are never used for dry ones or the other way round; OtherTires counts the files left out for that.
        /// </summary>
        /// <param name="now">The tires fitted now.</param>
        /// <param name="lookUp">Finds the tire compounds of laps by Garage 61 lap ID.</param>
        public static (Pick? Pick, string? Unreadable, int OtherTires) FindFastest(IReadOnlyCollection<SearchFolder> folders,
            SessionInfo session, TireType now = TireType.Unknown, Func<IEnumerable<string>, Dictionary<string, int?>>? lookUp = null)
        {
            var clock = Stopwatch.StartNew();
            bool waited = false;
            while (true)
            {
                bool mayWait = clock.Elapsed < MaxWait;
                var pick = TryFindFastest(folders, session, now, lookUp, mayWait, out string? notReady, out string? unreadable, out int otherTires);
                if (notReady == null)
                {
                    if (waited) Log.Info($"Garage 61 auto-pick: waited {clock.ElapsedMilliseconds} ms for a file to be ready");
                    return (pick, unreadable, otherTires);
                }
                if (!waited) Log.Info($"Garage 61 auto-pick: waiting for {notReady}");
                waited = true;
                Thread.Sleep(RetryEvery);
            }
        }

        /// <summary>One pass over the files. With mayWait, stops at a file worth waiting for and returns it in notReady.</summary>
        private static Pick? TryFindFastest(IReadOnlyCollection<SearchFolder> folders, SessionInfo session,
            TireType now, Func<IEnumerable<string>, Dictionary<string, int?>>? lookUp, bool mayWait,
            out string? notReady, out string? unreadable, out int otherTires)
        {
            notReady = unreadable = null;
            var candidates = FindCandidates(folders, session);
            int found = candidates.Count;
            if (now != TireType.Unknown)
            {
                if (lookUp != null && found > 0)
                {
                    var compounds = lookUp(candidates.Take(MaxLookups).Select(c => c.Id));
                    foreach (var c in candidates) c.Tires = session.TiresOf(compounds.GetValueOrDefault(c.Id));
                }
                // On wet tires, laps with unknown tires go last. A stable sort, so the rest stays fastest first.
                candidates = candidates.Where(c => Tires.Match(c.Tires, now))
                    .OrderBy(c => now == TireType.Wet && c.Tires != now).ToList();
            }
            otherTires = found - candidates.Count;

            foreach (var c in candidates.Take(MaxFilesToOpen))
            {
                Garage61Csv.Result loaded;
                try
                {
                    if (c.Downloading) throw new IOException("still downloading");
                    loaded = Garage61Csv.Load(c.Path);
                }
                catch (Exception ex)
                {
                    // IOException: in use by another program. Anything else in a new file: not all there yet.
                    if (mayWait && (ex is IOException || IsFresh(c.Path)))
                    {
                        notReady = $"{Path.GetFileName(c.Path)} ({ex.Message})";
                        return null;
                    }
                    Log.Info($"Garage 61 auto-pick: skipping {Path.GetFileName(c.Path)}: {ex.Message}");
                    unreadable ??= Path.GetFileName(c.Path);
                    continue;
                }

                loaded.Lap.Tires = c.Tires;
                double sessionLen = session.TrackLengthMeters;
                double lapLen = loaded.Lap.TrackLengthMeters;
                if (sessionLen > 0 && lapLen > 0 && Math.Abs(lapLen - sessionLen) / sessionLen > MaxLengthDiff)
                {
                    Log.Info($"Garage 61 auto-pick: skipping {Path.GetFileName(c.Path)}: track length {lapLen / 1000:0.00} km vs session {sessionLen / 1000:0.00} km");
                    continue;
                }

                Log.Info($"Garage 61 auto-pick: chose {Path.GetFileName(c.Path)} ({LapData.FormatLapTime(loaded.Lap.LapTime)}, {Tires.Describe(c.Tires)}), "
                    + $"{candidates.Count} file(s) match '{session.TrackFullName}' / '{session.CarScreenName}' by name");
                return new Pick(c.Path, loaded, candidates.Count);
            }
            Log.Info($"Garage 61 auto-pick: nothing usable in {Describe(folders)}; {candidates.Count} file(s) match "
                + $"'{session.TrackFullName}' / '{session.CarScreenName}' by name, {otherTires} left out for their tires");
            return null;
        }

        /// <summary>Created or written moments ago, so it may still be on its way.</summary>
        private static bool IsFresh(string path)
        {
            try
            {
                var limit = DateTime.UtcNow - FreshFor;
                return File.GetLastWriteTimeUtc(path) > limit || File.GetCreationTimeUtc(path) > limit;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Lower-case words with accents and punctuation removed: "Nürburgring (GP-Strecke)" → nurburgring, gp, strecke.</summary>
        internal static HashSet<string> Words(string s)
        {
            var words = new HashSet<string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            foreach (char ch in s.Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
                else if (sb.Length > 0)
                {
                    words.Add(sb.ToString());
                    sb.Clear();
                }
            }
            if (sb.Length > 0) words.Add(sb.ToString());
            return words;
        }
    }
}
