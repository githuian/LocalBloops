using System;
using System.Linq;
using Telementor.Laps;
using Telementor.Overlay;
using Xunit;

namespace Telementor.Tests
{
    public sealed class PedalSignTests
    {
        /// <summary>A 100 s lap at constant speed (0.05 s per bin), full throttle except in the given stretches.</summary>
        private static LapData Lap(params (double From, double To, float Throttle)[] stretches)
        {
            var lap = new LapData { LapTime = 100 };
            for (int i = 0; i < LapData.Bins; i++)
            {
                double pct = (double)i / LapData.Bins;
                lap.Time[i] = (float)(pct * lap.LapTime);
                lap.Throttle[i] = 1;
                foreach (var s in stretches)
                    if (pct >= s.From && pct < s.To) lap.Throttle[i] = s.Throttle;
            }
            return lap;
        }

        private static double[] Points(LapData lap, double level) => PedalPoints.Find(lap, lap.Throttle, level);

        private static void AssertPoints(LapData lap, params double[] expected) => AssertPointsAt(0.5, lap, expected);

        private static void AssertPointsAt(double level, LapData lap, params double[] expected)
        {
            var found = Points(lap, level);
            Assert.Equal(expected.Length, found.Length);
            for (int i = 0; i < expected.Length; i++) Assert.InRange(found[i], expected[i] - 0.001, expected[i] + 0.001);
        }

        [Fact]
        public void Finds_each_corner_exit() =>
            AssertPoints(Lap((0.10, 0.15, 0), (0.60, 0.64, 0)), 0.15, 0.64);

        [Fact]
        public void Ignores_a_tap_before_the_real_throttle() =>
            AssertPoints(Lap((0.10, 0.12, 0), (0.12, 0.122, 0.8f), (0.122, 0.15, 0)), 0.15);

        [Fact]
        public void Ignores_easing_off_and_a_very_short_lift() =>
            AssertPoints(Lap((0.30, 0.35, 0.4f), (0.50, 0.501, 0)));

        /// <summary>Released, then 30 % for a second, then 70 % for a second, then full throttle.</summary>
        [Theory]
        [InlineData(0.1, 0.15)]
        [InlineData(0.5, 0.16)]
        [InlineData(0.9, 0.17)]
        [InlineData(0, 0.15)]    // out of range: 10 %
        [InlineData(2, 0.17)]    // out of range: 95 %
        public void Waits_for_the_chosen_level(double level, double expected) =>
            AssertPointsAt(level, Lap((0.10, 0.15, 0), (0.15, 0.16, 0.3f), (0.16, 0.17, 0.7f)), expected);

        [Fact]
        public void Ignores_part_throttle_below_the_level()
        {
            var lap = Lap((0.10, 0.15, 0), (0.15, 0.20, 0.3f), (0.20, 0.25, 0));
            AssertPointsAt(0.5, lap, 0.25);
            AssertPointsAt(0.25, lap, 0.15, 0.25);
        }

        [Fact]
        public void Finds_a_corner_that_spans_start_finish() =>
            AssertPoints(Lap((0.98, 1.0, 0), (0.0, 0.02, 0)), 0.02);

        [Theory]
        [InlineData(0f)]
        [InlineData(1f)]
        public void Finds_nothing_without_a_change(float throttle) =>
            AssertPoints(Lap((0, 1, throttle)));

        /// <summary>The brake is the other way round: on for short stretches. A light corner counts at 10 %, a dab doesn't.</summary>
        [Fact]
        public void Finds_where_braking_starts()
        {
            var lap = Lap();
            for (int i = 200; i < 300; i++) lap.Brake[i] = 0.8f;   // 0.10 to 0.15
            for (int i = 1000; i < 1004; i++) lap.Brake[i] = 0.5f; // a dab of 0.2 s
            for (int i = 1200; i < 1240; i++) lap.Brake[i] = 0.3f; // 0.60 to 0.62
            var all = PedalPoints.Find(lap, lap.Brake, 0.1);
            Assert.Equal(2, all.Length);
            Assert.InRange(all[0], 0.099, 0.101);
            Assert.InRange(all[1], 0.599, 0.601);
            Assert.Single(PedalPoints.Find(lap, lap.Brake, 0.5));
        }

        /// <summary>Drives from one point on the lap to another at 60 updates/s, and returns when the sign was on.</summary>
        private static (double Pct, double Strength)[] Drive(PedalCue cue, double[] points, double from, double to, double start = 1000)
        {
            const double step = 0.01 / 60; // a 100 s lap
            int n = (int)Math.Round((to - from) / step);
            return Enumerable.Range(0, n + 1)
                .Select(i => (Pct: from + i * step, Now: start + i / 60.0))
                .Select(x => (x.Pct, cue.Update(points, x.Pct % 1, x.Now)))
                .Where(x => x.Item2 > 0)
                .ToArray();
        }

        private const double Total = PedalCue.FadeIn + PedalCue.Hold + PedalCue.FadeOut;

        [Theory]
        [InlineData(0.15)]
        [InlineData(0.9999)]
        [InlineData(0.00005)]
        public void Lights_up_at_the_point_then_fades(double point)
        {
            double at = point < 0.1 ? point + 1 : point;
            var lit = Drive(new PedalCue(), new[] { point }, at - 0.02, at + 0.02);
            Assert.InRange(lit[0].Pct, at, at + 0.0004);
            Assert.InRange(lit[0].Strength, 0.01, 0.5); // fades in
            Assert.Contains(lit, x => x.Strength == 1);
            double seconds = (lit[^1].Pct - lit[0].Pct) * 100;
            Assert.InRange(seconds, Total - 0.05, Total + 0.05); // then nothing at all, though the drive goes on
            Assert.InRange(lit[^1].Strength, 0, 0.1);
        }

        [Fact]
        public void Stays_off_when_the_car_is_moved_past_the_point()
        {
            var cue = new PedalCue();
            var points = new[] { 0.15 };
            Assert.Equal(0, cue.Update(points, 0.10, 1));
            Assert.Equal(0, cue.Update(points, 0.40, 1.02)); // tow
            Assert.Equal(0, cue.Update(points, 0.14, 1.04)); // reset, backwards
        }

        [Fact]
        public void Goes_off_when_the_reference_changes()
        {
            var cue = new PedalCue();
            Assert.NotEmpty(Drive(cue, new[] { 0.15 }, 0.149, 0.151));
            Assert.Equal(0, cue.Update(new[] { 0.7 }, 0.1511, 1000.2));
        }
    }
}
