using System;
using System.Diagnostics;
using System.Threading;

namespace Telementor.Telemetry
{
    /// <summary>
    /// A fake iRacing session for testing without the sim: a car lapping a made-up 3.6 km track
    /// at 60 Hz. It raises the same events as <see cref="LiveTelemetry"/>, on its own thread.
    /// Each lap varies a little (corner speeds, braking), and every fifth lap has a short
    /// off-track moment, so deltas, personal bests and invalid laps all show up.
    /// </summary>
    public sealed class DemoTelemetry : IDisposable
    {
        public const string TrackId = "demo";
        public const string CarPath = "telementor_demo";

        private const double TrackLength = 3600;  // m
        private const double TopSpeed = 80;       // m/s
        private const double MaxBrake = 15;       // m/s^2
        private const double Hz = 60;

        /// <summary>Start/finish is in the middle of the main straight.</summary>
        private static readonly Corner[] Corners =
        {
            new Corner(0.12, 24, 120, +1),   // hairpin at the end of the main straight
            new Corner(0.27, 42, 160, -1),
            new Corner(0.36, 50, 100, +1),
            new Corner(0.52, 30, 140, +1),
            new Corner(0.64, 58, 220, -1),   // long fast sweeper
            new Corner(0.78, 36, 110, -1),
            new Corner(0.86, 46, 130, +1),
        };

        private readonly struct Corner
        {
            public Corner(double pct, double speed, double length, int dir)
            {
                Pct = pct;
                Speed = speed;
                Length = length;
                Dir = dir;
            }

            public double Pct { get; }
            public double Speed { get; }   // m/s at the apex
            public double Length { get; }  // m
            public int Dir { get; }        // +1 right, -1 left
        }

        private readonly Random _rng = new Random();
        private ManualResetEvent? _stopEvent;
        private Thread? _thread;
        private volatile bool _stop;

        public event Action<TelemetryFrame>? FrameReceived;
        public event Action<SessionInfo>? SessionInfoChanged;
        public event Action<bool>? ConnectionChanged;

        public bool IsRunning => _thread != null;

        public void Start()
        {
            if (_thread != null) return;
            _stop = false;
            _stopEvent = new ManualResetEvent(false);
            _thread = new Thread(Run) { IsBackground = true, Name = "demo telemetry" };
            _thread.Start();
        }

        /// <summary>Stops the fake session; raises ConnectionChanged(false) before returning.</summary>
        public void Stop()
        {
            if (_thread == null) return;
            _stop = true;
            _stopEvent!.Set();
            _thread.Join(2000);
            _thread = null;
            _stopEvent.Dispose();
            _stopEvent = null;
        }

        public void Dispose() => Stop();

        public static SessionInfo CreateSession() => SessionInfo.Parse(SessionYaml);

        private const string SessionYaml =
            "---\n" +
            "WeekendInfo:\n" +
            " TrackName: telementor demo\n" +
            " TrackID: " + TrackId + "\n" +
            " TrackLength: 3.60 km\n" +
            " TrackDisplayName: Telementor Demo Ring\n" +
            "DriverInfo:\n" +
            " DriverCarIdx: 0\n" +
            " DriverTires:\n" +
            " - TireIndex: 0\n" +
            "   TireCompoundType: \"Hard\"\n" +
            " Drivers:\n" +
            " - CarIdx: 0\n" +
            "   UserName: Demo Driver\n" +
            "   CarID: demo\n" +
            "   CarPath: " + CarPath + "\n" +
            "   CarScreenName: Demo Car (fake session)\n" +
            "...\n";

