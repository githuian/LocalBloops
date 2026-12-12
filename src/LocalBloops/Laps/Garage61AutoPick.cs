using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using LocalBloops.Telemetry;

namespace LocalBloops.Laps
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
            public Candidate(string path, string driver, string car, string track, double lapTime)
            {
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
            /// <summary>How many files matched by name (before the track-length check).</summary>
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
                    foreach (var path in Directory.EnumerateFiles(folder.Path, "Garage 61 - *.csv", options))
                    {
                        if (!seen.Add(Path.GetFullPath(path))) continue;
                        var meta = Garage61Csv.ParseFileName(Path.GetFileNameWithoutExtension(path));
                        if (meta.Car.Length == 0 || meta.Track.Length == 0) continue;
                        if (!carWords.IsSubsetOf(Words(meta.Car)) || !trackWords.IsSubsetOf(Words(meta.Track))) continue;
                        result.Add(new Candidate(path, meta.Driver, meta.Car, meta.Track, meta.LapTime));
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
        /// Opens at most a few files, fastest first. Null when nothing fits.
        /// </summary>
        public static Pick? FindFastest(IReadOnlyCollection<SearchFolder> folders, SessionInfo session)
        {
            var candidates = FindCandidates(folders, session);
            Log.Info($"Garage 61 auto-pick: {candidates.Count} file(s) in {Describe(folders)} match '{session.TrackFullName}' / '{session.CarScreenName}' by name");

            foreach (var c in candidates.Take(MaxFilesToOpen))
            {
                Garage61Csv.Result loaded;
                try
                {
                    loaded = Garage61Csv.Load(c.Path);
                }
                catch (Exception ex)
                {
                    Log.Info($"Garage 61 auto-pick: skipping {Path.GetFileName(c.Path)}: {ex.Message}");
                    continue;
                }

                double sessionLen = session.TrackLengthMeters;
                double lapLen = loaded.Lap.TrackLengthMeters;
                if (sessionLen > 0 && lapLen > 0 && Math.Abs(lapLen - sessionLen) / sessionLen > MaxLengthDiff)
                {
                    Log.Info($"Garage 61 auto-pick: skipping {Path.GetFileName(c.Path)}: track length {lapLen / 1000:0.00} km vs session {sessionLen / 1000:0.00} km");
                    continue;
                }

                Log.Info($"Garage 61 auto-pick: chose {Path.GetFileName(c.Path)} ({LapData.FormatLapTime(loaded.Lap.LapTime)})");
                return new Pick(c.Path, loaded, candidates.Count);
            }
            return null;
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
