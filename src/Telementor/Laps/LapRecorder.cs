using System;
using System.Collections.Generic;
using Telementor.Telemetry;

namespace Telementor.Laps
{
    /// <summary>
    /// Every sample of the lap in progress, in order of increasing Pct. The telemetry thread appends while
    /// the UI thread reads: rows below a <see cref="Snapshot"/>'s Count never change.
    /// </summary>
    public sealed class LiveTrace
    {
        private sealed class Columns
        {
            public Columns(int capacity)
            {
                Pct = new double[capacity];
                Speed = new float[capacity];
                Throttle = new float[capacity];
                Brake = new float[capacity];
            }

            public readonly double[] Pct;
            public readonly float[] Speed, Throttle, Brake;
        }

        public readonly struct Snapshot
        {
            internal Snapshot(int count, double[] pct, float[] speed, float[] throttle, float[] brake)
            {
                Count = count;
                Pct = pct;
                Speed = speed;
                Throttle = throttle;
                Brake = brake;
            }

            public int Count { get; }
            public double[] Pct { get; }
            public float[] Speed { get; }
            public float[] Throttle { get; }
            public float[] Brake { get; }
        }

        private volatile Columns _data = new Columns(4096);
        private volatile int _count;

        internal void Add(double pct, float speed, float throttle, float brake)
        {
            var d = _data;
            int n = _count;
            if (n == d.Pct.Length)
            {
                var bigger = new Columns(n * 2);
                Array.Copy(d.Pct, bigger.Pct, n);
                Array.Copy(d.Speed, bigger.Speed, n);
                Array.Copy(d.Throttle, bigger.Throttle, n);
                Array.Copy(d.Brake, bigger.Brake, n);
                _data = d = bigger;
            }
            d.Pct[n] = pct;
            d.Speed[n] = speed;
            d.Throttle[n] = throttle;
            d.Brake[n] = brake;
            _count = n + 1; // last, so a reader never sees a half-written row
        }

        public Snapshot Read()
        {
            int count = _count; // before _data: the arrays read next hold at least this many rows
            var d = _data;
            return new Snapshot(count, d.Pct, d.Speed, d.Throttle, d.Brake);
        }
    }

    /// <summary>
    /// The lap in progress, as seen by the overlay.
    /// </summary>
    public sealed class LiveLap
    {
        private volatile LiveLap? _previous;

        public LiveLap(double startTime, bool timed, LiveLap? previous)
        {
            StartTime = startTime;
            Timed = timed;
            _previous = previous;
        }

        /// <summary>SessionTime at which this lap started (interpolated line crossing when Timed).</summary>
        public double StartTime { get; }

        /// <summary>True when the lap started at the start/finish line, so elapsed time is meaningful.</summary>
        public bool Timed { get; }

        public volatile bool Valid = true;
        public LiveTrace Trace { get; } = new LiveTrace();

        /// <summary>The lap before this one, for the part of the trace behind the line.</summary>
        public LiveLap? Previous => _previous;

        /// <summary>Lets go of the lap before, so finished laps don't pile up in memory.</summary>
        internal void ForgetPrevious() => _previous = null;
    }

    /// <summary>
    /// Turns a stream of frames (live or from an .ibt) into completed laps.
    /// Not thread-safe: feed it from one thread.
    /// </summary>
    public sealed class LapRecorder
    {
        private const double MaxTimeGap = 1.0;      // s
        private const double BackwardJump = 0.002;  // pct; anything further back is a reset/tow
        private const double ForwardJump = 0.03;    // pct per tick; anything further is a teleport
        private const double MinLapTime = 5.0;      // s

        internal struct Sample
        {
            public double Pct, T;
            public float Speed, Throttle, Brake, Gear, Steer;
            public double Lat, Lon; // NaN when unknown

            public static Sample Lerp(in Sample a, in Sample b, double f) => new Sample
            {
                Pct = a.Pct + (b.Pct - a.Pct) * f,
                T = a.T + (b.T - a.T) * f,
                Speed = (float)(a.Speed + (b.Speed - a.Speed) * f),
                Throttle = (float)(a.Throttle + (b.Throttle - a.Throttle) * f),
                Brake = (float)(a.Brake + (b.Brake - a.Brake) * f),
                Gear = f < 0.5 ? a.Gear : b.Gear,
                Steer = (float)(a.Steer + (b.Steer - a.Steer) * f),
                Lat = a.Lat + (b.Lat - a.Lat) * f,
                Lon = a.Lon + (b.Lon - a.Lon) * f,
            };
        }

        private readonly List<Sample> _samples = new List<Sample>(8192);
        private readonly bool _trackLive;
        private TelemetryFrame _prev;
        private bool _havePrev;
        private bool _inLap;
        private bool _startedAtLine;
        private bool _valid;
        private double _lapStart;
        private int _lapNumber;
        private volatile LiveLap? _live;

        /// <param name="trackLive">Maintain <see cref="Current"/> for the overlay (off for .ibt scans).</param>
        public LapRecorder(bool trackLive)
        {
            _trackLive = trackLive;
        }

        /// <summary>When true, PlayerTrackSurface == OffTrack invalidates the lap.</summary>
        public bool OffTrackInvalidates { get; set; } = true;

        /// <summary>Raised for every lap that started at the line and ended at the line (valid or not).</summary>
        public event Action<LapData>? LapCompleted;

        public LiveLap? Current => _live;

        public void Reset()
        {
            _havePrev = false;
            _inLap = false;
            _samples.Clear();
            _live = null;
        }

