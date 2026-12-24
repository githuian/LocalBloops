using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Telementor.Laps;
using Telementor.Telemetry;
using Xunit;

namespace Telementor.Tests
{
    public sealed class ReferenceLineTests
    {
        private const double TrackLength = 3600; // the demo track's

        /// <summary>The demo track at a steady 50 m/s, 60 times a second, from s metres into a lap.</summary>
        private static IEnumerable<(TelemetryFrame Frame, double S, int Lap)> Drive(int lap, double s, double seconds)
        {
            for (int i = 0; i < seconds * 60; i++)
            {
                double at = s + i * 50 / 60.0;
                int now = lap + (int)(at / TrackLength);
                double here = at % TrackLength;
                var f = new TelemetryFrame
                {
                    SessionTime = 100 + i / 60.0,
                    Lap = now,
                    LapDistPct = (float)(here / TrackLength),
                    LapDist = (float)here,
                    Speed = 50,
                    IsOnTrack = true,
                    TrackSurface = TrackSurface.OnTrack,
                };
                DemoTelemetry.Place(ref f, here, now);
                yield return (f, here, now);
            }
        }

        private static LapData RecordLap(int lap)
        {
            LapData? found = null;
            var recorder = new LapRecorder(trackLive: false);
            recorder.LapCompleted += l => found ??= l;
            foreach (var d in Drive(lap - 1, TrackLength - 200, 80)) recorder.Add(d.Frame);
            Assert.NotNull(found);
            return found!;
        }

        [Fact]
        public void Finds_the_distance_to_the_reference_without_live_gps()
        {
            var line = RacingLine.From(RecordLap(1));
            Assert.NotNull(line);

            var tracker = new LineTracker();
            var errors = new List<double>();
            double settledAt = 0, widest = 0;
            foreach (var d in Drive(7, 900, 150))
            {
                var f = d.Frame;
                f.Lat = f.Lon = null; // as in the sim
                tracker.Add(f, line);
                if (tracker.Current is not { Settled: true } position) continue;
                if (settledAt == 0) settledAt = f.SessionTime - 100;
                double expected = DemoTelemetry.RightOfCentre(d.S, d.Lap) - DemoTelemetry.RightOfCentre(d.S, 1);
                widest = Math.Max(widest, Math.Abs(expected));
                errors.Add(Math.Abs(position.Right - expected));
            }

            Assert.InRange(settledAt, 1, 60);
            Assert.True(widest > 2, $"The two laps are too alike to test with: {widest:0.0} m");
            errors.Sort();
            Assert.InRange(errors[errors.Count * 95 / 100], 0, 0.4);
            Assert.InRange(errors[^1], 0, 1);
        }

        /// <summary>Counterclockwise around a circle, so the outside is on the right.</summary>
        [Theory]
        [InlineData(303, 3)]
        [InlineData(298, -2)]
        public void Outside_a_left_hand_circle_is_to_the_right(double radius, double expected)
        {
            var lap = new LapData { LapTime = 60, X = new float[LapData.Bins], Y = new float[LapData.Bins] };
            for (int i = 0; i < LapData.Bins; i++)
            {
                double a = 2 * Math.PI * i / LapData.Bins;
                lap.X[i] = (float)(300 * Math.Cos(a));
                lap.Y[i] = (float)(300 * Math.Sin(a));
            }

            var tracker = new LineTracker();
            var line = RacingLine.From(lap);
            for (int i = 0; i < 120 * 60; i++)
            {
                double a = 40.0 / radius * i / 60;
                tracker.Add(new TelemetryFrame
                {
                    SessionTime = i / 60.0,
                    LapDistPct = (float)(a / (2 * Math.PI) % 1),
                    IsOnTrack = true,
                    TrackSurface = TrackSurface.OnTrack,
                    VelocityX = 40,
                    VelocityY = 0,
                    Yaw = (float)Math.IEEERemainder(a + 0.7, 2 * Math.PI),
                }, line);
            }
            Assert.True(tracker.Current?.Settled);
            Assert.InRange(tracker.Current!.Right, expected - 0.2, expected + 0.2);
            Assert.InRange(tracker.Current.Heading, -0.02, 0.02);
        }

        [Fact]
        public void Starts_again_after_a_tow_and_with_another_reference()
        {
            var line = RacingLine.From(RecordLap(1));
            var frames = Drive(7, 900, 100).Select(d => d.Frame).ToArray();
            var tracker = new LineTracker();
            foreach (var f in frames) tracker.Add(f, line);
            Assert.True(tracker.Current?.Settled);

            var towed = frames[^1];
            towed.SessionTime += 1 / 60.0;
            towed.LapDistPct = (towed.LapDistPct + 0.3f) % 1;
            tracker.Add(towed, line);
            Assert.False(tracker.Current?.Settled ?? false);

            foreach (var f in frames) tracker.Add(f, line);
            Assert.True(tracker.Current?.Settled);
            tracker.Add(frames[^1], RacingLine.From(RecordLap(2)));
            Assert.False(tracker.Current?.Settled ?? false);
            tracker.Add(frames[^1], null);
            Assert.Null(tracker.Current);
        }

        [Fact]
        public void Has_no_line_for_a_lap_without_positions()
        {
            LapData? lap = null;
            var recorder = new LapRecorder(trackLive: false);
            recorder.LapCompleted += l => lap ??= l;
            foreach (var d in Drive(0, TrackLength - 200, 80))
            {
                var f = d.Frame;
                f.Lat = f.Lon = null;
                recorder.Add(f);
            }
            Assert.NotNull(lap);
            Assert.Null(lap!.X);
            Assert.Null(RacingLine.From(lap));
        }

        [Fact]
        public void Reads_the_line_from_a_garage61_file()
        {
            var csv = new StringBuilder("Speed,LapDistPct,Lat,Lon,Brake,Throttle,Gear,SteeringWheelAngle\n");
            foreach (var d in Drive(1, 0.1, 71.99))
                csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"50,{d.Frame.LapDistPct},{d.Frame.Lat},{d.Frame.Lon},0,1,4,0"));
            string folder = Directory.CreateTempSubdirectory("telementor-line").FullName;
            try
            {
                string path = Path.Combine(folder, "Garage 61 - Some Driver - Some Car - Some Track - 01.12.000 - ABC.csv");
                File.WriteAllText(path, csv.ToString());
                var fromFile = RacingLine.From(Garage61Csv.Load(path).Lap);
                var recorded = RacingLine.From(RecordLap(1));
                Assert.NotNull(fromFile);

                // Each map starts at its own origin, so compare the way from one point to another.
                var (a, b) = (fromFile!.At(0.2), fromFile.At(0.6));
                var (c, e) = (recorded!.At(0.2), recorded.At(0.6));
                Assert.InRange((b.X - a.X) - (e.X - c.X), -0.2, 0.2);
                Assert.InRange((b.Y - a.Y) - (e.Y - c.Y), -0.2, 0.2);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
