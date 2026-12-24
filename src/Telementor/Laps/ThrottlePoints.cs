using System;
using System.Collections.Generic;

namespace Telementor.Laps
{
    /// <summary>Finds where on the lap the driver gets back on the throttle.</summary>
    public static class ThrottlePoints
    {
        private const float Off = 0.05f;      // at or below this the pedal counts as released
        private const double MinOff = 0.2;    // s released before it
        private const double MinOn = 0.4;     // s; anything shorter is a tap or a downshift blip

        /// <summary>
        /// LapDistPct (0..1, ascending) of every point where the throttle, after being released, first reaches
        /// the level and the pedal stays on for a moment. Easing off without releasing the pedal doesn't count,
        /// nor does part throttle below the level. The lap is treated as a loop, so a corner at start/finish
        /// works like any other.
        /// </summary>
        /// <param name="throttle">The lap's throttle, normally without downshift blips (see <see cref="BlipFilter"/>).</param>
        /// <param name="level">How far the pedal has to go, 0..1; kept within 0.1 to 0.95.</param>
        public static double[] Find(LapData lap, float[] throttle, double level)
        {
            float reach = (float)Math.Clamp(level, 0.1, 0.95);
            int n = throttle.Length;

            // Begin where a released stretch begins, so that no stretch is cut in two.
            int start = -1;
            for (int i = 0; i < n && start < 0; i++)
                if (throttle[i] <= Off && throttle[(i + n - 1) % n] > Off) start = i;
            if (start < 0) return Array.Empty<double>(); // never released, or never on

            double Seconds(int bin) => (bin + 1 < n ? lap.Time[bin + 1] : lap.LapTime) - lap.Time[bin];

            var points = new List<double>();
            double off = 0;
            for (int k = 0; k < n;)
            {
                int bin = (start + k) % n;
                if (throttle[bin] <= Off)
                {
                    off += Seconds(bin);
                    k++;
                    continue;
                }

                int reached = -1;
                double on = 0;
                for (; k < n && throttle[bin = (start + k) % n] > Off; k++)
                {
                    on += Seconds(bin);
                    if (reached < 0 && throttle[bin] >= reach) reached = bin;
                }
                if (on < MinOn || reached < 0) continue; // a tap or too little: still waiting for the real thing

                if (off >= MinOff) points.Add(Crossing(throttle, reached, reach));
                off = 0;
            }
            points.Sort();
            return points.ToArray();
        }

        /// <summary>Where between the bin before and this one the throttle passes the level.</summary>
        private static double Crossing(float[] throttle, int bin, float level)
        {
            int n = throttle.Length;
            float before = throttle[(bin + n - 1) % n], after = throttle[bin];
            double pct = (bin - 1 + (level - before) / (double)(after - before)) / n;
            return pct < 0 ? pct + 1 : pct;
        }
    }
}
