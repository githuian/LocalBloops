using System;
using System.Text.RegularExpressions;
using Telementor.Telemetry;

namespace Telementor.Laps
{
    /// <summary>Builds YouTube searches for track guides. They are only handed to the browser; nothing here goes online.</summary>
    public static class TrackGuides
    {
        /// <summary>A search for the session's track, layout and car, or null when they aren't known.</summary>
        public static string? SearchUrl(SessionInfo? session)
        {
            if (session == null) return null;
            string track = Clean(session.TrackDisplayName), layout = Clean(session.TrackConfigName), car = Clean(session.CarScreenName);
            if (track.Length == 0 || car.Length == 0) return null;
            // Videos don't mention that it's the whole track, and searching for it brings up worse ones.
            if (layout.Equals("Full Course", StringComparison.OrdinalIgnoreCase)) layout = "";
            string words = Clean($"iRacing {track} {layout} {car} track guide");
            return "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(words);
        }

        /// <summary>Without tags such as "[Legacy]", and with single spaces.</summary>
        private static string Clean(string name) => Regex.Replace(Regex.Replace(name, @"\[[^\]]*\]", " "), @"\s+", " ").Trim();
    }
}
