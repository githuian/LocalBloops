using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Telementor.Telemetry;

namespace Telementor.Garage61
{
    /// <summary>
    /// Saves a Garage 61 lap's ghost file where iRacing's "Load Comparison Data" looks: Documents\iRacing\lapfiles, in
    /// the folder of the track and layout. iRacing has no way for an app to load it, so the user picks the file there.
    /// </summary>
    public static class GhostLaps
    {
        public static string DefaultFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iRacing", "lapfiles");

        /// <summary>Returns the saved file, and whether it wasn't there yet.</summary>
        public static async Task<(string Path, bool IsNew)> SaveAsync(Garage61Client client, G61Lap lap, SessionInfo session, string lapFiles,
            CancellationToken cancel)
        {
            if (session.TrackName.Length == 0) throw new Garage61Exception("iRacing hasn't said which folder this track's ghosts go in.");
            string? iRacing = Path.GetDirectoryName(lapFiles);
            if (!Directory.Exists(iRacing)) throw new Garage61Exception($"There's no iRacing folder at {iRacing}.");

            string folder = FolderFor(lapFiles, session.TrackName);
            string path = Path.Combine(folder, FileName(lap, session));
            if (File.Exists(path)) return (path, false);

            byte[] ghost = await client.DownloadGhostAsync(lap.Id, cancel).ConfigureAwait(false);
            if (ghost.Length == 0) throw new Garage61Exception("Garage 61 sent an empty ghost file.");
            Directory.CreateDirectory(folder);
            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, ghost, cancel).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return (path, true);
        }

        /// <summary>iRacing's own folder for the track if it's there, even if it's spelled a little differently.</summary>
        internal static string FolderFor(string lapFiles, string trackName)
        {
            string name = TeamLaps.Safe(trackName).Trim('.', ' ');
            if (name.Length == 0) name = "unknown";
            string exact = Path.Combine(lapFiles, name);
            if (Directory.Exists(exact) || !Directory.Exists(lapFiles)) return exact;
            static string Key(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToLowerInvariant();
            return Directory.EnumerateDirectories(lapFiles).FirstOrDefault(d => Key(Path.GetFileName(d)) == Key(name)) ?? exact;
        }

        /// <summary>Starts with "Telementor" to stand out, and ends in the car like iRacing's own ({customer}_{car}.blap).</summary>
        internal static string FileName(G61Lap lap, SessionInfo session) =>
            $"Telementor {TeamLaps.FileTime(lap.LapTime)} {TeamLaps.Safe(lap.DriverName)}_{TeamLaps.Safe(session.CarPath)}.blap";
    }
}
