using System;

namespace Telementor.Overlay
{
    /// <summary>
    /// Decides when a pedal's sign is on screen: it lights up as the car passes a point where the
    /// reference lap gets on that pedal, stays for a moment and fades out until nothing is left.
    /// </summary>
    public sealed class PedalCue
    {
        public const double FadeIn = 0.1;  // s
        public const double Hold = 0.5;    // s at full strength
        public const double FadeOut = 0.3; // s

        private const double MaxMove = 0.03; // of a lap between updates; further is a reset, tow or replay jump

        private double[]? _points;
        private double _pct = double.NaN;
        private double _litAt = double.NegativeInfinity;

        /// <summary>When the sign last lit up, by the clock given to <see cref="Update"/>.</summary>
        public double LitAt => _litAt;

        /// <summary>Forgets the car's position and turns the sign off: not driving, or no reference.</summary>
        public void Reset()
        {
            _pct = double.NaN;
            _litAt = double.NegativeInfinity;
        }

        /// <param name="points">The reference lap's <see cref="Laps.PedalPoints"/>; a new array starts afresh.</param>
        /// <param name="pct">The car's LapDistPct.</param>
        /// <param name="now">Wall clock in seconds.</param>
        /// <returns>How strongly to show the sign, 0 (off) to 1.</returns>
        public double Update(double[] points, double pct, double now)
        {
            if (!ReferenceEquals(points, _points))
            {
                Reset(); // another reference lap
                _points = points;
            }

            if (!double.IsNaN(_pct))
            {
                double move = pct - _pct;
                if (move < -0.5) move += 1; // over start/finish
                if (move > 0 && move <= MaxMove)
                {
                    foreach (double p in points)
                    {
                        double ahead = p - _pct;
                        if (ahead <= 0) ahead += 1;
                        if (ahead <= move) _litAt = Strength(now) > 0 ? now - FadeIn : now; // still on: no second fade-in
                    }
                }
            }
            _pct = pct;

            return Strength(now);
        }

        private double Strength(double now)
        {
            double age = now - _litAt;
            if (age < FadeIn) return Math.Max(0, age / FadeIn);
            return Math.Clamp(1 - (age - FadeIn - Hold) / FadeOut, 0, 1);
        }
    }
}
