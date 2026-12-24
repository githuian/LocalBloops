using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Telementor.Garage61;
using Telementor.Laps;
using Telementor.Overlay;
using Telementor.Telemetry;

namespace Telementor
{
    /// <summary>The Garage 61 login and the fastest teammate lap. Everything here runs on the UI thread.</summary>
    public sealed partial class AppController
    {
        private readonly Garage61Client _garage61;
        private readonly Garage61Tires _garage61Tires;
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
        private CancellationTokenSource? _garage61Login;

        /// <summary>Not inside the laps folder: the auto-pick there can't tell open from fixed setups.</summary>
        private readonly string _teamLapsFolder;

        public G61Account? Garage61Account => _garage61.Account;
        public bool Garage61LoginPending => _garage61Login != null;
        public bool TeamLapBusy { get; private set; }
        /// <summary>The last team lap that became the reference, and whether it was driven with a fixed setup.</summary>
        private volatile ReferenceLap? _teamReference;
        private bool? _teamReferenceFixed;
        /// <summary>Asked for while another was on its way: by the user (true) or the app (false).</summary>
        private bool? _teamLapAgain;

        /// <summary>The team to get laps from: the chosen one, or the only one.</summary>
        public G61Team? Garage61Team
        {
            get
            {
                var teams = Garage61Account?.Teams;
                if (teams == null) return null;
                return teams.FirstOrDefault(t => t.Slug == Settings.Garage61Team) ?? (teams.Length == 1 ? teams[0] : null);
            }
        }

        public async void LogInToGarage61()
        {
            if (_disposed || _garage61Login != null) return;
            using var login = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            _garage61Login = login;
            _tray?.Refresh();
            try
            {
                var account = await _garage61.LogInAsync(
                    url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), login.Token);
                if (_disposed) return;
                Log.Info($"Logged in to Garage 61 ({account.Teams?.Length ?? 0} team(s))");
                string next = Garage61Team != null ? $"Team laps come from {Garage61Team.Name}."
                    : account.Teams?.Length > 0 ? "Choose the team to get laps from in the tray menu."
                    : "You aren't in a Garage 61 team yet, so there are no team laps to get.";
                _tray?.Notify("Logged in to Garage 61", $"{account.Name}. {next}");
                AutoGetTeamLap();
            }
            catch (OperationCanceledException)
            {
                Log.Info("Garage 61 login canceled");
            }
            catch (Exception ex)
            {
                if (_disposed) return;
                Log.Info("Garage 61 login failed: " + ex.Message);
                _tray?.Notify("Garage 61 login failed", ex.Message);
            }
            finally
            {
                _garage61Login = null;
                if (!_disposed) _tray?.Refresh();
            }
        }

        public void CancelGarage61Login() => _garage61Login?.Cancel();

        public void LogOutOfGarage61()
        {
            try
            {
                _garage61.LogOut();
                Log.Info("Logged out of Garage 61");
                _tray?.Notify("Logged out of Garage 61", "The login was removed from this computer. Laps already downloaded are kept.");
            }
            catch (Exception ex)
            {
                Log.Error("Deleting the Garage 61 login failed", ex);
                _tray?.Notify("Couldn't remove the Garage 61 login", ex.Message);
            }
        }

        public void SetGarage61Team(string slug)
        {
            Settings.Garage61Team = slug;
            Settings.Save();
            _tray?.Refresh();
            AutoGetTeamLap();
        }

        public void SetAutoTeamLap(bool on)
        {
            Settings.AutoTeamLap = on;
            Settings.Save();
            if (on) AutoGetTeamLap();
        }

        /// <summary>Gets the team lap without being asked, if that's on and there's a session, a login and a team.</summary>
        private void AutoGetTeamLap()
        {
            var session = _session;
            if (!Settings.AutoTeamLap || !_connected || _demoMode || session == null || !session.HasCombo || _picksPending) return;
            if (Garage61Account == null || Garage61Team == null || session.FixedSetup == null) return;
            GetTeamLap(userAsked: false);
        }

