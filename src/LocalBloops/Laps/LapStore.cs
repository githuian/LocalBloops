using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalBloops.Laps
{
    public static class AppPaths
    {
        public static string Root { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalBloops");

        public static string LapsDir { get; } = Path.Combine(Root, "laps");
        public static string SettingsFile { get; } = Path.Combine(Root, "settings.json");

        public static string TelemetryDir { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iRacing", "telemetry");
    }

    /// <summary>Personal-best laps on disk, one JSON file per track/car combo.</summary>
    public static class LapStore
    {
        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = false,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        /// <summary>Where personal bests are saved: the laps folder from Settings (set by AppController).</summary>
        public static string Folder { get; set; } = AppPaths.LapsDir;

        public static string FileFor(string comboKey) => Path.Combine(Folder, comboKey + ".json");

        /// <summary>A saved lap file anywhere, or null if it's missing or not a valid lap.</summary>
        public static LapData? LoadFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var lap = JsonSerializer.Deserialize<LapData>(File.ReadAllText(path), Json);
                return lap != null && lap.IsWellFormed ? lap : null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LapStore: failed to load {path}: {ex.Message}");
                return null;
            }
        }

        public static LapData? Load(string comboKey)
        {
            if (string.IsNullOrEmpty(comboKey)) return null;
            return LoadFile(FileFor(comboKey));
        }

        public static void Save(LapData lap)
        {
            if (string.IsNullOrEmpty(lap.ComboKey)) return;
            Directory.CreateDirectory(Folder);
            string path = FileFor(lap.ComboKey);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(lap, Json));
            File.Move(tmp, path, overwrite: true);
        }
    }
}
