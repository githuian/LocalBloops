using System;

namespace Telementor.Laps
{
    /// <summary>GPS positions as metres on a flat map around a nearby point.</summary>
    public static class FlatMap
    {
        private const double Radius = 6378137, E2 = 0.00669438; // WGS84

        /// <summary>Metres (east, north) of a point from the origin; all angles in degrees.</summary>
        public static (double East, double North) ToMetres(double lat, double lon, double originLat, double originLon)
        {
            var (perLat, perLon) = MetresPerDegree(originLat);
            return ((lon - originLon) * perLon, (lat - originLat) * perLat);
        }

        public static (double PerLat, double PerLon) MetresPerDegree(double lat)
        {
            double rad = Math.PI / 180, sin = Math.Sin(lat * rad), k = 1 - E2 * sin * sin;
            return (Radius * (1 - E2) / Math.Pow(k, 1.5) * rad, Radius / Math.Sqrt(k) * Math.Cos(lat * rad) * rad);
        }
    }

    /// <summary>The path a lap took over the track, by LapDistPct. X is east and Y is north, in metres.</summary>
    public sealed class RacingLine
    {
        private readonly float[] _x, _y;
        private readonly double[] _tx, _ty; // direction of travel at each bin

        private RacingLine(float[] x, float[] y, double[] tx, double[] ty)
        {
            _x = x;
            _y = y;
            _tx = tx;
            _ty = ty;
        }

        /// <summary>Null when the lap has no usable positions, e.g. because it was recorded live.</summary>
        public static RacingLine? From(LapData lap)
        {
            const int n = LapData.Bins;
            if (lap.X is not { Length: n } x || lap.Y is not { Length: n } y) return null;
            var tx = new double[n];
            var ty = new double[n];
            for (int i = 0; i < n; i++)
            {
                int a = (i + n - 2) % n, b = (i + 2) % n;
                double dx = (double)x[b] - x[a], dy = (double)y[b] - y[a], length = Math.Sqrt(dx * dx + dy * dy);
                if (!(length > 0.01) || double.IsInfinity(length)) return null; // also NaN
                tx[i] = dx / length;
                ty[i] = dy / length;
            }
            return new RacingLine(x, y, tx, ty);
        }

        /// <summary>Position and direction of travel (a unit vector) at a LapDistPct; any value wraps around.</summary>
        public (double X, double Y, double DirX, double DirY) At(double pct)
        {
            pct -= Math.Floor(pct);
            double at = pct * LapData.Bins;
            int i = Math.Min((int)at, LapData.Bins - 1), j = (i + 1) % LapData.Bins;
            double f = at - i;
            double dx = _tx[i] + (_tx[j] - _tx[i]) * f, dy = _ty[i] + (_ty[j] - _ty[i]) * f;
            double length = Math.Max(1e-9, Math.Sqrt(dx * dx + dy * dy));
            return (_x[i] + (_x[j] - _x[i]) * f, _y[i] + (_y[j] - _y[i]) * f, dx / length, dy / length);
        }
    }
}
