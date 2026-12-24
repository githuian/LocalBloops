using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Telementor.Laps;

namespace Telementor.Overlay
{
    /// <summary>
    /// A big THROTTLE sign in the middle of the sim's window (or of the primary screen without one), shown as
    /// the car passes a point where the reference lap gets on the throttle. A separate click-through window,
    /// because the overlay itself can be anywhere; empty and invisible the rest of the time.
    /// </summary>
    public sealed class ThrottleCueWindow : CompanionWindow
    {
        private const double MinSpeed = 5; // m/s

        public ThrottleCueWindow(AppController controller, OverlayWindow overlay)
            : base(controller, overlay, "Telementor throttle sign")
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
            private static readonly Brush Fill = new SolidColorBrush(Color.FromArgb(0xE6, 0x12, 0xA8, 0x3C));
            private static readonly Pen Edge = new Pen(Brushes.White, 5);

            private readonly AppController _controller;
            private readonly ThrottleCue _cue = new ThrottleCue();
            private ReferenceLap? _pointsOf;
            private int _pointsAt;
            private double[] _points = Array.Empty<double>();
            private double _strength;

            static Sign()
            {
                Fill.Freeze();
                Edge.Freeze();
            }

            public Sign(AppController controller)
            {
                _controller = controller;
                Loaded += (_, _) => CompositionTarget.Rendering += OnRendering;
                Unloaded += (_, _) => CompositionTarget.Rendering -= OnRendering;
            }

            private void OnRendering(object? sender, EventArgs e)
            {
                if (!IsVisible)
                {
                    _cue.Reset();
                    SetStrength(0); // so an old sign isn't there when the window comes back
                    return;
                }
                SetStrength(CueStrength());
            }

            private void SetStrength(double strength)
            {
                if (strength == _strength) return; // nearly always: nothing to redraw
                _strength = strength;
                InvalidateVisual();
            }

            private double CueStrength()
            {
                double now = AppController.Now;
                var st = _controller.GetRenderState(now);
                var f = st.Frame;
                if (!st.Connected || !st.HasFrame || st.Reference == null || !f.IsOnTrack || f.OnPitRoad || f.Speed < MinSpeed)
                {
                    _cue.Reset();
                    // While unlocked and not driving, a faint sign shows where it will be, e.g. to pin it in VR.
                    bool driving = st.Connected && st.HasFrame && f.IsOnTrack && f.Speed >= MinSpeed;
                    return _controller.OverlayUnlocked && !driving ? 0.45 : 0;
                }

                int percent = _controller.Settings.ThrottleCuePercent;
                if (st.Reference != _pointsOf || percent != _pointsAt)
                {
                    _points = ThrottlePoints.Find(st.Reference.Lap, st.Reference.Throttle, percent / 100.0);
                    _pointsOf = st.Reference;
                    _pointsAt = percent;
                }
                return _cue.Update(_points, f.LapDistPct, now);
            }

            protected override void OnRender(DrawingContext dc)
            {
                if (_strength <= 0) return;
                var r = new Rect(4, 4, Math.Max(1, ActualWidth - 8), Math.Max(1, ActualHeight - 8));
                var text = new FormattedText("THROTTLE", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 76,
                    Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.PushOpacity(_strength);
                dc.DrawRoundedRectangle(Fill, Edge, r, 22, 22);
                dc.DrawText(text, new Point(r.Left + (r.Width - text.Width) / 2, r.Top + (r.Height - text.Height) / 2));
                dc.Pop();
            }
        }
    }
}