        public void Add(in TelemetryFrame f)
        {
            if (!f.IsOnTrack || f.TrackSurface == TrackSurface.NotInWorld || f.LapDistPct < 0 || f.LapDistPct > 1.0001f)
            {
                Reset();
                return;
            }

            var cur = ToSample(f);
            if (!_havePrev)
            {
                StartLap(f.SessionTime, atLine: false, valid: false);
                cur.T = 0;
                AddSample(cur);
                Remember(f);
                return;
            }

            double dt = f.SessionTime - _prev.SessionTime;
            if (dt == 0) return; // duplicate tick
            if (dt < 0)
            {
                // Time went backwards (new session, replay rewind): start over mid-lap.
                StartLap(f.SessionTime, atLine: false, valid: false);
                cur.T = 0;
                AddSample(cur);
                Remember(f);
                return;
            }

            bool gap = dt > MaxTimeGap;
            if (gap) _valid = false;

            double dp = f.LapDistPct - _prev.LapDistPct;
            if (dp < -0.5)
            {
                // Crossed start/finish: interpolate the crossing time between the two ticks.
                var prevSample = ToSample(_prev);
                double before = 1.0 - _prev.LapDistPct;
                double after = f.LapDistPct;
                double frac = before / Math.Max(1e-9, before + after);
                double tCross = _prev.SessionTime + frac * dt;

                var unwrappedCur = cur;
                unwrappedCur.Pct += 1.0;
                var atLine = Sample.Lerp(prevSample, unwrappedCur, frac);

                if (_inLap)
                {
                    var end = atLine;
                    end.Pct = 1.0;
                    end.T = tCross - _lapStart;
                    AddSample(end);
                    FinishLap(tCross);
                }

                StartLap(tCross, atLine: true, valid: !gap);
                var start = atLine;
                start.Pct = 0.0;
                start.T = 0.0;
                AddSample(start);
                cur.T = f.SessionTime - _lapStart;
                AddSample(cur);
            }
            else if (dp > 0.5 || dp < -BackwardJump || dp > ForwardJump)
            {
                // Reversed over the line, reset, or tow: restart mid-lap (never a timed lap).
                StartLap(f.SessionTime, atLine: false, valid: false);
                cur.T = 0;
                AddSample(cur);
            }
            else
            {
                AddSample(cur);
            }

            if (f.OnPitRoad) Invalidate();
            if (OffTrackInvalidates && f.TrackSurface == TrackSurface.OffTrack) Invalidate();
            if (f.LapDistPct > 0.1f && f.LapDistPct < 0.9f) _lapNumber = f.Lap;

            Remember(f);
        }

        private void Remember(in TelemetryFrame f)
        {
            _prev = f;
            _havePrev = true;
        }

        private Sample ToSample(in TelemetryFrame f) => new Sample
        {
            Pct = f.LapDistPct,
            T = _inLap ? f.SessionTime - _lapStart : 0,
            Speed = f.Speed,
            Throttle = f.Throttle,
            Brake = f.Brake,
            Gear = f.Gear,
            Steer = f.Steer,
            Lat = f.Lat ?? double.NaN,
            Lon = f.Lon ?? double.NaN,
        };

        private void Invalidate()
        {
            _valid = false;
            var live = _live;
            if (live != null) live.Valid = false;
        }

        private void StartLap(double startTime, bool atLine, bool valid)
        {
            _samples.Clear();
            _inLap = true;
            _startedAtLine = atLine;
            _valid = atLine && valid;
            _lapStart = startTime;
            if (_trackLive)
            {
                var previous = atLine ? _live : null;
                previous?.ForgetPrevious();
                _live = new LiveLap(startTime, atLine, previous) { Valid = _valid };
            }
        }

        private void AddSample(Sample s)
        {
            if (!_inLap) return;
            if (_samples.Count > 0)
            {
                var last = _samples[_samples.Count - 1];
                if (s.Pct <= last.Pct) return; // keep the lap monotonic; ignore tiny backward jitter
                s.T = Math.Max(s.T, last.T);
            }
            _live?.Trace.Add(s.Pct, s.Speed, s.Throttle, s.Brake);
            _samples.Add(s);
        }

        private void FinishLap(double endTime)
        {
            double lapTime = endTime - _lapStart;
            if (!_startedAtLine || lapTime < MinLapTime || _samples.Count < 2) return;
            var lap = Resample(_samples, lapTime);
            lap.IsValid = _valid;
            lap.LapNumber = _lapNumber;
            lap.TireCompound = _prev.TireCompound; // tires only change in the pits, which makes the lap invalid
            LapCompleted?.Invoke(lap);
        }

        internal static LapData Resample(List<Sample> s, double lapTime)
        {
            var lap = new LapData { LapTime = lapTime, RecordedUtc = DateTime.UtcNow };
            int n = LapData.Bins;
            int j = 0;
            var x = new float[n];
            var y = new float[n];
            bool located = true;
            for (int i = 0; i < n; i++)
            {
                double p = (double)i / n;
                while (j < s.Count - 2 && s[j + 1].Pct < p) j++;
                var a = s[j];
                var b = s[j + 1];
                double span = b.Pct - a.Pct;
                double f = span > 1e-12 ? Math.Clamp((p - a.Pct) / span, 0, 1) : 0;
                var v = Sample.Lerp(a, b, f);
                lap.Time[i] = (float)v.T;
                lap.Speed[i] = v.Speed;
                lap.Throttle[i] = v.Throttle;
                lap.Brake[i] = v.Brake;
                lap.Gear[i] = v.Gear;
                lap.Steer[i] = v.Steer;

                var (east, north) = FlatMap.ToMetres(v.Lat, v.Lon, s[0].Lat, s[0].Lon);
                x[i] = (float)east;
                y[i] = (float)north;
                located &= double.IsFinite(east) && double.IsFinite(north);
            }
            if (located)
            {
                lap.X = x;
                lap.Y = y;
            }
            return lap;
        }
    }
}