        /// <summary>
        /// Makes the fastest teammate lap for this session, on the tires fitted now, the reference. If there's none, or Garage 61
        /// can't be reached, the current reference stays. When the app asks rather than the user, a lap the user chose
        /// or a better one stays too, and only a new reference is announced.
        /// </summary>
        public async void GetTeamLap(bool userAsked = true)
        {
            if (_disposed) return;
            if (TeamLapBusy)
            {
                _teamLapAgain = userAsked || _teamLapAgain == true;
                return;
            }
            var session = _session;
            if (!_connected || _demoMode || session == null || !session.HasCombo)
            {
                _tray?.Notify("Not in a session", "Join a session so Telementor knows the track, car and setup type to look for.");
                return;
            }

            var tires = _tires;
            TeamLapBusy = true;
            _tray?.Refresh();
            try
            {
                await _garage61.RefreshAccountAsync(_closing.Token); // teams may have changed
                var team = Garage61Team ?? throw new Garage61Exception(Garage61Account?.Teams?.Length > 0
                    ? "Choose the team to get laps from in the tray menu first."
                    : "You aren't in a Garage 61 team.");

                var (track, car) = await _garage61.FindIdsAsync(session.TrackId, session.CarId, _closing.Token);
                if (track == null || car == null)
                    throw new Garage61Exception($"Garage 61 doesn't know {(track == null ? session.TrackFullName : session.CarScreenName)} yet.");
                RememberGarage61Ids(session.TrackId, (int)track.Value, session.CarId, (int)car.Value);

                var found = await TeamLaps.FindFastestAsync(_garage61, session, team, track.Value, car.Value, tires, _teamLapsFolder, _closing.Token);
                if (_disposed) return;

                var now = _session;
                if (_demoMode || now == null || now.ComboKey != session.ComboKey || now.FixedSetup != session.FixedSetup
                    || !Tires.Match(found.Loaded.Lap.Tires, _tires))
                {
                    Log.Info("Garage 61 team lap dropped: the session changed while it was downloading");
                    return;
                }

                string setup = TeamLaps.SetupName(session.FixedSetup == true);
                var current = _reference;
                if (!userAsked && (HasUserReference(session) || (current != null && TrackLengthMatches(current.Lap, session)
                    && !Tires.IsBetter(found.Loaded.Lap, current.Lap, _tires))))
                {
                    Log.Info($"Garage 61 team lap: keeping reference '{current?.Label}' over {LapData.FormatLapTime(found.Lap.LapTime)}, lap {found.Lap.Id}");
                    return;
                }
                if (userAsked) _garage61Search++; // a search of the folders that's still running shouldn't replace it
                // Counts as picked by the app, so it goes when the track or car changes.
                var reference = new ReferenceLap(found.Loaded.Lap, ReferenceKind.Garage61,
                    $"G61 {found.Lap.DriverName} ({setup})", autoPicked: true);
                _teamReferenceFixed = session.FixedSetup;
                _teamReference = reference;
                if (userAsked) _userReference = reference;
                _reference = reference;
                ForgetGarage61Reference();
                Log.Info($"Garage 61 team lap: {LapData.FormatLapTime(found.Lap.LapTime)}, lap {found.Lap.Id}, {setup} setup");
                _tray?.Notify("Team lap loaded",
                    $"{LapData.FormatLapTime(found.Lap.LapTime)} · {found.Lap.DriverName} · {setup} setup · {Tires.Describe(found.Loaded.Lap.Tires)} · fastest of {found.Usable} in {team.Name} this season");
            }
            catch (OperationCanceledException)
            {
                // Closing.
            }
            catch (Exception ex)
            {
                if (_disposed) return;
                if (ex is Garage61Exception) Log.Info("Garage 61 team lap: " + ex.Message);
                else Log.Error("Garage 61 team lap failed", ex);
                if (userAsked) _tray?.Notify("No team lap loaded", ex.Message + " Your current reference is unchanged.");
            }
            finally
            {
                TeamLapBusy = false;
                if (!_disposed) _tray?.Refresh();
                if (_teamLapAgain is bool again)
                {
                    _teamLapAgain = null;
                    if (again) GetTeamLap();
                    else AutoGetTeamLap();
                }
            }
        }

        /// <summary>Lets "Search Garage 61" open filtered for this track and car too.</summary>
        private void RememberGarage61Ids(string trackId, int track, string carId, int car)
        {
            Settings.Garage61Tracks ??= new Dictionary<string, int>();
            Settings.Garage61Cars ??= new Dictionary<string, int>();
            Settings.Garage61Tracks[trackId] = track;
            Settings.Garage61Cars[carId] = car;
            Settings.Save();
        }
    }
}
