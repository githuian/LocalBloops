using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Telementor.Laps
{
    public static class AppPaths
    {
        private static readonly string LocalAppData =
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        /// <summary>The data folder from before the app was renamed (0.7.0 and older).</summary>
        private static readonly string OldRoot = Path.Combine(LocalAppData, "LocalBloops");

        public static string Root { get; } = FindRoot();

        /// <summary>
        /// Moves the old data folder to the new name the first time. If that fails, say because a file in it is
        /// open, the old folder is used as it is and the next start tries again, so nothing is ever left behind.
        /// </summary>
        private static string FindRoot()
        {
            string root = Path.Combine(LocalAppData, "Telementor");
            if (Directory.Exists(root) || !Directory.Exists(OldRoot)) return root;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.Move(OldRoot, root);
                    return root;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt < 10)
                    {
                        Thread.Sleep(200);
                        continue;
                    }
                    Debug.WriteLine("Data folder: " + ex.Message);
                    return OldRoot;
                }
            }
        }

        /// <summary>A saved path that pointed into the old data folder, as it is now that the folder has moved.</summary>
        public static string? AfterMove(string? path)
        {
            if (path == null || Root == OldRoot) return path;
            return path.StartsWith(OldRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? Root + path.Substring(OldRoot.Length)
                : path;
        }

        public static string LapsDir { get; } = Path.Combine(Root, "laps");
        public static string SettingsFile { get; } = Path.Combine(Root, "settings.json");

        public static string TelemetryDir { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iRacing", "telemetry");
    }

    /// <summary>Personal-best laps on disk: one JSON file per track/car combo, and another for its laps on wet tires.</summary>
    public static class LapStore
    {
        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = false,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        /// <summary>Where personal bests are saved: the laps folder from Settings (set by AppController).</summary>
        public static string Folder { get; set; } = AppPaths.LapsDir;

        /// <summary>Personal bests that couldn't be saved yet. Also the lock for everything that writes laps.</summary>
        private static readonly List<LapData> Unsaved = new List<LapData>();

        /// <summary>
        /// A lap on wet tires would never beat a dry one, so those have a file of their own. The other file holds dry
        /// laps, and laps saved before Telementor kept the tires.
        /// </summary>
        public static string FileName(string comboKey, bool wet) => comboKey + (wet ? "_wet" : "") + ".json";

        public static string FileFor(string comboKey, bool wet) => Path.Combine(Folder, FileName(comboKey, wet));

        private static bool IsWet(LapData lap) => lap.Tires == TireType.Wet;

        /// <summary>A saved lap file anywhere, or null if it's missing, can't be read or isn't a valid lap.</summary>
        public static LapData? LoadFile(string path)
        {
            try
            {
                return File.Exists(path) ? Read(path) : null;
            }
            catch (Exception ex)
            {
                Log.Info($"Can't read the saved lap {path}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Null when the file isn't a valid lap. Throws when it can't be read, e.g. because it's locked.</summary>
        private static LapData? Read(string path)
        {
            string json = File.ReadAllText(path);
            LapData? lap = null;
            try { lap = JsonSerializer.Deserialize<LapData>(json, Json); }
            catch (JsonException) { } // empty or damaged
            if (lap != null && lap.IsWellFormed) return lap;
            Log.Info($"Not a valid lap: {path}");
            return null;
        }

        public static LapData? Load(string comboKey, bool wet)
        {
            if (string.IsNullOrEmpty(comboKey)) return null;
            return LoadFile(FileFor(comboKey, wet));
        }

        /// <summary>
        /// Saves the lap as its track/car's personal best (on wet or dry tires) and returns it. If the file already holds one that's
        /// as fast (it may not have been readable when the session started), that one stays and is returned.
        /// Throws when the lap can't be saved; it's then kept for <see cref="SaveUnsaved"/>.
        /// </summary>
        public static LapData SaveBest(LapData lap)
        {
            lock (Unsaved)
            {
                try
                {
                    return WriteUnlessSlower(lap);
                }
                catch
                {
                    Unsaved.Add(lap);
                    throw;
                }
            }
        }

        /// <summary>Tries again to save the personal bests that couldn't be saved before.</summary>
        public static void SaveUnsaved()
        {
            lock (Unsaved)
            {
                foreach (var lap in Unsaved.ToArray())
                {
                    try
                    {
                        WriteUnlessSlower(lap);
                        Unsaved.Remove(lap);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Still can't save the personal best for {lap.ComboKey}", ex);
                    }
                }
            }
        }

        /// <summary>Retries only briefly: this runs on the telemetry thread, and a gap in the data spoils the next lap.</summary>
        private static LapData WriteUnlessSlower(LapData lap)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    string path = FileFor(lap.ComboKey, IsWet(lap));
                    bool exists = File.Exists(path);
                    var stored = exists ? Read(path) : null;
                    if (stored != null && stored.LapTime <= lap.LapTime) return stored;

                    Directory.CreateDirectory(Folder);
                    string tmp = path + ".tmp";
                    using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(f, lap, Json);
                        f.Flush(flushToDisk: true);
                    }

                    if (exists && stored == null)
                    {
                        string aside = $"{path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
                        File.Move(path, aside);
                        Log.Info($"Kept the unreadable lap file as {aside}");
                    }
                    File.Move(tmp, path, overwrite: stored != null); // only ever over the slower lap just read
                    return lap;
                }
                catch (Exception ex) when (clock.ElapsedMilliseconds < 200 && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(50); // a virus scanner or backup tool has it open for a moment
                }
            }
        }
    }
}
