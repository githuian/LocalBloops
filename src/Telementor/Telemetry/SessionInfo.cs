using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Telementor.Laps;

namespace Telementor.Telemetry
{
    /// <summary>The few session-YAML fields we need, pulled out with regexes instead of a YAML parser.</summary>
    public sealed class SessionInfo
    {
        public string TrackId { get; private set; } = "";
        /// <summary>iRacing's internal name for the track and layout, e.g. "okayama full".</summary>
        public string TrackName { get; private set; } = "";
        public string TrackDisplayName { get; private set; } = "";
        /// <summary>Layout name, e.g. "Grand Prix Pits"; empty for single-layout tracks.</summary>
        public string TrackConfigName { get; private set; } = "";

        /// <summary>Track name with the layout in brackets when there is one.</summary>
        public string TrackFullName =>
            TrackConfigName.Length > 0 ? $"{TrackDisplayName} ({TrackConfigName})" : TrackDisplayName;
        public double TrackLengthMeters { get; private set; }
        public int DriverCarIdx { get; private set; } = -1;
        public string CarPath { get; private set; } = "";
        public string CarScreenName { get; private set; } = "";
        public string CarId { get; private set; } = "";
        /// <summary>Whether the session has a fixed setup; null when iRacing doesn't say.</summary>
        public bool? FixedSetup { get; private set; }
        /// <summary>What kind of session it is, in iRacing's words, e.g. "Test, Offline Testing".</summary>
        public string Kind { get; private set; } = "";

        /// <summary>Whether iRacing shows a ghost car in this kind of session: testing, time trials and time attack.</summary>
        public bool ShowsGhost => new[] { "test", "time trial", "time attack" }
            .Any(k => Kind.Contains(k, StringComparison.OrdinalIgnoreCase));

        /// <summary>The car's tire compounds by index, e.g. 0 "Hard", 1 "Wet". Empty when iRacing doesn't say.</summary>
        private readonly Dictionary<int, string> _compounds = new Dictionary<int, string>();

        /// <summary>Whether a compound (PlayerTireCompound, or Garage 61's number for a lap) is a dry or a wet tire.</summary>
        public TireType TiresOf(int? compound) =>
            compound is int c && _compounds.TryGetValue(c, out var type)
                ? type.Contains("wet", StringComparison.OrdinalIgnoreCase) ? TireType.Wet : TireType.Dry
                : TireType.Unknown;

        public bool HasCombo => TrackId.Length > 0 && CarPath.Length > 0;

        /// <summary>TrackID_CarPath, made safe for use as a file name.</summary>
        public string ComboKey => HasCombo ? Sanitize(TrackId + "_" + CarPath) : "";

        public string Describe() =>
            HasCombo ? $"{TrackFullName} · {CarScreenName}" : "Unknown track/car";

        public static SessionInfo Parse(string yaml)
        {
            var info = new SessionInfo
            {
                TrackId = Value(yaml, "TrackID"),
                TrackName = Value(yaml, "TrackName"),
                TrackDisplayName = Value(yaml, "TrackDisplayName"),
                TrackConfigName = Value(yaml, "TrackConfigName"),
                FixedSetup = Value(yaml, "IsFixedSetup") switch { "1" => true, "0" => false, _ => null },
            };

            info.Kind = string.Join(", ", Regex.Matches(yaml, @"^[\s-]*(?:EventType|SessionType):[ \t]*(.*?)\s*$", RegexOptions.Multiline)
                .Select(m => Unquote(m.Groups[1].Value)).Where(k => k.Length > 0).Distinct());

            var len = Regex.Match(yaml, @"^\s*TrackLength:\s*([\d.]+)\s*(km|mi)", RegexOptions.Multiline);
            if (len.Success && double.TryParse(len.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var l))
            {
                info.TrackLengthMeters = len.Groups[2].Value == "mi" ? l * 1609.344 : l * 1000.0;
            }

            foreach (Match m in Regex.Matches(yaml, @"^\s*-\s*TireIndex:\s*(\d+)\s*\n\s*TireCompoundType:[ \t]*(.*?)\s*$", RegexOptions.Multiline))
                info._compounds[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = Unquote(m.Groups[2].Value);

            if (int.TryParse(Value(yaml, "DriverCarIdx"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
            {
                info.DriverCarIdx = idx;
                string block = DriverBlock(yaml, idx);
                info.CarPath = Value(block, "CarPath");
                info.CarScreenName = Value(block, "CarScreenName");
                info.CarId = Value(block, "CarID");
            }
            return info;
        }

        private static string Value(string text, string key)
        {
            var m = Regex.Match(text, @"^\s*" + Regex.Escape(key) + @":[ \t]*(.*?)\s*$", RegexOptions.Multiline);
            return m.Success ? Unquote(m.Groups[1].Value) : "";
        }

        private static string Unquote(string s) =>
            s.Length >= 2 && (s[0] == '"' || s[0] == '\'') && s[^1] == s[0] ? s.Substring(1, s.Length - 2) : s;

        /// <summary>Text of the "- CarIdx: n" entry under DriverInfo.Drivers, up to the next entry.</summary>
        private static string DriverBlock(string yaml, int carIdx)
        {
            int drivers = yaml.IndexOf("Drivers:", StringComparison.Ordinal);
            if (drivers < 0) return "";
            var start = new Regex(@"^\s*-\s*CarIdx:\s*" + carIdx + @"\s*$", RegexOptions.Multiline).Match(yaml, drivers);
            if (!start.Success) return "";
            int from = start.Index + start.Length;
            var next = new Regex(@"^\s*-\s*CarIdx:", RegexOptions.Multiline).Match(yaml, from);
            int to = next.Success ? next.Index : yaml.Length;
            return yaml.Substring(from, to - from);
        }

        private static string Sanitize(string s)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                sb.Append(char.IsWhiteSpace(c) || Array.IndexOf(invalid, c) >= 0 ? '-' : c);
            }
            return sb.ToString();
        }
    }
}