        private void Run()
        {
            try
            {
                ConnectionChanged?.Invoke(true);
                SessionInfoChanged?.Invoke(CreateSession());

                var clock = Stopwatch.StartNew();
                double[] profile = BuildProfile(new Mood());
                double s = 0.80 * TrackLength;  // start late in the lap so the first timed lap begins soon
                int lap = 0;
                int tick = 0;
                double lastT = 0;
                bool offThisLap = false;
                double offAt = 0;

                while (!_stop)
                {
                    tick++;
                    double wait = tick / Hz - clock.Elapsed.TotalSeconds;
                    if (wait > 0 && _stopEvent!.WaitOne(TimeSpan.FromSeconds(wait))) break;
                    if (_stop) break;

                    double t = clock.Elapsed.TotalSeconds;
                    double dt = Math.Min(t - lastT, 0.1);
                    lastT = t;

                    double v = Sample(profile, s);
                    s += v * dt;
                    if (s >= TrackLength)
                    {
                        s -= TrackLength;
                        lap++;
                        // A new driver mood each lap, corner by corner, so the live traces never sit on the reference.
                        profile = BuildProfile(Mood.Random(_rng));
                        v = Sample(profile, s); // or the change of speed reads as one tick of full braking
                        offThisLap = lap % 5 == 0;
                        offAt = Corners[_rng.Next(Corners.Length)].Pct * TrackLength;
                    }

                    // Throttle/brake from how the speed profile changes just ahead.
                    double ahead = Sample(profile, s + Math.Max(1, v * 0.05));
                    double accel = (ahead * ahead - v * v) / (2 * Math.Max(1, v * 0.05));
                    float throttle, brake;
                    if (accel < -1)
                    {
                        throttle = 0;
                        brake = (float)Math.Min(1, -accel / MaxBrake);
                    }
                    else
                    {
                        brake = 0;
                        throttle = (float)Math.Clamp(accel / Drive(v) * 0.9 + 0.35, 0.25, 1);
                        if (v > TopSpeed - 0.5) throttle = 1;
                    }

                    bool off = offThisLap && s > offAt && s < offAt + 40;

                    var f = new TelemetryFrame
                    {
                        SessionTime = t,
                        Lap = lap,
                        LapDist = (float)s,
                        LapDistPct = (float)(s / TrackLength),
                        Speed = (float)v,
                        Throttle = throttle,
                        Brake = brake,
                        Gear = GearFor(v),
                        Steer = (float)SteerAt(s),
                        OnPitRoad = false,
                        TrackSurface = off ? TrackSurface.OffTrack : TrackSurface.OnTrack,
                        IsOnTrack = true,
                        TireCompound = 0,
                    };
                    Place(ref f, s, lap);
                    FrameReceived?.Invoke(f);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Demo telemetry stopped", ex);
            }
            finally
            {
                ConnectionChanged?.Invoke(false);
            }
        }

        // ---- where the car is, for the reference line ----

        private const double Lat0 = 42, Lon0 = -2;
        private static readonly (double X, double Y)[] Centre = BuildCentre(); // every metre

        /// <summary>A made-up closed track of the right length. Its bends aren't the corners of the speed profile.</summary>
        private static (double, double)[] BuildCentre()
        {
            const int Fine = 72000;
            static (double X, double Y) Shape(double a)
            {
                double r = 1 + 0.25 * Math.Cos(2 * a) + 0.18 * Math.Cos(3 * a + 0.5);
                return (r * Math.Cos(a), r * Math.Sin(a));
            }

            var along = new double[Fine + 1];
            for (int i = 1; i <= Fine; i++)
            {
                var p = Shape(2 * Math.PI * (i - 1) / Fine);
                var q = Shape(2 * Math.PI * i / Fine);
                along[i] = along[i - 1] + Math.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y));
            }

            double scale = TrackLength / along[Fine];
            var centre = new (double, double)[(int)TrackLength];
            for (int m = 0, i = 0; m < centre.Length; m++)
            {
                while (along[i + 1] * scale < m) i++;
                var p = Shape(2 * Math.PI * i / Fine);
                centre[m] = (p.X * scale, p.Y * scale);
            }
            return centre;
        }

        /// <summary>Metres the car drives to the right of the middle of the track; different on every lap.</summary>
        internal static double RightOfCentre(double s, int lap)
        {
            double driven = lap * TrackLength + s;
            return 2.2 * Math.Sin(2 * Math.PI * driven / 1130) + 1.3 * Math.Sin(2 * Math.PI * driven / 470 + 1);
        }

