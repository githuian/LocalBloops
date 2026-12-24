using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Telementor.Overlay
{
    /// <summary>
    /// Shows how far left or right of the reference line the car is, in a small window of its own. While the
    /// overlay is unlocked it can be dragged, and resized by its bottom right corner; the place is the same for
    /// every car. Until then it sits below the throttle sign, in the middle of the sim's window.
    /// </summary>
    public sealed class LineRadarWindow : CompanionWindow
    {
        private const double DefaultWidth = 150, DefaultHeight = 135, MinSide = 90;
        private const double BelowMiddle = 76; // clear of the throttle sign, which reaches 70 below it
        private const double Grip = 18;

        private readonly View _view;
        private HwndSource? _source;
        private bool _unlocked, _moving, _resizing;
        private NativeMethods.POINT _resizeCursor;
        private NativeMethods.RECT _resizeFrom;

        public LineRadarWindow(AppController controller, OverlayWindow overlay)
            : base(controller, overlay, "Telementor line radar")
        {
            Width = DefaultWidth;
            Height = DefaultHeight;
            Content = _view = new View(controller);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(WndProc);
            base.OnSourceInitialized(e);
            ApplyClickThrough();
        }

        protected override void OnClosed(EventArgs e)
        {
            _source?.RemoveHook(WndProc);
            base.OnClosed(e);
        }

        public void SetUnlocked(bool unlocked)
        {
            if (unlocked == _unlocked) return;
            _unlocked = unlocked;
            if (!unlocked && _resizing) NativeMethods.ReleaseCapture();
            ApplyClickThrough();
        }

        private void ApplyClickThrough()
        {
            if (Handle == IntPtr.Zero) return;
            NativeMethods.SetExStyle(Handle, _unlocked ? 0 : NativeMethods.WS_EX_TRANSPARENT, _unlocked ? NativeMethods.WS_EX_TRANSPARENT : 0);
        }

        protected override void Place()
        {
            if (_moving || _resizing) return;
            var saved = Controller.Settings.LineRadarBounds;
            if (saved != null && IsOnAScreen(saved))
            {
                MoveTo((int)saved.Left, (int)saved.Top, (int)saved.Width, (int)saved.Height);
                return;
            }
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var sim = SimArea();
            int width = (int)Math.Round(DefaultWidth * dpi), height = (int)Math.Round(DefaultHeight * dpi);
            MoveTo((sim.Left + sim.Right - width) / 2, (int)Math.Round((sim.Top + sim.Bottom) / 2.0 + BelowMiddle * dpi), width, height);
        }

        /// <summary>Its middle is, so there's something to grab. False while that monitor is off.</summary>
        private static bool IsOnAScreen(OverlayBounds b)
        {
            var middle = new System.Drawing.Point((int)(b.Left + b.Width / 2), (int)(b.Top + b.Height / 2));
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
                if (screen.Bounds.Contains(middle)) return true;
            return false;
        }

        /// <summary>Only after the user moved or resized it, so moves by Windows itself are never kept.</summary>
        private void SavePlace()
        {
            if (!NativeMethods.GetWindowRect(Handle, out var r)) return;
            var s = Controller.Settings;
            s.LineRadarBounds = new OverlayBounds { Left = r.Left, Top = r.Top, Width = r.Right - r.Left, Height = r.Bottom - r.Top };
            s.Save();
            Log.Info($"Saved the line radar's place: {r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top} pixels");
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case NativeMethods.WM_NCHITTEST:
                    handled = true;
                    return new IntPtr(!_unlocked ? NativeMethods.HTTRANSPARENT
                        : IsOnGrip(lParam) ? NativeMethods.HTBOTTOMRIGHT : NativeMethods.HTCAPTION);
                case NativeMethods.WM_ENTERSIZEMOVE:
                    _moving = true;
                    break;
                case NativeMethods.WM_EXITSIZEMOVE:
                    _moving = false;
                    SavePlace();
                    break;
                // Windows doesn't resize a window like this one by itself; see OverlayWindow.
                case NativeMethods.WM_NCLBUTTONDOWN when _unlocked && wParam.ToInt32() == NativeMethods.HTBOTTOMRIGHT:
                    handled = true;
                    if (!NativeMethods.GetCursorPos(out _resizeCursor) || !NativeMethods.GetWindowRect(hwnd, out _resizeFrom)) break;
                    _resizing = true;
                    NativeMethods.SetCapture(hwnd);
                    break;
                case NativeMethods.WM_MOUSEMOVE when _resizing:
                    handled = true;
                    if (!NativeMethods.GetCursorPos(out var p)) break;
                    int min = (int)(MinSide * VisualTreeHelper.GetDpi(this).DpiScaleX);
                    MoveTo(_resizeFrom.Left, _resizeFrom.Top,
                        Math.Max(min, _resizeFrom.Right - _resizeFrom.Left + p.X - _resizeCursor.X),
                        Math.Max(min, _resizeFrom.Bottom - _resizeFrom.Top + p.Y - _resizeCursor.Y));
                    break;
                case NativeMethods.WM_LBUTTONUP when _resizing:
                    handled = true;
                    NativeMethods.ReleaseCapture(); // triggers WM_CAPTURECHANGED
                    break;
                case NativeMethods.WM_CAPTURECHANGED when _resizing:
                    _resizing = false;
                    SavePlace();
                    break;
            }
            return IntPtr.Zero;
        }

        private bool IsOnGrip(IntPtr lParam)
        {
            long at = lParam.ToInt64();
            int x = (short)(at & 0xFFFF), y = (short)((at >> 16) & 0xFFFF);
            double grip = Grip * VisualTreeHelper.GetDpi(this).DpiScaleX;
            return NativeMethods.GetWindowRect(Handle, out var r) && x >= r.Right - grip && y >= r.Bottom - grip;
        }

        /// <summary>
        /// The track from above, with the direction of travel up: the car (white) in the middle, and the
        /// reference (blue) with the line it drove, as far to the side as it really is.
        /// </summary>
        private sealed class View : FrameworkElement
        {
            private const double Range = 6;                      // m from the middle to either side
            private const double CarLength = 4.6, CarWidth = 1.9; // m
            private const double Slow = 10;                      // m/s

            private static readonly Typeface Ui = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            private static readonly Typeface UiBold = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            private static readonly Brush Panel = Fill(0xB4, 0x10, 0x12, 0x16);
            private static readonly Brush White = Fill(0xFF, 0xF2, 0xF2, 0xF2);
            private static readonly Brush Dim = Fill(0xC0, 0xF2, 0xF2, 0xF2);
            private static readonly Brush OnLine = Fill(0xFF, 0x2E, 0xCC, 0x55);
            private static readonly Brush Orange = Fill(0xFF, 0xFF, 0xA0, 0x20);
            private static readonly Brush Ghost = Fill(0x50, 0x5A, 0xB4, 0xFF);
            private static readonly Pen Grid = Line(Fill(0x28, 0xFF, 0xFF, 0xFF), 1);
            private static readonly Pen RefLine = Line(Fill(0xC0, 0x5A, 0xB4, 0xFF), 2.5);
            private static readonly Pen GhostEdge = Line(Fill(0xFF, 0x5A, 0xB4, 0xFF), 1.5);
            private static readonly Pen UnlockedEdge = Line(Orange, 2);

            private readonly AppController _controller;
            private readonly List<Point> _points = new List<Point>(64);
            private TimeSpan _lastRender = TimeSpan.MinValue;

            public View(AppController controller)
            {
                _controller = controller;
                Loaded += (_, _) => CompositionTarget.Rendering += OnRendering;
                Unloaded += (_, _) => CompositionTarget.Rendering -= OnRendering;
            }

            private void OnRendering(object? sender, EventArgs e)
            {
                var t = ((RenderingEventArgs)e).RenderingTime;
                if (!IsVisible || t == _lastRender) return; // WPF can raise this more than once per refresh
                _lastRender = t;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext dc)
            {
                if (ActualWidth < 40 || ActualHeight < 40) return;
                var r = new Rect(0, 0, ActualWidth, ActualHeight);
                bool unlocked = _controller.OverlayUnlocked;
                var st = _controller.GetRenderState(AppController.Now);
                bool driving = st.Connected && st.HasFrame && st.Frame.IsOnTrack;

                string? note = null;
                if (!driving) note = "";
                else if (st.Reference == null) note = "no reference";
                else if (st.Reference.Line == null) note = "this reference has no position data";
                else if (st.LinePosition is not { Settled: true }) note = "finding your position…";
                // Out of the way when there's nothing to show; a reason why is only for when there's time to read it.
                bool quiet = !driving || ((st.Reference?.Line == null) && st.Frame.Speed > Slow);
                if (quiet && !unlocked) return;

                dc.DrawRoundedRectangle(Panel, null, r, 6, 6);
                if (note == null) DrawRadar(dc, r, st);
                else DrawNote(dc, r, note.Length > 0 ? note : "line radar");
                if (unlocked)
                {
                    dc.DrawRoundedRectangle(null, UnlockedEdge, new Rect(1, 1, r.Width - 2, r.Height - 2), 6, 6);
                    for (int i = 1; i <= 3; i++)
                    {
                        double o = 4 * i + 2;
                        dc.DrawLine(UnlockedEdge, new Point(r.Right - o, r.Bottom - 3), new Point(r.Right - 3, r.Bottom - o));
                    }
                }
            }

            private void DrawRadar(DrawingContext dc, Rect r, RenderState st)
            {
                var line = st.Reference!.Line!;
                var position = st.LinePosition!;
                double labelH = Math.Clamp(r.Height * 0.16, 18, 36);
                var view = new Rect(r.Left, r.Top, r.Width, r.Height - labelH);
                double scale = view.Width / 2 / Range, cx = view.Left + view.Width / 2, cy = view.Top + view.Height * 0.6;
                dc.PushClip(new RectangleGeometry(view));
                for (int m = -4; m <= 4; m += 2)
                    dc.DrawLine(Grid, new Point(cx + m * scale, view.Top), new Point(cx + m * scale, view.Bottom));

                // The reference's line, seen from its own position at this point of the lap.
                double pct = st.Frame.LapDistPct;
                var here = line.At(pct);
                _points.Clear();
                for (double d = -(view.Bottom - cy) / scale - 2; d <= (cy - view.Top) / scale + 2; d += 1)
                {
                    var p = line.At(pct + d / st.TrackLengthMeters);
                    double dx = p.X - here.X, dy = p.Y - here.Y;
                    double right = dx * here.DirY - dy * here.DirX, forward = dx * here.DirX + dy * here.DirY;
                    _points.Add(new Point(cx + (right - position.Right) * scale, cy - forward * scale));
                }
                var path = new StreamGeometry();
                using (var ctx = path.Open())
                {
                    ctx.BeginFigure(_points[0], false, false);
                    ctx.PolyLineTo(_points, true, false);
                }
                path.Freeze();
                dc.DrawGeometry(null, RefLine, path);

                double carW = CarWidth * scale, carL = CarLength * scale;
                double edge = view.Width / 2 - carW / 2; // further away, it stays at the edge
                double ghostX = cx + Math.Clamp(-position.Right * scale, -edge, edge);
                dc.DrawRoundedRectangle(Ghost, GhostEdge, new Rect(ghostX - carW / 2, cy - carL / 2, carW, carL), 3, 3);
                dc.PushTransform(new RotateTransform(-position.Heading * 180 / Math.PI, cx, cy));
                dc.DrawRoundedRectangle(White, null, new Rect(cx - carW / 2, cy - carL / 2, carW, carL), 3, 3);
                dc.Pop();
                dc.Pop();

                double off = Math.Round(Math.Abs(position.Right), 1);
                string text = off < 0.3 ? "on the line"
                    : off.ToString("0.0", CultureInfo.InvariantCulture) + (position.Right > 0 ? " m right" : " m left");
                var label = Text(text, labelH * 0.7, off < 0.3 ? OnLine : White, UiBold);
                dc.DrawText(label, new Point(r.Left + (r.Width - label.Width) / 2, r.Bottom - labelH + (labelH - label.Height) / 2 - 1));
            }

            private void DrawNote(DrawingContext dc, Rect r, string note)
            {
                var text = Text(note, 12, Dim, Ui);
                text.MaxTextWidth = r.Width - 12;
                text.TextAlignment = TextAlignment.Center;
                dc.DrawText(text, new Point(r.Left + 6, r.Top + (r.Height - text.Height) / 2));
            }

            private FormattedText Text(string s, double size, Brush brush, Typeface face) =>
                new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

            private static Brush Fill(byte a, byte r, byte g, byte b)
            {
                var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
                brush.Freeze();
                return brush;
            }

            private static Pen Line(Brush brush, double thickness)
            {
                var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
                pen.Freeze();
                return pen;
            }
        }
    }
}
