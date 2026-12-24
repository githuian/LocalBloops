using System;
using System.Collections.Generic;

namespace Telementor.Laps
{
    /// <summary>Finds where on the lap the driver gets back on the throttle.</summary>
    public static class ThrottlePoints
    {
        private const float Off = 0.05f;      // at or below this the pedal counts as released
        private const float On = 0.2f;        // it has to get at least this far to count as throttle
        private const double MinOff = 0.2;    // s released before it
        private const double MinOn = 0.4;     // s; anything shorter is a tap or a downshift blip

        /// <summary>
        /// LapDistPct (0..1, ascending) of every point where the throttle goes from released to on and stays on
        /// for a moment. Easing off without releasing the pedal doesn't count. The lap is treated as a loop, so
        /// a corner at start/finish works like any other.
        /// </summary>
        /// <param name="throttle">The lap's throttle, normally without downshift blips (see <see cref="BlipFilter"/>).</param>
        public static double[] Find(LapData lap, float[] throttle)
        {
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

                int first = bin;
                double on = 0;
                float most = 0;
                for (; k < n && throttle[bin = (start + k) % n] > Off; k++)
                {
                    on += Seconds(bin);
                    most = Math.Max(most, throttle[bin]);
                }
                if (on < MinOn || most < On) continue; // a tap: still waiting for the real thing

                if (off >= MinOff) points.Add(Crossing(throttle, first));
                off = 0;
            }
            points.Sort();
            return points.ToArray();
        }

        /// <summary>Where between the bin before and this one the throttle passes <see cref="Off"/>.</summary>
        private static double Crossing(float[] throttle, int bin)
        {
            int n = throttle.Length;
            float before = throttle[(bin + n - 1) % n], after = throttle[bin];
            double pct = (bin - 1 + (Off - before) / (double)(after - before)) / n;
            return pct < 0 ? pct + 1 : pct;
        }
    }
}
