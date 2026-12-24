using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Telementor.Laps;
using Telementor.Telemetry;
using Xunit;

namespace Telementor.Tests
{
    public sealed class TireTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "telementor-test-" + Guid.NewGuid().ToString("N"));

        public TireTests() => Directory.CreateDirectory(_folder);
        public void Dispose() => Directory.Delete(_folder, recursive: true);

        [Fact]
        public void Reads_the_kind_of_tires_from_the_session()
        {
            // With iRacing's own line endings and spacing.
            var s = SessionInfo.Parse("DriverInfo:\n DriverTires:\n - TireIndex: 0\n   TireCompoundType: \"Hard\"\n - TireIndex: 1\n   TireCompoundType: \"Wet\"\n Drivers:\n");
            Assert.Equal(TireType.Dry, s.TiresOf(0));
            Assert.Equal(TireType.Wet, s.TiresOf(1));
            Assert.Equal(TireType.Unknown, s.TiresOf(2));
            Assert.Equal(TireType.Unknown, s.TiresOf(null));
        }

        [Theory]
        [InlineData(TireType.Dry, 60, TireType.Dry, 61, TireType.Dry, true)]
        [InlineData(TireType.Wet, 60, TireType.Dry, 61, TireType.Dry, false)]
        [InlineData(TireType.Wet, 70, TireType.Dry, 60, TireType.Wet, true)]
        [InlineData(TireType.Wet, 70, TireType.Unknown, 60, TireType.Wet, true)]
        [InlineData(TireType.Unknown, 60, TireType.Wet, 70, TireType.Wet, false)]
        [InlineData(TireType.Unknown, 60, TireType.Dry, 61, TireType.Dry, true)]
        [InlineData(TireType.Wet, 60, TireType.Dry, 61, TireType.Unknown, true)]
        public void Prefers_the_fastest_lap_on_the_same_tires(TireType lap, double time, TireType other, double otherTime, TireType now, bool better) =>
            Assert.Equal(better, Tires.IsBetter(lap, time, other, otherTime, now));

        [Fact]
        public void Reads_the_tires_from_ibt_files_and_picks_the_lap_that_matches()
        {
            string path = Path.Combine(_folder, "sub", "test.ibt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteIbt(path, (60, 0), (50, 0), (70, 1));

            string index = Path.Combine(_folder, "index.json");
            LapLibrary.Result Find(TireType now) => new LapLibrary(index).FindBest(_folder, "55_testcar", true, now, CancellationToken.None);
            for (int pass = 0; pass < 2; pass++) // the second time from the index
            {
                Assert.Equal(50, Find(TireType.Unknown).Best!.LapTime, 1);
                Assert.Equal(50, Find(TireType.Dry).Best!.LapTime, 1);
                var wet = Find(TireType.Wet).Best!;
                Assert.Equal(70, wet.LapTime, 1);
                Assert.Equal(TireType.Wet, wet.Tires);
            }

            WriteIbt(path, (60, 0));
            var none = Find(TireType.Wet);
            Assert.Null(none.Best);
            Assert.True(none.OnlyOtherTires);
        }

        [Fact]
        public void Reads_an_index_and_laps_from_before_the_tires_were_kept()
        {
            string path = Path.Combine(_folder, "test.ibt");
            WriteIbt(path, (60, 0));
            var fi = new FileInfo(path);
            string index = Path.Combine(_folder, "index.json");
            File.WriteAllText(index, "{" + System.Text.Json.JsonSerializer.Serialize(path) + ":{\"Size\":" + fi.Length + ",\"ModifiedTicks\":"
                + fi.LastWriteTimeUtc.Ticks + ",\"ComboKey\":\"55_testcar\",\"BestLap\":12,\"OffTrackInvalidates\":true}}");
            Assert.Equal(60, new LapLibrary(index).FindBest(_folder, "55_testcar", true, TireType.Dry, CancellationToken.None).Best!.LapTime, 1);

            string old = System.Text.Json.JsonSerializer.Serialize(new LapData { LapTime = 55 }, LapStore.Json).Replace("\"Tires\":0,", "");
            Assert.DoesNotContain("Tires", old);
            File.WriteAllText(Path.Combine(_folder, "55_testcar.json"), old);
            Assert.Equal(55, new LapLibrary(index).FindBest(_folder, "55_testcar", true, TireType.Dry, CancellationToken.None).Best!.LapTime, 1);
        }

        /// <summary>A small .ibt with whole laps at 20 Hz, each on its own tire compound.</summary>
        private static void WriteIbt(string path, params (double Seconds, int Compound)[] laps)
        {
            var vars = new (string Name, int Type)[] { ("SessionTime", 5), ("LapDistPct", 4), ("Speed", 4), ("Lap", 2), ("PlayerTireCompound", 2) };
            var offsets = new[] { 0, 8, 12, 16, 20 };
            const int bufLen = 24;
            byte[] yaml = Encoding.Latin1.GetBytes("WeekendInfo:\n TrackID: 55\n TrackLength: 3.00 km\nDriverInfo:\n DriverCarIdx: 0\n DriverTires:\n - TireIndex: 0\n   TireCompoundType: \"Hard\"\n - TireIndex: 1\n   TireCompoundType: \"Wet\"\n Drivers:\n - CarIdx: 0\n   CarPath: testcar\n\0");
            int varsAt = 144, yamlAt = varsAt + vars.Length * 144, dataAt = yamlAt + yaml.Length;

            var rows = new List<(double T, float Pct, int Lap, int Tire)>();
            double start = 0;
            for (int l = 0; l < laps.Length; l++)
            {
                for (double t = 0.025; t < laps[l].Seconds; t += 0.05)
                    rows.Add((start + t, (float)(t / laps[l].Seconds), l + 1, laps[l].Compound));
                start += laps[l].Seconds;
            }
            // A little of a lap before and after, so the first and last whole laps have both line crossings.
            rows.Insert(0, (-0.025, 0.9995f, 0, laps[0].Compound));
            rows.Add((start + 0.025, 0.0005f, laps.Length + 1, laps[^1].Compound));

            var file = new byte[dataAt + rows.Count * bufLen];
            void I(int at, int v) => BitConverter.GetBytes(v).CopyTo(file, at);
            I(0, 2); I(4, 1); I(8, 20); I(16, yaml.Length); I(20, yamlAt); I(24, vars.Length); I(28, varsAt); I(32, 1); I(36, bufLen); I(52, dataAt);
            I(112 + 28, rows.Count);
            for (int v = 0; v < vars.Length; v++)
            {
                I(varsAt + v * 144, vars[v].Type);
                I(varsAt + v * 144 + 4, offsets[v]);
                I(varsAt + v * 144 + 8, 1);
                Encoding.Latin1.GetBytes(vars[v].Name).CopyTo(file, varsAt + v * 144 + 16);
            }
            yaml.CopyTo(file, yamlAt);
            for (int r = 0; r < rows.Count; r++)
            {
                int at = dataAt + r * bufLen;
                BitConverter.GetBytes(rows[r].T).CopyTo(file, at);
                BitConverter.GetBytes(rows[r].Pct).CopyTo(file, at + 8);
                BitConverter.GetBytes(50f).CopyTo(file, at + 12);
                I(at + 16, rows[r].Lap);
                I(at + 20, rows[r].Tire);
            }
            File.WriteAllBytes(path, file);
        }
    }
}
