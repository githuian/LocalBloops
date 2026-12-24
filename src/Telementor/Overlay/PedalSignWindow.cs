using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Telementor.Laps;

namespace Telementor.Overlay
{
    /// <summary>
    /// A big THROTTLE or BRAKE sign in the middle of the sim's window (or of the primary screen without one),
    /// shown as the car passes a point where the reference lap gets on that pedal. A separate click-through
    /// window, because the overlay itself can be anywhere; empty and invisible the rest of the time.
    /// </summary>
    public sealed class PedalSignWindow : CompanionWindow
    {
        private const double MinSpeed = 5; // m/s

        public PedalSignWindow(AppController controller, OverlayWindow overlay)
            : base(controller, overlay, "Telementor throttle sign") // still its name, for those who pinned it in VR
        {
            IsHitTestVisible = false;
            Width = 460;
            Height = 140;
            Content = new Sign(controller);
        }

        protected override void Place()
        {
            if (!NativeMethods.GetWindowRect(Handle, out var own)) return;
            var sim = SimArea();
            int width = own.Right - own.Left, height = own.Bottom - own.Top;
            MoveTo((int)Math.Round((sim.Left + sim.Right - width) / 2.0), (int)Math.Round((sim.Top + sim.Bottom - height) / 2.0), width, height);
        }

        private sealed class Sign : FrameworkElement
        {
            private static readonly Typeface Face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            private static readonly Pen Edge = new Pen(Brushes.White, 5);

            private readonly AppController _controller;
            private readonly Pedal _throttle = new Pedal("THROTTLE", Color.FromArgb(0xE6, 0x12, 0xA8, 0x3C));
            private readonly Pedal _brake = new Pedal("BRAKE", Color.FromArgb(0xE6, 0xD2, 0x1F, 0x1F));
            private Pedal _shown;
            private double _strength;

            static Sign() => Edge.Freeze();

            public Sign(AppController controller)
            {
                _controller = controller;
                _shown = _throttle;
                Loaded += (_, _) => CompositionTarget.Rendering += OnRendering;
                Unloaded += (_, _) => CompositionTarget.Rendering -= OnRendering;
            }

            private void OnRendering(object? sender, EventArgs e)
            {
                if (!IsVisible)
                {
                    TurnOff();
                    Show(_shown, 0); // so an old sign isn't there when the window comes back
                    return;
                }

                double now = AppController.Now;
                var settings = _controller.Settings;
                var st = _controller.GetRenderState(now);
                var f = st.Frame;
                if (!st.Connected || !st.HasFrame || st.Reference is not { } reference || !f.IsOnTrack || f.OnPitRoad || f.Speed < MinSpeed)
                {
                    TurnOff();
                    // While unlocked and not driving, a faint sign shows where it will be, e.g. to pin it in VR.
                    bool driving = st.Connected && st.HasFrame && f.IsOnTrack && f.Speed >= MinSpeed;
                    Show(settings.ShowThrottleCue ? _throttle : _brake, _controller.OverlayUnlocked && !driving ? 0.45 : 0);
                    return;
                }

                double throttle = _throttle.Update(settings.ShowThrottleCue, reference, reference.Throttle, settings.ThrottleCuePercent, f.LapDistPct, now);
                double brake = _brake.Update(settings.ShowBrakeCue, reference, reference.Lap.Brake, settings.BrakeCuePercent, f.LapDistPct, now);
                // They share the place, so should both be on, the one that lit up last is shown.
                if (brake > 0 && (throttle <= 0 || _brake.LitAt > _throttle.LitAt)) Show(_brake, brake);
                else Show(_throttle, throttle);
            }

            private void TurnOff()
            {
                _throttle.TurnOff();
                _brake.TurnOff();
            }

            private void Show(Pedal pedal, double strength)
            {
                if (strength == _strength && (pedal == _shown || strength == 0)) return; // nearly always: nothing to redraw
                _shown = pedal;
                _strength = strength;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext dc)
            {
                if (_strength <= 0) return;
                var r = new Rect(4, 4, Math.Max(1, ActualWidth - 8), Math.Max(1, ActualHeight - 8));
                var text = new FormattedText(_shown.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 76,
                    Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.PushOpacity(_strength);
                dc.DrawRoundedRectangle(_shown.Fill, Edge, r, 22, 22);
                dc.DrawText(text, new Point(r.Left + (r.Width - text.Width) / 2, r.Top + (r.Height - text.Height) / 2));
                dc.Pop();
            }
        }

        /// <summary>One pedal's sign: how it looks and when it's on.</summary>
        private sealed class Pedal
        {
            private readonly PedalCue _cue = new PedalCue();
            private ReferenceLap? _pointsOf;
            private int _pointsAt;
            private double[] _points = Array.Empty<double>();

            public Pedal(string text, Color color)
            {
                Text = text;
                Fill = new SolidColorBrush(color);
                Fill.Freeze();
            }

            public string Text { get; }
            public Brush Fill { get; }
            public double LitAt => _cue.LitAt;

            public void TurnOff() => _cue.Reset();

            /// <summary>How strongly to show the sign now, 0 to 1.</summary>
            public double Update(bool on, ReferenceLap reference, float[] pedal, int percent, double lapDistPct, double now)
            {
                if (!on)
                {
                    TurnOff();
                    return 0;
                }
                if (reference != _pointsOf || percent != _pointsAt)
                {
                    _points = PedalPoints.Find(reference.Lap, pedal, percent / 100.0);
                    _pointsOf = reference;
                    _pointsAt = percent;
                }
                return _cue.Update(_points, lapDistPct, now);
            }
        }
    }
}
