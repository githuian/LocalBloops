using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Telementor.Overlay
{
    /// <summary>
    /// A small click-through window that belongs to the overlay: on screen only while the overlay is, and always
    /// above the sim like it. Once a second it's put (back) in its place, because the sim's window and the
    /// screens can change.
    /// </summary>
    public abstract class CompanionWindow : Window
    {
        private const string SimWindowClass = "SimWinClass";

        private readonly OverlayWindow _overlay;
        private readonly DispatcherTimer _placeTimer;

        protected CompanionWindow(AppController controller, OverlayWindow overlay, string title)
        {
            Controller = controller;
            _overlay = overlay;

            Title = title;
            Icon = overlay.Icon;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = controller.Settings.PinnableWindow; // see ApplyPinnableStyle
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;

            _placeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _placeTimer.Tick += (_, _) => PlaceIfShown();
        }

        protected AppController Controller { get; }
        protected IntPtr Handle { get; private set; }

        /// <summary>Puts the window in its place and on top. Only called while it's on screen.</summary>
        protected abstract void Place();

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Handle = new WindowInteropHelper(this).Handle;
            NativeMethods.SetExStyle(Handle,
                NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT, 0);
            ApplyPinnableStyle();
            PlaceIfShown();
            _placeTimer.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            _placeTimer.Stop();
            Handle = IntPtr.Zero;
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
            PlaceIfShown();
        }

        /// <summary>
        /// Like the overlay: a normal app window that VR pinning tools can list, or else a tool window. Then
        /// the overlay owns it, which keeps it above the sim, since the sim owns the overlay.
        /// </summary>
        public void ApplyPinnableStyle()
        {
            if (Handle == IntPtr.Zero) return;
            bool pinnable = Controller.Settings.PinnableWindow;
            bool wasVisible = IsVisible;
            if (wasVisible) Hide(); // the shell re-reads the style when the window is shown again

            ShowInTaskbar = pinnable;
            if (pinnable) NativeMethods.SetExStyle(Handle, NativeMethods.WS_EX_APPWINDOW, NativeMethods.WS_EX_TOOLWINDOW);
            else NativeMethods.SetExStyle(Handle, NativeMethods.WS_EX_TOOLWINDOW, NativeMethods.WS_EX_APPWINDOW);
            new WindowInteropHelper(this).Owner = pinnable ? IntPtr.Zero : new WindowInteropHelper(_overlay).Handle;

            if (wasVisible) Show();
        }

        private void PlaceIfShown()
        {
            if (Handle != IntPtr.Zero && IsVisible) Place();
        }

        /// <summary>The sim's window in pixels, or the primary screen without one.</summary>
        private protected static NativeMethods.RECT SimArea()
        {
            IntPtr sim = NativeMethods.FindWindowW(SimWindowClass, null);
            if (sim != IntPtr.Zero && NativeMethods.GetWindowRect(sim, out var r)
                && r.Left > -30000 // where Windows keeps minimized windows
                && r.Right - r.Left > 300 && r.Bottom - r.Top > 200) return r;
            var screen = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? default;
            return new NativeMethods.RECT { Left = screen.Left, Top = screen.Top, Right = screen.Right, Bottom = screen.Bottom };
        }

        /// <summary>Moves the window there if it isn't already, and keeps it on top. In pixels.</summary>
        protected void MoveTo(int left, int top, int width, int height)
        {
            if (!NativeMethods.GetWindowRect(Handle, out var own)) return;
            uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;
            if (left == own.Left && top == own.Top) flags |= NativeMethods.SWP_NOMOVE;
            if (width == own.Right - own.Left && height == own.Bottom - own.Top) flags |= NativeMethods.SWP_NOSIZE;
            NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, left, top, width, height, flags);
        }
    }
}
