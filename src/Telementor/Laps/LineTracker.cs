using System;
using Telementor.Telemetry;

namespace Telementor.Laps
{
    /// <summary>Where the car is, across the track, compared with the reference lap at the same LapDistPct.</summary>
    public sealed class LinePosition
    {
        public LinePosition(double right, double heading, bool settled)
        {
            Right = right;
            Heading = heading;
            Settled = settled;
        }

        /// <summary>Metres to the right of the reference; negative is to the left.</summary>
        public double Right { get; }

        /// <summary>How far the car points to the left of the reference's direction of travel, in radians.</summary>
        public double Heading { get; }

        /// <summary>False while there hasn't been enough driving to know the position well.</summary>
        public bool Settled { get; }
    }

    /// <summary>
    /// Works out how far left or right of the reference line the car is. iRacing doesn't report the live car's
    /// position, only its velocity, its heading and how far around the lap it is. Velocity and heading give the
    /// shape of the path driven. LapDistPct then says that the car is level with the reference at that point,
    /// which pins the path down along the track there; since the track turns, a few corners pin it down
    /// sideways as well. A Kalman filter for the position and the rotation between the two maps does the sums.
    /// On a real lap and simulated drivers it was within 0.25 m 95 % of the time, some 20 s after setting off.
    /// Not thread-safe, apart from <see cref="Current"/>.
    /// </summary>
    public sealed class LineTracker
    {
        private const double StartSpeed = 8;       // m/s; slower, the direction of travel says little
        private const double MaxGap = 0.25;        // s between frames
        private const double MaxMove = 0.03;       // of a lap between frames; further is a reset or tow
        private const double MinStep = 0.05;       // m; standing still teaches nothing
        private const double MaxError = 12;        // m along the track; the estimate is lost, start again
        private const double StartSpread = 4;      // m
        private const double StartTurn = 0.1;      // rad
        private const double LevelError = 3.5;     // m; large, because the errors of neighbouring frames are alike
        private const double Drift = 0.004;        // m per m driven
        private const double SettledBelow = 0.3;   // m, the filter's own idea of its sideways error
        private const double UnsettledAbove = 0.5; // m

        private volatile LinePosition? _current;
        private RacingLine? _line;
        private TelemetryFrame _last;
        private bool _started, _settled;
        private double _x, _y, _turn;                       // position on the reference's map; its rotation from iRacing's
        private readonly double[,] _p = new double[3, 3];   // covariance of the three

        /// <summary>Null when it isn't known at all: no line, not on track or only just set off.</summary>
        public LinePosition? Current => _current;

        public void Reset()
        {
            _started = _settled = false;
            _current = null;
        }

        public void Add(in TelemetryFrame f, RacingLine? line)
        {
            if (!ReferenceEquals(line, _line))
            {
                Reset(); // every lap has a map of its own
                _line = line;
            }
            if (line == null) return;
            if (!f.IsOnTrack || f.TrackSurface == TrackSurface.NotInWorld || f.LapDistPct < 0
                || f.Yaw is not float yaw || f.VelocityX is not float || f.VelocityY is not float)
            {
                Reset();
                return;
            }

            if (_started)
            {
                double dt = f.SessionTime - _last.SessionTime;
                if (dt == 0) return;
                double move = Math.Abs(f.LapDistPct - _last.LapDistPct);
                move = Math.Min(move, 1 - move); // over start/finish
                if (dt < 0 || dt > MaxGap || move > MaxMove) Reset();
                else if (!Step(f, dt, line)) Reset();
            }
            if (!_started && Speed(f) >= StartSpeed) Start(f, line);
            _last = f;
            if (!_started) return;

            var here = line.At(f.LapDistPct);
            double right = (_x - here.X) * here.DirY - (_y - here.Y) * here.DirX;
            double spread = Math.Sqrt(Math.Max(0, here.DirY * here.DirY * _p[0, 0]
                - 2 * here.DirX * here.DirY * _p[0, 1] + here.DirX * here.DirX * _p[1, 1]));
            _settled = spread < (_settled ? UnsettledAbove : SettledBelow);
            _current = new LinePosition(right, Wrap(yaw + _turn - Math.Atan2(here.DirY, here.DirX)), _settled);
        }

        private void Start(in TelemetryFrame f, RacingLine line)
        {
            var here = line.At(f.LapDistPct);
            _x = here.X;
            _y = here.Y;
            _turn = Wrap(Math.Atan2(here.DirY, here.DirX) - Course(f));
            Array.Clear(_p, 0, _p.Length);
            _p[0, 0] = _p[1, 1] = StartSpread * StartSpread;
            _p[2, 2] = StartTurn * StartTurn;
            _started = true;
        }

        /// <summary>False when the result makes no sense.</summary>
        private bool Step(in TelemetryFrame f, double dt, RacingLine line)
        {
            // Move along the average velocity of the two frames.
            double distance = (Speed(_last) + Speed(f)) / 2 * dt;
            double from = Course(_last), course = from + Wrap(Course(f) - from) / 2 + _turn;
            double dx = distance * Math.Cos(course), dy = distance * Math.Sin(course);
            _x += dx;
            _y += dy;

            // P = F P F' + Q, with F = [1 0 -dy; 0 1 dx; 0 0 1].
            double xt = _p[0, 2], yt = _p[1, 2], tt = _p[2, 2], q = Drift * distance * Drift * distance;
            _p[0, 0] += -2 * dy * xt + dy * dy * tt + q;
            _p[1, 1] += 2 * dx * yt + dx * dx * tt + q;
            _p[0, 1] = _p[1, 0] = _p[0, 1] + dx * xt - dy * yt - dx * dy * tt;
            _p[0, 2] = _p[2, 0] = xt - dy * tt;
            _p[1, 2] = _p[2, 1] = yt + dx * tt;

            if (distance < MinStep) return true; // the same reading again and again would look like certainty

            // The car is level with the reference at this LapDistPct.
            var here = line.At(f.LapDistPct);
            double hx = here.DirX, hy = here.DirY;
            double error = (here.X - _x) * hx + (here.Y - _y) * hy;
            if (!(Math.Abs(error) < MaxError)) return false;
            double a = _p[0, 0] * hx + _p[0, 1] * hy, b = _p[1, 0] * hx + _p[1, 1] * hy, c = _p[2, 0] * hx + _p[2, 1] * hy;
            double s = hx * a + hy * b + LevelError * LevelError;
            _x += a / s * error;
            _y += b / s * error;
            _turn = Wrap(_turn + c / s * error);
            _p[0, 0] -= a * a / s;
            _p[1, 1] -= b * b / s;
            _p[2, 2] -= c * c / s;
            _p[0, 1] = _p[1, 0] = _p[0, 1] - a * b / s;
            _p[0, 2] = _p[2, 0] = _p[0, 2] - a * c / s;
            _p[1, 2] = _p[2, 1] = _p[1, 2] - b * c / s;
            return true;
        }

        private static double Speed(in TelemetryFrame f)
        {
            double x = f.VelocityX ?? 0, y = f.VelocityY ?? 0;
            return Math.Sqrt(x * x + y * y);
        }

        /// <summary>The direction of travel on iRacing's own map: where the car points plus how it slides.</summary>
        private static double Course(in TelemetryFrame f) => (f.Yaw ?? 0) + Math.Atan2(f.VelocityY ?? 0, f.VelocityX ?? 0);

        private static double Wrap(double angle) => Math.IEEERemainder(angle, 2 * Math.PI);
    }
}
