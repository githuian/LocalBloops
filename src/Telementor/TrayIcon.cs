using System;
using System.Linq;
using Telementor.Garage61;
using Telementor.Laps;
using Telementor.Overlay;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace Telementor
{
    /// <summary>WinForms NotifyIcon hosted on the WPF dispatcher thread.</summary>
    public sealed class TrayIcon : IDisposable
    {
        private readonly AppController _controller;
        private readonly WF.NotifyIcon _icon;
        private readonly SD.Icon _iconImage;
        private readonly WF.ToolStripMenuItem _status;
        private readonly WF.ToolStripMenuItem _track;
        private readonly WF.ToolStripMenuItem _car;
        private readonly WF.ToolStripMenuItem _reference;
        private readonly WF.ToolStripMenuItem _unlock;
        private readonly WF.ToolStripMenuItem _hide;
        private readonly WF.ToolStripMenuItem _mph;
        private readonly WF.ToolStripMenuItem _speedChart;
        private readonly WF.ToolStripMenuItem _offTrack;
        private readonly WF.ToolStripMenuItem _startup;
        private readonly WF.ToolStripMenuItem _pinnable;
        private readonly WF.ToolStripMenuItem _outsideSession;
        private readonly WF.ToolStripMenuItem _teamLap;
        private readonly WF.ToolStripMenuItem _autoTeamLap;
        private readonly WF.ToolStripMenuItem _everyone;
        private readonly WF.ToolStripMenuItem _saveGhosts;
        private readonly WF.ToolStripMenuItem _ghost;
        private readonly WF.ToolStripMenuItem _teams;
        private readonly WF.ToolStripMenuItem _garage61Login;
        private readonly WF.ToolStripMenuItem _garage61Search;
        private readonly WF.ToolStripMenuItem _garage61Save;
        private readonly WF.ToolStripMenuItem _trackGuide;
        private readonly WF.ToolStripMenuItem _garage61AutoPick;
        private readonly WF.ToolStripMenuItem _lapsFolder;
        private readonly WF.ToolStripMenuItem _demo;
        private readonly WF.ToolStripMenuItem _fill;
        private readonly WF.ToolStripMenuItem _lineRadar;
        private readonly WF.ToolStripMenuItem _throttleCue;
        private readonly WF.ToolStripMenuItem _throttleCueLevel;
        private readonly WF.ToolStripMenuItem _brakeCue;
        private readonly WF.ToolStripMenuItem _brakeCueLevel;
        private readonly WF.ToolStripMenuItem _installUpdate;
        private readonly WF.ToolStripMenuItem _checkUpdates;
        private readonly WF.ToolStripMenuItem _autoUpdates;
        private Action? _balloonClick;

        public TrayIcon(AppController controller)
        {
            _controller = controller;

            _status = new WF.ToolStripMenuItem { Enabled = false };
            _track = new WF.ToolStripMenuItem { Enabled = false };
            _car = new WF.ToolStripMenuItem { Enabled = false };
            _reference = new WF.ToolStripMenuItem { Enabled = false };
            _unlock = new WF.ToolStripMenuItem("Unlock overlay", null, (_, _) => _controller.ToggleOverlayUnlocked()) { ShortcutKeyDisplayString = "Ctrl+Shift+L" };
            _hide = new WF.ToolStripMenuItem("Hide overlay", null, (_, _) => _controller.ToggleOverlayVisible()) { ShortcutKeyDisplayString = "Ctrl+Shift+H" };
            _mph = new WF.ToolStripMenuItem("Speed in mph", null, (_, _) => { _controller.SetUseMph(!_controller.Settings.UseMph); Refresh(); });
            _speedChart = new WF.ToolStripMenuItem("Show speed chart", null, (_, _) => { _controller.SetShowSpeedChart(!_controller.ShowSpeedChart); Refresh(); });
            _offTrack = new WF.ToolStripMenuItem("Off-track invalidates lap", null, (_, _) => { _controller.SetOffTrackInvalidates(!_controller.Settings.OffTrackInvalidatesLap); Refresh(); });

            _startup = new WF.ToolStripMenuItem("Start with Windows", null, (_, _) =>
            {
                if (!StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled))
                    Notify("Couldn't change startup", "Windows didn't allow Telementor to update its startup entry.");
                Refresh();
            });

            _pinnable = new WF.ToolStripMenuItem("Pinnable window (for VR window pinning)", null, (_, _) => { _controller.SetPinnableWindow(!_controller.Settings.PinnableWindow); Refresh(); });

            _outsideSession = new WF.ToolStripMenuItem("Show when not in a session", null, (_, _) => { _controller.SetShowOutsideSession(!_controller.Settings.ShowOutsideSession); Refresh(); });

            _fill = new WF.ToolStripMenuItem("Shade under reference traces", null, (_, _) => { _controller.SetFillReferenceTraces(!_controller.Settings.FillReferenceTraces); Refresh(); });
            _lineRadar = new WF.ToolStripMenuItem("Line radar (left/right of the reference), experimental", null,
                (_, _) => { _controller.SetShowLineRadar(!_controller.Settings.ShowLineRadar); Refresh(); });
            _throttleCue = new WF.ToolStripMenuItem("Throttle sign (when the reference gets on it)", null,
                (_, _) => { _controller.SetShowThrottleCue(!_controller.Settings.ShowThrottleCue); Refresh(); });
            _throttleCueLevel = new WF.ToolStripMenuItem();
            foreach (int percent in new[] { 10, 25, 50, 75, 90 })
                _throttleCueLevel.DropDownItems.Add(new WF.ToolStripMenuItem($"{percent}%", null,
                    (_, _) => { _controller.SetThrottleCuePercent(percent); Refresh(); }) { Tag = percent });
            _brakeCue = new WF.ToolStripMenuItem("Brake sign (when the reference brakes)", null,
                (_, _) => { _controller.SetShowBrakeCue(!_controller.Settings.ShowBrakeCue); Refresh(); });
            _brakeCueLevel = new WF.ToolStripMenuItem();
            foreach (int percent in new[] { 10, 25, 50, 75, 90 })
                _brakeCueLevel.DropDownItems.Add(new WF.ToolStripMenuItem($"{percent}%", null,
                    (_, _) => { _controller.SetBrakeCuePercent(percent); Refresh(); }) { Tag = percent });
            _demo = new WF.ToolStripMenuItem("Demo mode (fake iRacing session)", null, (_, _) => { _controller.SetDemoMode(!_controller.DemoMode); Refresh(); });

            _garage61Search = new WF.ToolStripMenuItem("Open Garage 61 search", null, (_, _) => _controller.OpenGarage61Search());
            _garage61Save = new WF.ToolStripMenuItem("Save Garage 61 link for this track/car (from clipboard)", null, (_, _) => _controller.SaveGarage61LinkFromClipboard());

            _trackGuide = new WF.ToolStripMenuItem("Find a track guide on YouTube", null, (_, _) => _controller.OpenTrackGuideSearch());

            _teamLap = new WF.ToolStripMenuItem("Download the fastest Garage 61 lap now", null, (_, _) => _controller.GetTeamLap());
            _autoTeamLap = new WF.ToolStripMenuItem("Download the fastest Garage 61 lap when joining a session", null,
                (_, _) => { _controller.SetAutoTeamLap(!_controller.Settings.AutoTeamLap); Refresh(); });
            _everyone = new WF.ToolStripMenuItem("Look beyond my team (as far as Garage 61 allows)", null,
                (_, _) => { _controller.SetGarage61Everyone(!_controller.Settings.Garage61Everyone); Refresh(); });
            _saveGhosts = new WF.ToolStripMenuItem("Save the lap's ghost for iRacing too (test, time trial, time attack)", null,
                (_, _) => { _controller.SetSaveGhosts(!_controller.Settings.SaveGhosts); Refresh(); });
            _ghost = new WF.ToolStripMenuItem("Ghost", null, (_, _) => _controller.ShowGhostFile())
            {
                ToolTipText = "In iRacing: Settings, search \"comparison\", Load Comparison Data, pick this file, and turn on the reference car.\nClick to show the file in its folder.",
            };
            _teams = new WF.ToolStripMenuItem("Garage 61 team");
            _garage61Login = new WF.ToolStripMenuItem("Log in to Garage 61…", null, (_, _) =>
            {
                if (_controller.Garage61LoginPending) _controller.CancelGarage61Login();
                else if (_controller.Garage61Account != null) _controller.LogOutOfGarage61();
                else _controller.LogInToGarage61();
            });

            _lapsFolder = new WF.ToolStripMenuItem("Laps folder…", null, (_, _) => _controller.BrowseForLapsFolder());

            _garage61AutoPick = new WF.ToolStripMenuItem("Auto-pick fastest Garage 61 lap (Downloads + laps folder)", null,
                (_, _) => { _controller.SetAutoPickGarage61(!_controller.Settings.AutoPickGarage61); Refresh(); });

            _installUpdate = new WF.ToolStripMenuItem("Install update", null, (_, _) => _controller.PromptInstallUpdate()) { Visible = false };
            _installUpdate.Font = new SD.Font(_installUpdate.Font, SD.FontStyle.Bold);
            _checkUpdates = new WF.ToolStripMenuItem("Check for updates now", null, (_, _) => _controller.CheckForUpdates(manual: true));
            _autoUpdates = new WF.ToolStripMenuItem("Check for updates automatically", null,
                (_, _) => { _controller.SetCheckForUpdates(!_controller.Settings.CheckForUpdates); Refresh(); });

            var menu = new WF.ContextMenuStrip();
            menu.Items.Add(new WF.ToolStripMenuItem(AppVersion.Label) { Enabled = false });
            menu.Items.Add(_installUpdate);
            menu.Items.Add(_status);
            menu.Items.Add(_track);
            menu.Items.Add(_car);
            menu.Items.Add(_reference);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(_teamLap);
            menu.Items.Add(_ghost);
            menu.Items.Add(_autoTeamLap);
            menu.Items.Add(_everyone);
            menu.Items.Add(_saveGhosts);
            menu.Items.Add(_teams);
            menu.Items.Add(_garage61Login);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(_trackGuide);
            menu.Items.Add(_garage61Search);
            menu.Items.Add(_garage61Save);
            menu.Items.Add(new WF.ToolStripMenuItem("Load reference from Garage 61 CSV…", null, (_, _) => _controller.BrowseForGarage61Csv()));
            menu.Items.Add(new WF.ToolStripMenuItem("Pick fastest Garage 61 lap now", null, (_, _) => _controller.PickFastestGarage61Now()));
            menu.Items.Add(_garage61AutoPick);
            menu.Items.Add(new WF.ToolStripMenuItem("Load reference from .ibt…", null, (_, _) => _controller.BrowseForIbt()));
            menu.Items.Add(new WF.ToolStripMenuItem("Find fastest .ibt / saved lap in laps folder", null, (_, _) => _controller.SearchLapsFolderNow()));
            menu.Items.Add(new WF.ToolStripMenuItem("Use my best lap", null, (_, _) => _controller.UseBestLap()));
            menu.Items.Add(new WF.ToolStripMenuItem("Use last lap", null, (_, _) => _controller.UseLastLap()));
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(_unlock);
            menu.Items.Add(_hide);
            menu.Items.Add(_outsideSession);
            menu.Items.Add(_throttleCue);
            menu.Items.Add(_throttleCueLevel);
            menu.Items.Add(_brakeCue);
            menu.Items.Add(_brakeCueLevel);
            menu.Items.Add(_lineRadar);
            menu.Items.Add(_speedChart);
            menu.Items.Add(_fill);
            menu.Items.Add(_mph);
            menu.Items.Add(_offTrack);
            menu.Items.Add(_pinnable);
            menu.Items.Add(_startup);
            menu.Items.Add(_demo);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(_checkUpdates);
            menu.Items.Add(_autoUpdates);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(_lapsFolder);
            menu.Items.Add(new WF.ToolStripMenuItem("Open laps folder", null, (_, _) => _controller.OpenLapsFolder()));
            menu.Items.Add(new WF.ToolStripMenuItem("Exit", null, (_, _) => _controller.Exit()));
            menu.Opening += (_, _) => Refresh();

            _iconImage = LoadIcon();
            _icon = new WF.NotifyIcon
            {
                Icon = _iconImage,
                ContextMenuStrip = menu,
                Visible = true,
            };
            _icon.DoubleClick += (_, _) => _controller.ToggleOverlayVisible();
            _icon.BalloonTipClicked += (_, _) =>
            {
                var click = _balloonClick;
                _balloonClick = null;
                click?.Invoke();
            };
            Refresh();
        }

        public void Refresh()
        {
            var session = _controller.Session;
            bool hasCombo = session != null && session.HasCombo;
            _demo.Checked = _controller.DemoMode;
            _fill.Checked = _controller.Settings.FillReferenceTraces;
            _lineRadar.Checked = _controller.Settings.ShowLineRadar;
            _throttleCue.Checked = _throttleCueLevel.Enabled = _controller.Settings.ShowThrottleCue;
            int level = _controller.Settings.ThrottleCuePercent;
            _throttleCueLevel.Text = $"Throttle sign appears at {level}% throttle";
            foreach (WF.ToolStripMenuItem item in _throttleCueLevel.DropDownItems) item.Checked = item.Tag is int p && p == level;
            _brakeCue.Checked = _brakeCueLevel.Enabled = _controller.Settings.ShowBrakeCue;
            int brakeLevel = _controller.Settings.BrakeCuePercent;
            _brakeCueLevel.Text = $"Brake sign appears at {brakeLevel}% brake";
            foreach (WF.ToolStripMenuItem item in _brakeCueLevel.DropDownItems) item.Checked = item.Tag is int p && p == brakeLevel;
            _status.Text = _controller.DemoMode
                ? "Demo mode: fake session (iRacing ignored)"
                : _controller.Connected
                ? "iRacing: in a session" + (_controller.TiresNow != TireType.Unknown ? " · " + Tires.Describe(_controller.TiresNow).ToLowerInvariant() : "")
                : hasCombo ? "iRacing: not connected (last session below)" : "iRacing: not connected";

            // Track and car on their own lines so long names don't push the car off the end.
            // Kept after the session ends so you can still see which combo the overlay is set up for.
            _track.Visible = _car.Visible = hasCombo;
            if (hasCombo)
            {
                _track.Text = "Track: " + MenuText(Truncate(session!.TrackFullName, 70));
                var b = _controller.Settings.GetBounds(session.CarPath);
                string position = b != null
                    ? $"overlay at {b.Left:0},{b.Top:0}, {b.Width:0}×{b.Height:0}"
                    : "no saved overlay position";
                _car.Text = "Car: " + MenuText(Truncate(session.CarScreenName.Length > 0 ? session.CarScreenName : session.CarPath, 70))
                    + " · " + position;
            }

            var r = _controller.Reference;
            _reference.Text = r != null ? $"Ref: {LapData.FormatLapTime(r.Lap.LapTime)} ({MenuText(Truncate(r.Description, 60))})" : "Ref: none";

            _unlock.Text = _controller.OverlayUnlocked ? "Lock overlay" : "Unlock overlay (move/resize)";
            _hide.Text = _controller.OverlayVisible ? "Hide overlay" : "Show overlay";
            _mph.Checked = _controller.Settings.UseMph;
            _speedChart.Checked = _controller.ShowSpeedChart;
            _garage61AutoPick.Checked = _controller.Settings.AutoPickGarage61;
            string lf = _controller.LapsFolder;
            _lapsFolder.Text = "Laps folder: " + MenuText(lf.Length > 60 ? "…" + lf.Substring(lf.Length - 59) : lf) + "…";
            _offTrack.Checked = _controller.Settings.OffTrackInvalidatesLap;
            _startup.Checked = StartupRegistration.IsEnabled;
            _pinnable.Checked = _controller.Settings.PinnableWindow;
            _outsideSession.Checked = _controller.Settings.ShowOutsideSession;
            bool inSession = _controller.Connected && Garage61Links.InSession(session);
            // "&" would become a mnemonic underline in menu text, so double it.
            _garage61Search.Text = inSession
                ? "Search Garage 61: " + Truncate(session!.Describe(), 80).Replace("&", "&&")
                : "Open Garage 61 search";
            _garage61Save.Visible = inSession;
            _trackGuide.Enabled = _controller.Connected && !_controller.DemoMode && TrackGuides.SearchUrl(session) != null;
            _trackGuide.Text = _trackGuide.Enabled
                ? "Find a track guide on YouTube: " + Truncate(session!.Describe(), 80).Replace("&", "&&")
                : "Find a track guide on YouTube (join a session first)";
            RefreshGarage61Login();

            var update = _controller.AvailableUpdate;
            _installUpdate.Visible = update != null;
            if (update != null) _installUpdate.Text = $"Install update {update.VersionText}…";
            _installUpdate.Enabled = _checkUpdates.Enabled = !_controller.UpdateBusy;
            _autoUpdates.Checked = _controller.Settings.CheckForUpdates;

            string tip = "Telementor — " + (_controller.Connected ? "connected" : "waiting for iRacing");
            _icon.Text = Truncate(tip, 63);
        }

        private void RefreshGarage61Login()
        {
            var account = _controller.Garage61Account;
            var team = _controller.Garage61Team;
            _garage61Login.Text = _controller.Garage61LoginPending ? "Cancel the Garage 61 login (waiting for your browser)"
                : account != null ? $"Log out of Garage 61 ({MenuText(Truncate(account.Name, 40))})"
                : "Log in to Garage 61…";

            _teamLap.Visible = account != null;
            _autoTeamLap.Visible = account != null;
            _autoTeamLap.Checked = _controller.Settings.AutoTeamLap;
            _everyone.Visible = _saveGhosts.Visible = account != null;
            _everyone.Checked = _controller.Settings.Garage61Everyone;
            _saveGhosts.Checked = _controller.Settings.SaveGhosts;
            string? ghost = _controller.GhostFile;
            _ghost.Visible = ghost != null;
            if (ghost != null) _ghost.Text = "Load in iRacing: " + MenuText(Truncate(System.IO.Path.GetFileName(ghost), 70));
            _teamLap.Enabled = !_controller.TeamLapBusy;
            _teamLap.Text = _controller.TeamLapBusy ? "Getting the fastest Garage 61 lap…" : "Download the fastest Garage 61 lap now";

            var teams = account?.Teams ?? Array.Empty<G61Team>();
            _teams.Visible = teams.Length > 0;
            _teams.Text = "Garage 61 team: " + (team != null ? MenuText(Truncate(team.Name, 40)) : "choose one");
            // Rebuilt only when the teams change, so an open submenu isn't pulled away.
            if (!teams.Select(t => t.Slug).SequenceEqual(_teams.DropDownItems.Cast<WF.ToolStripItem>().Select(i => i.Name ?? "")))
            {
                _teams.DropDownItems.Clear();
                foreach (var t in teams)
                {
                    string slug = t.Slug;
                    _teams.DropDownItems.Add(new WF.ToolStripMenuItem(MenuText(Truncate(t.Name, 60)), null,
                        (_, _) => _controller.SetGarage61Team(slug)) { Name = slug });
                }
            }
            foreach (WF.ToolStripMenuItem item in _teams.DropDownItems) item.Checked = item.Name == team?.Slug;
        }

        /// <param name="onClick">Runs if the user clicks this notification.</param>
        public void Notify(string title, string text, Action? onClick = null)
        {
            _balloonClick = onClick;
            _icon.ShowBalloonTip(onClick != null ? 10000 : 3000, title, text, WF.ToolTipIcon.Info);
            Refresh();
        }

        public void Dispose()
        {
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
            _iconImage.Dispose();
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        /// <summary>"&" would become a mnemonic underline in menu text, so double it.</summary>
        private static string MenuText(string s) => s.Replace("&", "&&");

        /// <summary>The app's icon, in the size the notification area uses at this display scale.</summary>
        private static SD.Icon LoadIcon()
        {
            var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Telementor;component/Assets/Telementor.ico"));
            using var stream = resource.Stream;
            return new SD.Icon(stream, WF.SystemInformation.SmallIconSize);
        }
    }
}
