using System;

namespace LocalBloops.Telemetry
{
    /// <summary>
    /// Follows the offset between two clocks that run at the same rate, averaging out the jitter of
    /// individual readings. A big difference (pause, new session) is taken over at once.
    /// </summary>
    public sealed class ClockOffset
    {
        private const double Weight = 0.05;
        private const double Jump = 0.1; // s

        private bool _set;

        public double Value { get; private set; }

        public double Update(double sample)
        {
            if (!_set || Math.Abs(sample - Value) > Jump) Value = sample;
            else Value += (sample - Value) * Weight;
            _set = true;
            return Value;
        }

        public void Reset() => _set = false;
    }

    /// <summary>
    /// Telemetry arrives 60 times a second, but screens may refresh more often and never quite in step.
    /// This keeps the last few frames and gives the car's state at any moment in between, by showing
    /// things slightly late (<see cref="Delay"/>) so there is normally a newer frame to glide towards.
    /// Not thread-safe: the owner locks.
    /// </summary>
    public sealed class FrameSmoother
    {
        /// <summary>One 60 Hz tick plus a little for frames that arrive late.</summary>
        public const double Delay = 0.022;

        private const int Capacity = 8;
        private const double MaxGap = 0.25;  // s between frames; don't glide over anything longer
        private const double MaxMove = 0.03; // pct between frames; further is a reset or tow

        private readonly TelemetryFrame[] _frames = new TelemetryFrame[Capacity]; // oldest first
        private readonly ClockOffset _offset = new ClockOffset();                 // wall clock - SessionTime
        private int _count;

        public bool HasFrame => _count > 0;

        public void Clear()
        {
            _count = 0;
            _offset.Reset();
        }

        /// <param name="now">Wall clock in seconds when the frame arrived.</param>
        public void Add(in TelemetryFrame f, double now)
        {
            if (_count > 0)
            {
                double dt = f.SessionTime - _frames[_count - 1].SessionTime;
                if (dt == 0)
                {
                    _frames[_count - 1] = f;
                    return;
                }
                if (dt < 0 || dt > MaxGap) Clear();
            }
            if (_count == Capacity)
            {
                Array.Copy(_frames, 1, _frames, 0, Capacity - 1);
                _count--;
            }
            _frames[_count++] = f;
            _offset.Update(now - f.SessionTime);
        }

        /// <summary>The car's state to show at wall clock <paramref name="now"/>. Needs <see cref="HasFrame"/>.</summary>
        public TelemetryFrame At(double now)
        {
            double t = now - _offset.Value - Delay;
            int i = _count - 1;
            if (t >= _frames[i].SessionTime) return _frames[i]; // newest frame is late: hold it
            while (i > 0 && _frames[i - 1].SessionTime > t) i--;
            if (i == 0) return _frames[0];
            return Between(_frames[i - 1], _frames[i], t);
        }

        private static TelemetryFrame Between(in TelemetryFrame a, in TelemetryFrame b, double t)
        {
            double move = b.LapDistPct - a.LapDistPct;
            bool crossedLine = move < -0.5;
            if (crossedLine) move += 1;
            if (Math.Abs(move) > MaxMove) return a;

            double k = (t - a.SessionTime) / (b.SessionTime - a.SessionTime);
            double pct = a.LapDistPct + move * k;
            bool past = pct >= 1;

            // Gear, lap number and flags stay as they were until the next frame's moment.
            var f = a;
            f.SessionTime = t;
            f.LapDistPct = (float)(past ? pct - 1 : pct);
            // LapDist restarts at the line, so glide it only when both frames are on the same lap.
            if (!crossedLine) f.LapDist = Lerp(a.LapDist, b.LapDist, k);
            else if (past) f.LapDist = b.LapDist;
            f.Speed = Lerp(a.Speed, b.Speed, k);
            f.Throttle = Lerp(a.Throttle, b.Throttle, k);
            f.Brake = Lerp(a.Brake, b.Brake, k);
            f.Steer = Lerp(a.Steer, b.Steer, k);
            return f;
        }

        private static float Lerp(float a, float b, double k) => (float)(a + (b - a) * k);
    }
}