        private static (double X, double Y) PositionAt(double s, int lap)
        {
            static (double X, double Y) Middle(double at)
            {
                int n = Centre.Length;
                at = ((at % n) + n) % n;
                int i = (int)at % n;
                double f = at - (int)at;
                var (p, q) = (Centre[i], Centre[(i + 1) % n]);
                return (p.X + (q.X - p.X) * f, p.Y + (q.Y - p.Y) * f);
            }

            var here = Middle(s);
            var (a, b) = (Middle(s - 5), Middle(s + 5));
            double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy), right = RightOfCentre(s, lap);
            return (here.X + dy / length * right, here.Y - dx / length * right);
        }

        /// <summary>Fills in the position, velocity and heading for a car at s metres into the lap.</summary>
        internal static void Place(ref TelemetryFrame f, double s, int lap)
        {
            var here = PositionAt(s, lap);
            var (a, b) = (PositionAt(s - 2, lap), PositionAt(s + 2, lap));
            double dx = (b.X - a.X) / 4 * f.Speed, dy = (b.Y - a.Y) / 4 * f.Speed; // per metre of track, times the speed
            f.VelocityX = (float)Math.Sqrt(dx * dx + dy * dy);
            f.VelocityY = 0;
            f.Yaw = (float)Math.IEEERemainder(Math.Atan2(dy, dx) - 1.2, 2 * Math.PI); // iRacing's map is turned from north too

            var (perLat, perLon) = Laps.FlatMap.MetresPerDegree(Lat0);
            f.Lat = Lat0 + here.Y / perLat;
            f.Lon = Lon0 + here.X / perLon;
        }

        /// <summary>Usable acceleration at speed v, falling off towards top speed.</summary>
        private static double Drive(double v) => Math.Max(0.3, 9.0 * (1 - v / (TopSpeed + 4)));

        /// <summary>How the driver takes each corner on one lap; 1 everywhere is the neutral lap.</summary>
        private sealed class Mood
        {
            public readonly double[] CornerSpeed = Ones();  // apex speed factor
            public readonly double[] Braking = Ones();      // braking force; lower brakes earlier and longer
            public readonly double[] Exit = Ones();         // drive out of the corner; lower is a lazier throttle
            public readonly double[] Shift = new double[Corners.Length]; // metres the apex moves (+ later, - earlier)

            private static double[] Ones()
            {
                var a = new double[Corners.Length];
                Array.Fill(a, 1.0);
                return a;
            }

            /// <summary>
            /// Every corner gets its own mistakes, big enough that the live traces visibly
            /// wander off the reference: apexes (and with them the braking and throttle points)
            /// move by up to 30 m, braking is softer or harder, apex speeds change by several
            /// km/h, and the throttle comes in earlier or later.
            /// </summary>
            public static Mood Random(Random rng)
            {
                var m = new Mood();
                for (int k = 0; k < Corners.Length; k++)
                {
                    m.CornerSpeed[k] = 0.88 + 0.16 * rng.NextDouble();
                    m.Braking[k] = 0.6 + 0.5 * rng.NextDouble();
                    m.Exit[k] = 0.55 + 0.5 * rng.NextDouble();
                    m.Shift[k] = (rng.NextDouble() - 0.5) * 60;
                }
                return m;
            }
        }

        /// <summary>
        /// Fastest speed at each metre: corner limits, then braking (backward pass) and
        /// acceleration (forward pass). The track is a loop, so each pass runs twice around.
        /// </summary>
        private static double[] BuildProfile(Mood mood)
        {
            int n = (int)TrackLength;
            var v = new double[n];
            var next = new int[n];   // corner the car is heading for
            var last = new int[n];   // corner the car most recently passed the apex of
            var since = new double[n];
            for (int i = 0; i < n; i++)
            {
                double limit = TopSpeed;
                double bestAhead = double.MaxValue, bestBehind = double.MaxValue;
                for (int k = 0; k < Corners.Length; k++)
                {
                    var c = Corners[k];
                    double signed = Wrap(i - (c.Pct * TrackLength + mood.Shift[k]));
                    double d = Math.Abs(signed);
                    if (d < c.Length / 2) limit = Math.Min(limit, c.Speed * mood.CornerSpeed[k] * (1 + 0.15 * d / (c.Length / 2)));
                    double ahead = signed <= 0 ? -signed : TrackLength - signed;
                    double behind = signed >= 0 ? signed : TrackLength + signed;
                    if (ahead < bestAhead) { bestAhead = ahead; next[i] = k; }
                    if (behind < bestBehind) { bestBehind = behind; last[i] = k; }
                }
                since[i] = bestBehind;
                v[i] = limit;
            }

            for (int k = 2 * n - 1; k >= 0; k--)
            {
                int i = k % n, j = (i + 1) % n;
                double brake = MaxBrake * mood.Braking[next[i]];
                v[i] = Math.Min(v[i], Math.Sqrt(v[j] * v[j] + 2 * brake));
            }
            for (int k = 0; k < 2 * n; k++)
            {
                int i = k % n, j = (i + n - 1) % n;
                double drive = Drive(v[j]) * (since[i] < 150 ? mood.Exit[last[i]] : 1.0);
                v[i] = Math.Min(v[i], Math.Sqrt(v[j] * v[j] + 2 * drive));
            }
            return v;
        }

        private static double Sample(double[] profile, double s)
        {
            int n = profile.Length;
            s = ((s % n) + n) % n;
            int i = (int)s;
            double f = s - i;
            return profile[i] + (profile[(i + 1) % n] - profile[i]) * f;
        }

        /// <summary>Signed distance folded into [-L/2, L/2).</summary>
        private static double Wrap(double d)
        {
            d %= TrackLength;
            if (d >= TrackLength / 2) d -= TrackLength;
            if (d < -TrackLength / 2) d += TrackLength;
            return d;
        }

        private static double SteerAt(double s)
        {
            double steer = 0;
            foreach (var c in Corners)
            {
                double d = Wrap(s - c.Pct * TrackLength);
                double half = c.Length / 2 + 30;
                if (Math.Abs(d) < half) steer += c.Dir * 0.9 * Math.Cos(d / half * Math.PI / 2) * (30 / c.Speed);
            }
            return steer;
        }

        private static int GearFor(double v)
        {
            double[] up = { 20, 30, 40, 50, 60, 70 };
            int g = 1;
            foreach (var u in up) if (v > u) g++;
            return g;
        }
    }
}
