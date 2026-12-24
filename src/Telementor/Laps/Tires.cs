namespace Telementor.Laps
{
    public enum TireType
    {
        Unknown,
        Dry,
        Wet,
    }

    /// <summary>Laps are only compared with laps on the same kind of tires, dry or wet.</summary>
    public static class Tires
    {
        /// <summary>
        /// Whether a lap can be compared on the tires fitted now. One whose tires are unknown can: it was saved before
        /// Telementor kept them, or is a CSV that couldn't be looked up.
        /// </summary>
        public static bool Match(TireType lap, TireType now) =>
            lap == now || lap == TireType.Unknown || now == TireType.Unknown;

        /// <summary>
        /// Whether a lap makes a better reference now than another (null for none): the faster one that matches. With
        /// unknown tires it was nearly always a dry lap, so on wet tires such a lap is the last resort.
        /// </summary>
        public static bool IsBetter(TireType lap, double lapTime, TireType other, double otherTime, TireType now)
        {
            if (!Match(lap, now)) return false;
            if (!Match(other, now)) return true;
            bool known = lap == TireType.Wet, otherKnown = other == TireType.Wet;
            if (now == TireType.Wet && known != otherKnown) return known;
            return lapTime < otherTime;
        }

        public static bool IsBetter(LapData lap, LapData? other, TireType now) =>
            other == null ? Match(lap.Tires, now) : IsBetter(lap.Tires, lap.LapTime, other.Tires, other.LapTime, now);

        public static string Describe(TireType tires) => tires switch
        {
            TireType.Wet => "Wet tires",
            TireType.Dry => "Dry tires",
            _ => "tires unknown",
        };
    }
}
