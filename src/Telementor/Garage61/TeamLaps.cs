using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Telementor.Laps;
using Telementor.Telemetry;

namespace Telementor.Garage61
{
    /// <summary>
    /// Finds the fastest lap a teammate drove this season with the session's track, layout, car and setup type
    /// (open or fixed), on the same kind of tires (dry or wet), and downloads its telemetry. There's no fallback to
    /// other seasons, setup types or tires: a lap that can't be compared fairly is worse than none.
    /// </summary>
    public static class TeamLaps
    {
        private const int MaxDownloads = 5;

        public sealed class Result
        {
            public Result(G61Lap lap, Garage61Csv.Result loaded, int usable)
            {
                Lap = lap;
                Loaded = loaded;
                Usable = usable;
            }

            public G61Lap Lap { get; }
            public Garage61Csv.Result Loaded { get; }
            /// <summary>Teammates with a usable lap.</summary>
            public int Usable { get; }
        }

        /// <param name="now">The tires fitted now; Unknown for any.</param>
        /// <param name="folder">Where downloads are kept and reused.</param>
        public static async Task<Result> FindFastestAsync(Garage61Client client, SessionInfo session, G61Team team,
            long track, long car, TireType now, string folder, CancellationToken cancel)
        {
            bool fixedSetup = session.FixedSetup ?? throw new Garage61Exception(
                "iRacing hasn't said whether this session has a fixed or open setup, so there's no fair lap to pick.");
            string setup = SetupName(fixedSetup);
            string? me = client.Account?.Id;

            var laps = await client.FindTeamLapsAsync(track, car, team.Slug, fixedSetup, now == TireType.Wet, cancel).ConfigureAwait(false);
            var others = laps.Where(l => string.IsNullOrEmpty(me) || l.Driver?.Id != me).ToList();
            var usable = others.Where(l => l.IsUsable && Tires.Match(session.TiresOf(l.TireCompound), now))
                // On wet tires, laps with unknown tires go last.
                .OrderBy(l => now == TireType.Wet && session.TiresOf(l.TireCompound) != now).ThenBy(l => l.LapTime).ToList();
            int drivers = usable.Select(l => l.Driver?.Id).Distinct().Count();
            string onTires = now == TireType.Unknown ? "" : now == TireType.Wet ? " on wet tires" : " on dry tires";
            Log.Info($"Garage 61 team '{team.Slug}': {laps.Count} lap(s) for track {track}, car {car}, {setup} setup this season; "
                + $"{usable.Count} usable{onTires}. Compounds: "
                + string.Join(", ", laps.GroupBy(l => l.TireCompound).Select(g => $"{g.Key?.ToString(CultureInfo.InvariantCulture) ?? "?"} x{g.Count()}")));

            if (usable.Count == 0)
            {
                string combo = $"{session.Describe()} with {(fixedSetup ? "a fixed" : "an open")} setup";
                throw new Garage61Exception(others.Count == 0
                    ? $"Nobody else in {team.Name} has a lap this season for {combo}{(now == TireType.Wet ? onTires : "")}."
                    : $"{team.Name} has laps this season for {combo}, but none{onTires} is clean with telemetry you can see.");
            }

            string problem = "";
            foreach (var lap in usable.Take(MaxDownloads))
            {
                try
                {
                    var loaded = await LoadAsync(client, lap, folder, cancel).ConfigureAwait(false);
                    loaded.Lap.Tires = session.TiresOf(lap.TireCompound);
                    double want = session.TrackLengthMeters, got = loaded.Lap.TrackLengthMeters;
                    if (want > 0 && Math.Abs(got - want) / want > 0.03)
                        throw new InvalidDataException($"The lap's track is {got / 1000:0.00} km long, the session's {want / 1000:0.00} km.");
                    return new Result(lap, loaded, drivers);
                }
                catch (Exception ex) when (ex is Garage61Exception || ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (client.Account == null) throw; // the login ended; the other laps would fail the same way
                    problem = ex.Message;
                    Log.Info($"Garage 61 lap {lap.Id} ({LapData.FormatLapTime(lap.LapTime)}) skipped: {ex.Message}");
                }
            }
            throw new Garage61Exception($"Found {team.Name} laps, but couldn't use any of the fastest. {problem}");
        }
        public static string SetupName(bool fixedSetup) => fixedSetup ? "fixed" : "open";

        /// <summary>The lap from an earlier download, or freshly downloaded.</summary>
        private static async Task<Garage61Csv.Result> LoadAsync(Garage61Client client, G61Lap lap, string folder, CancellationToken cancel)
        {
            string path = Path.Combine(folder, FileName(lap));
            if (File.Exists(path))
            {
                try
                {
                    return Garage61Csv.Load(path);
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is IOException)
                {
                    Log.Info($"Downloading {Path.GetFileName(path)} again: {ex.Message}");
                }
            }

            byte[] csv = await client.DownloadLapCsvAsync(lap.Id, cancel).ConfigureAwait(false);
            Directory.CreateDirectory(folder);
            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, csv, cancel).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return Garage61Csv.Load(path);
        }

        /// <summary>Named like Garage 61's own exports, which is where the loader gets the driver and lap time from.</summary>
        internal static string FileName(G61Lap lap)
        {
            return $"Garage 61 - {Safe(lap.DriverName)} - {Safe(lap.Car?.Name)} - {Safe(lap.Track?.FullName)} - {FileTime(lap.LapTime)} - {Safe(lap.Id)}.csv";
        }

        /// <summary>A lap time for a file name, e.g. 01.23.456.</summary>
        internal static string FileTime(double seconds)
        {
            long ms = (long)Math.Round(seconds * 1000);
            return string.Format(CultureInfo.InvariantCulture, "{0:00}.{1:00}.{2:000}", ms / 60000, ms / 1000 % 60, ms % 1000);
        }

        /// <summary>One part of the file name: nothing Windows forbids, not too long, and no " - ", which separates the parts.</summary>
        internal static string Safe(string? s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "")
                sb.Append(char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c);
            string text = sb.ToString().Replace(" - ", "-").Trim(' ', '-');
            if (text.Length > 50) text = text.Substring(0, 50).TrimEnd();
            return text.Length > 0 ? text : "unknown";
        }
    }
}
