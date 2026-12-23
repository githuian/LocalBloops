using System;

namespace LocalBloops.Laps
{
    /// <summary>
    /// Takes the throttle blips at downshifts out of a lap's throttle, for drawing. The car's own blips say
    /// nothing about when to press the pedal, and a Garage 61 export only has the throttle with them in it.
    /// </summary>
    public static class BlipFilter
    {
        private const float Off = 0.03f;         // throttle below this counts as released
        private const float Braking = 0.02f;
        private const double MaxSeconds = 0.35;  // anything longer is the driver's

        /// <summary>
        /// A copy of the lap's throttle without short spikes that start and end with the pedal released, touch
        /// a downshift and come while braking. The lap itself isn't changed.
        /// </summary>
        public static float[] WithoutBlips(LapData lap)
        {
            var throttle = (float[])lap.Throttle.Clone();
            int n = throttle.Length;
            int gear = 0, gearBin = 0; // the last bin that was in a gear; it's neutral (0) during a shift
            for (int i = 0; i < n; i++)
            {
                int g = (int)Math.Round(lap.Gear[i]);
                if (g <= 0) continue;
                if (g < gear) RemoveBlips(lap, throttle, Math.Max(0, gearBin - 1), Math.Min(n - 1, i + 1));
                gear = g;
                gearBin = i;
            }
            return throttle;
        }

        /// <summary>Clears the spikes that touch bins from..to, if they are blips.</summary>
        private static void RemoveBlips(LapData lap, float[] throttle, int from, int to)
        {
            // More than one can touch them on a long track: the end of the straight, then the blip.
            for (int bin = from; bin <= to; bin++)
            {
                if (throttle[bin] <= Off) continue;
                int first = bin, last = bin;
                while (first > 0 && throttle[first - 1] > Off) first--;
                while (last < throttle.Length - 1 && throttle[last + 1] > Off) last++;
                bin = last;
                if (lap.Time[last] - lap.Time[first] > MaxSeconds) continue;

                bool braking = false;
                for (int i = first; i <= last; i++) braking |= lap.Brake[i] > Braking;
                if (braking) Array.Clear(throttle, first, last - first + 1);
            }
        }
    }
}
