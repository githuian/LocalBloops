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
    /// Finds the fastest lap a teammate, or anyone whose laps Garage 61 lets the app show, drove this season with the
    /// session's track, layout, car and setup type (open or fixed), on the same kind of tires (dry or wet), and
    /// downloads its telemetry. There's no fallback to other seasons, setup types or tires: a lap that can't be
    /// compared fairly is worse than none.
    /// </summary>
    public static class TeamLaps
    {
        private const int MaxDownloads = 5;

        public sealed class Result
        {
            public Result(G61Lap lap, Garage61Csv.Result loaded, bool fromTeam, int usable)
            {
                Lap = lap;
                Loaded = loaded;
                FromTeam = fromTeam;
                Usable = usable;
            }

            public G61Lap Lap { get; }
            public Garage61Csv.Result Loaded { get; }
            /// <summary>Driven by someone in the chosen team.</summary>
            public bool FromTeam { get; }
            /// <summary>Teammates with a usable lap.</summary>
            public int Usable { get; }
        }

        /// <param name="team">The team to search; null for none, which only makes sense with <paramref name="everyone"/>.</param>
        /// <param name="everyone">Also search everyone else Garage 61 lets the app see.</param>
        /// <param name="now">The tires fitted now; Unknown for any.</param>
        /// <param name="folder">Where downloads are kept and reused.</param>
        public static async Task<Result> FindFastestAsync(Garage61Client client, SessionInfo session, G61Team? team, bool everyone,
            long track, long car, TireType now, string folder, CancellationToken cancel)
        {
            bool fixedSetup = session.FixedSetup ?? throw new Garage61Exception(
                "iRacing hasn't said whether this session has a fixed or open setup, so there's no fair lap to pick.");
            string setup = SetupName(fixedSetup);
            string? me = client.Account?.Id;

            bool wet = now == TireType.Wet;
            bool Other(G61Lap l) => string.IsNullOrEmpty(me) || l.Driver?.Id != me;
            bool Good(G61Lap l) => Other(l) && l.IsUsable && Tires.Match(session.TiresOf(l.TireCompound), now);

            var laps = team == null ? new List<G61Lap>()
                : await client.FindTeamLapsAsync(track, car, team.Slug, fixedSetup, wet, cancel).ConfigureAwait(false);
            var teamIds = laps.Select(l => l.Id).ToHashSet();
            int drivers = laps.Where(Good).Select(l => l.Driver?.Id).Distinct().Count();
            if (everyone)
            {
                try
                {
                    // Only laps that would beat the team's are of interest.
                    double? toBeat = wet || drivers == 0 ? null : laps.Where(Good).Min(l => l.LapTime);
                    var visible = await client.FindVisibleLapsAsync(track, car, fixedSetup, wet, toBeat, Good, cancel).ConfigureAwait(false);
                    laps = laps.Concat(visible).GroupBy(l => l.Id).Select(g => g.First()).ToList();
                    Log.Info($"Garage 61 search of all visible laps: {visible.Count} lap(s), {laps.Count - teamIds.Count} not in the team's");
                }
                catch (Garage61Exception ex) when (drivers > 0 && client.Account != null)
                {
                    Log.Info("Garage 61 search of all visible laps failed, so only the team's count: " + ex.Message);
                }
            }

            var others = laps.Where(Other).ToList();
            var usable = laps.Where(Good)
                // On wet tires, laps with unknown tires go last.
                .OrderBy(l => wet && session.TiresOf(l.TireCompound) != now).ThenBy(l => l.LapTime).ToList();
            string onTires = now == TireType.Unknown ? "" : wet ? " on wet tires" : " on dry tires";
            Log.Info($"Garage 61 ({(team != null ? $"team '{team.Slug}'" : "no team")}): {laps.Count} lap(s) for track {track}, car {car}, {setup} setup this season; "
                + $"{usable.Count} usable{onTires}. Compounds: "
                + string.Join(", ", laps.GroupBy(l => l.TireCompound).Select(g => $"{g.Key?.ToString(CultureInfo.InvariantCulture) ?? "?"} x{g.Count()}")));

            if (usable.Count == 0)
            {
                string combo = $"{session.Describe()} with {(fixedSetup ? "a fixed" : "an open")} setup";
                throw new Garage61Exception(others.Count == 0
                    ? $"Nobody else {(everyone || team == null ? "Garage 61 lets Telementor see" : "in " + team.Name)} has a lap this season for {combo}{(wet ? onTires : "")}."
                    : $"{(everyone || team == null ? "Garage 61" : team.Name)} has laps this season for {combo}, but none{onTires} is clean with telemetry you can see.");
            }

            string problem = "";
            // If none of the fastest works, the team's fastest still might.
            foreach (var lap in usable.Take(MaxDownloads).Concat(usable.Where(l => teamIds.Contains(l.Id)).Take(MaxDownloads)).Distinct())
            {
                try
                {
                    var loaded = await LoadAsync(client, lap, folder, cancel).ConfigureAwait(false);
                    loaded.Lap.Tires = session.TiresOf(lap.TireCompound);
                    double want = session.TrackLengthMeters, got = loaded.Lap.TrackLengthMeters;
                    if (want > 0 && Math.Abs(got - want) / want > 0.03)
                        throw new InvalidDataException($"The lap's track is {got / 1000:0.00} km long, the session's {want / 1000:0.00} km.");
                    return new Result(lap, loaded, teamIds.Contains(lap.Id), drivers);
                }
                catch (Exception ex) when (ex is Garage61Exception || ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (client.Account == null) throw; // the login ended; the other laps would fail the same way
                    problem = ex.Message;
                    Log.Info($"Garage 61 lap {lap.Id} ({LapData.FormatLapTime(lap.LapTime)}) skipped: {ex.Message}");
                }
            }
            throw new Garage61Exception($"Found laps, but couldn't use any of the fastest. {problem}");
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
