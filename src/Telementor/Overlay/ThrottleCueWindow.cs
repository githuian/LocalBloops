using System;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Telementor.Laps;

namespace Telementor.Overlay
{
    /// <summary>
    /// A big THROTTLE sign in the middle of the sim's window (or of the primary screen without one), shown as
    /// the car passes a point where the reference lap gets on the throttle. A separate click-through window,
    /// because the overlay itself can be anywhere; empty and invisible the rest of the time.
    /// </summary>
    public sealed class ThrottleCueWindow : Window
    {
        private const double MinSpeed = 5; // m/s
        private const string SimWindowClass = "SimWinClass";

        private readonly AppController _controller;
        private readonly OverlayWindow _overlay;
        private readonly DispatcherTimer _placeTimer;
        private IntPtr _hwnd;

        public ThrottleCueWindow(AppController controller, OverlayWindow overlay)
        {
            _controller = controller;
            _overlay = overlay;

            Title = "Telementor throttle sign";
            Icon = overlay.Icon;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = controller.Settings.PinnableWindow; // see ApplyPinnableStyle
            ShowActivated = false;
            IsHitTestVisible = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = 460;
            Height = 140;
            Content = new Sign(controller);

            // The sim's window can move, change size or come and go.
            _placeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _placeTimer.Tick += (_, _) => Place();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.SetExStyle(_hwnd,
                NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT, 0);
            ApplyPinnableStyle();
            Place();
            _placeTimer.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            _placeTimer.Stop();
            _hwnd = IntPtr.Zero;
            base.OnClosed(e);
        }

        public void SetShown(bool show)
        {
            if (show == IsVisible) return;
            if (!show)
            {
                Hide();
                return;
            }
            Show();
            Place();
        }

        /// <summary>
        /// Like the overlay: a normal app window that VR pinning tools can list, or else a tool window. Then
        /// the overlay owns it, which keeps it above the sim, since the sim owns the overlay.
        /// </summary>
        public void ApplyPinnableStyle()
        {
            if (_hwnd == IntPtr.Zero) return;
            bool pinnable = _controller.Settings.PinnableWindow;
            bool wasVisible = IsVisible;
            if (wasVisible) Hide(); // the shell re-reads the style when the window is shown again

            ShowInTaskbar = pinnable;
            if (pinnable) NativeMethods.SetExStyle(_hwnd, NativeMethods.WS_EX_APPWINDOW, NativeMethods.WS_EX_TOOLWINDOW);
            else NativeMethods.SetExStyle(_hwnd, NativeMethods.WS_EX_TOOLWINDOW, NativeMethods.WS_EX_APPWINDOW);
            new WindowInteropHelper(this).Owner = pinnable ? IntPtr.Zero : new WindowInteropHelper(_overlay).Handle;

            if (wasVisible) Show();
        }

        private void Place()
        {
            if (_hwnd == IntPtr.Zero || !IsVisible || !NativeMethods.GetWindowRect(_hwnd, out var own)) return;

            var screen = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? default;
            double x = screen.Left + screen.Width / 2.0, y = screen.Top + screen.Height / 2.0;
            IntPtr sim = NativeMethods.FindWindowW(SimWindowClass, null);
            if (sim != IntPtr.Zero && NativeMethods.GetWindowRect(sim, out var r)
                && r.Left > -30000 // where Windows keeps minimized windows
                && r.Right - r.Left > 300 && r.Bottom - r.Top > 200)
            {
                x = (r.Left + r.Right) / 2.0;
                y = (r.Top + r.Bottom) / 2.0;
            }

            int left = (int)Math.Round(x - (own.Right - own.Left) / 2.0), top = (int)Math.Round(y - (own.Bottom - own.Top) / 2.0);
            uint flags = NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;
            if (left == own.Left && top == own.Top) flags |= NativeMethods.SWP_NOMOVE;
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, left, top, 0, 0, flags);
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
