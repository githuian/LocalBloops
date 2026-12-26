using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Telementor.Garage61;
using Telementor.Laps;
using Telementor.Overlay;
using Telementor.Telemetry;

namespace Telementor
{
    public enum ReferenceKind
    {
        PersonalBest,
        LastLap,
        Ibt,
        Garage61,
    }

    public sealed class ReferenceLap
    {
        public ReferenceLap(LapData lap, ReferenceKind kind, string label, bool autoPicked = false)
        {
            Lap = lap;
            Kind = kind;
            Label = label;
            AutoPicked = autoPicked;
            Throttle = BlipFilter.WithoutBlips(lap);
            Line = RacingLine.From(lap);
        }

        public LapData Lap { get; }

        /// <summary>The lap's throttle as drawn: without downshift blips.</summary>
        public float[] Throttle { get; }

        /// <summary>The path it took; null when the lap has no positions.</summary>
        public RacingLine? Line { get; }

        public ReferenceKind Kind { get; }
        public string Label { get; }

        /// <summary>Chosen by the app (a folder search or the team lap) rather than loaded by the user.</summary>
        public bool AutoPicked { get; }

        /// <summary>The tires and where the lap came from: "Dry tires · Local PB", "Local PB · tires unknown".</summary>
        public string Description => Lap.Tires != TireType.Unknown
            ? $"{Tires.Describe(Lap.Tires)} · {Label}"
            : $"{Label} · {Tires.Describe(Lap.Tires)}";
    }

    /// <summary>Everything the overlay needs for one frame, captured in one go.</summary>
    public readonly struct RenderState
    {
        public RenderState(bool connected, bool hasFrame, TelemetryFrame frame, LiveLap? live, ReferenceLap? reference, double trackLength,
            LinePosition? linePosition)
        {
            Connected = connected;
            HasFrame = hasFrame;
            Frame = frame;
            Live = live;
            Reference = reference;
            TrackLengthMeters = trackLength;
            LinePosition = linePosition;
        }

        public bool Connected { get; }
        public bool HasFrame { get; }
        public TelemetryFrame Frame { get; }
        public LiveLap? Live { get; }
        public ReferenceLap? Reference { get; }
        public double TrackLengthMeters { get; }
        /// <summary>Null when unknown, and while the radar is turned off.</summary>
        public LinePosition? LinePosition { get; }
    }

    /// <summary>
    /// Wires live telemetry, the lap recorder, the reference lap, the overlay and the tray.
    /// Telemetry callbacks run on the reader thread; UI work is marshalled to the dispatcher.
    /// </summary>
    public sealed partial class AppController : IDisposable
    {
        private const string PbLabel = "Local PB";

        private readonly Dispatcher _ui;
        private readonly LiveTelemetry _live = new LiveTelemetry();
        private readonly DemoTelemetry _demo = new DemoTelemetry();
        private readonly LapRecorder _recorder = new LapRecorder(trackLive: true);
        private readonly LineTracker _line = new LineTracker(); // guarded by _recorderLock, apart from Current
        private readonly object _frameLock = new object();
        /// <summary>The recorder isn't thread-safe, and live and demo events come from different threads.</summary>
        private readonly object _recorderLock = new object();

        /// <summary>While on, the fake session drives everything and the real iRacing reader is ignored.</summary>
        private volatile bool _demoMode;
        /// <summary>Last session the real iRacing reported, restored when demo mode is turned off.</summary>
        private volatile SessionInfo? _liveSession;
        /// <summary>The reference in use when demo mode was turned on, put back when it's turned off.</summary>
        private ReferenceLap? _referenceBeforeDemo;

        private readonly FrameSmoother _frames = new FrameSmoother(); // guarded by _frameLock
        private volatile bool _connected;
        private volatile SessionInfo? _session;
        private volatile ReferenceLap? _reference;
        private volatile LapData? _best;
        private volatile LapData? _last;

        private OverlayWindow? _overlay;
        /// <summary>Belongs to the overlay: replaced with it and on screen only while it is. Null while turned off.</summary>
        private PedalSignWindow? _pedalSign;
        /// <summary>Same as the pedal sign.</summary>
        private LineRadarWindow? _lineRadar;
        private TrayIcon? _tray;
        private bool _disposed;
        private UpdateInfo? _update;
        private bool _updateNoticePending;
        private bool _updateBusy;
        private DispatcherTimer? _updateTimer;

        private readonly LapLibrary _library = new LapLibrary();
        /// <summary>Cancels the laps-folder search still running for a previous track/car.</summary>
        private CancellationTokenSource? _librarySearch;
        /// <summary>Fastest .ibt or saved lap the laps-folder search found for this track/car.</summary>
        private volatile ReferenceLap? _folderBest;

        public AppController(Dispatcher ui)
            : this(ui, Settings.Load(), new Garage61Client(Path.Combine(AppPaths.Root, "garage61-login.dat")),
                Path.Combine(AppPaths.Root, "garage61"))
        {
        }

        internal AppController(Dispatcher ui, Settings settings, Garage61Client garage61, string teamLapsFolder, string? ghostsFolder = null)
        {
            _ui = ui;
            Settings = settings;
            _garage61 = garage61;
            _garage61Tires = new Garage61Tires(garage61);
            _teamLapsFolder = teamLapsFolder;
            _ghostsFolder = ghostsFolder ?? GhostLaps.DefaultFolder;
            _recorder.OffTrackInvalidates = Settings.OffTrackInvalidatesLap;
            LapStore.Folder = Settings.EffectiveLapsFolder;
        }

        public Settings Settings { get; }
        public bool Connected => _connected;
        public SessionInfo? Session => _session;
        public ReferenceLap? Reference => _reference;
        public bool OverlayUnlocked => _overlay?.IsUnlocked ?? false;
        /// <summary>The user's hide/show choice (the overlay is also auto-hidden outside a session).</summary>
        public bool OverlayVisible => !Settings.OverlayHidden;

        public void Start(string[] args)
        {
            StartupRegistration.RefreshPathIfEnabled();
            CreateOverlay();

            _tray = new TrayIcon(this);
            if (_overlay?.HotkeyError != null) _tray.Notify("Hotkey unavailable", _overlay.HotkeyError);
            if (Settings.LoadProblem != null) _tray.Notify("Settings file problem", Settings.LoadProblem);

            Settings.SaveFailed += message => Ui(() => _tray?.Notify("Couldn't save settings",
                $"Your latest changes will be lost if this keeps failing. Telementor tries again at the next change and when it closes. {message}"));

            _live.ConnectionChanged += c => { if (!_demoMode) OnConnectionChanged(c); };
            _live.SessionInfoChanged += s =>
            {
                if (s.HasCombo || _liveSession == null || !_liveSession.HasCombo) _liveSession = s;
                if (!_demoMode) OnSessionInfoChanged(s);
            };
            _live.FrameReceived += f => { if (!_demoMode) OnFrame(f); };
            _demo.ConnectionChanged += c => { if (_demoMode) OnConnectionChanged(c); };
            _demo.SessionInfoChanged += s => { if (_demoMode) OnSessionInfoChanged(s); };
            _demo.FrameReceived += f => { if (_demoMode) OnFrame(f); };
            _recorder.LapCompleted += OnLapCompleted;
            _live.Start();
            if (args.Any(a => string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase))) SetDemoMode(true);

            var ibt = args.FirstOrDefault(a => a.EndsWith(".ibt", StringComparison.OrdinalIgnoreCase));
            var csv = args.FirstOrDefault(a => a.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
            if (ibt != null) LoadReferenceFromIbt(ibt);
            else if (csv != null) LoadReferenceFromGarage61Csv(csv);
            else if (!string.IsNullOrEmpty(Settings.Garage61Reference) && File.Exists(Settings.Garage61Reference))
                LoadReferenceFromGarage61Csv(Settings.Garage61Reference, quiet: true, autoPicked: Settings.Garage61ReferenceAutoPicked);

            // First check shortly after startup, then twice a day for copies left running.
            _updateTimer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(15) };
            _updateTimer.Tick += (_, _) =>
            {
                _updateTimer.Interval = TimeSpan.FromHours(12);
                if (Settings.CheckForUpdates) CheckForUpdates(manual: false);
            };
            _updateTimer.Start();
        }

        public UpdateInfo? AvailableUpdate => _update;
        public bool UpdateBusy => _updateBusy;

        public void SetCheckForUpdates(bool on)
        {
            Settings.CheckForUpdates = on;
            Settings.Save();
            if (on) CheckForUpdates(manual: false);
        }

        /// <summary>
        /// Asks GitHub for the latest release. Automatic checks only notify (never a dialog), and wait
        /// until you're out of an iRacing session; a manual check always reports what it found.
        /// </summary>
        public async void CheckForUpdates(bool manual)
        {
            if (_updateBusy || _disposed) return;
            _updateBusy = true;
            try
            {
                var found = await Updater.CheckAsync();
                if (_disposed) return;
                bool isNew = found != null && found.Version != _update?.Version;
                _update = found;
                Log.Info(found != null ? $"Update available: {found.VersionText}" : $"No update (running {AppVersion.Version})");
                if (found == null)
                {
                    if (manual) _tray?.Notify("Telementor is up to date", $"You have the latest version, {AppVersion.Version}.");
                }
                else if (manual)
                {
                    PromptInstallUpdate();
                }
                else if (isNew)
                {
                    _updateNoticePending = true;
                    if (!_connected || _demoMode) ShowPendingUpdateNotice();
                }
            }
            catch (Exception ex)
            {
                Log.Error("Update check failed", ex);
                if (manual) _tray?.Notify("Couldn't check for updates", ex.Message);
            }
            finally
            {
                _updateBusy = false;
                _tray?.Refresh();
            }
        }

        private void ShowPendingUpdateNotice()
        {
            if (!_updateNoticePending || _update == null) return;
            _updateNoticePending = false;
            _tray?.Notify($"Telementor {_update.VersionText} is available",
                $"You have {AppVersion.Version}. Click here, or tray → Install update, to install it.",
                PromptInstallUpdate);
        }

        public void PromptInstallUpdate()
        {
            var u = _update;
            if (u == null || _updateBusy) return;
            string debug = AppVersion.IsDebug ? "\n\nThis is a Debug build: the update installs over the regular installed copy." : "";
            var answer = MessageBox.Show(
                $"Telementor {u.VersionText} is available (you have {AppVersion.Version}).\n\n" +
                "Install it now? Telementor closes, installs the update and starts again. " +
                "Your settings and saved laps are kept.\n\n" +
                $"Yes: download ({u.Size / 1048576.0:0} MB) and install\n" +
                "No: not now\n" +
                "Cancel: open the release notes" + debug,
                "Telementor update", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) InstallUpdate(u);
            else if (answer == MessageBoxResult.Cancel) OpenUrl(u.PageUrl);
        }

        private async void InstallUpdate(UpdateInfo u)
        {
            _updateBusy = true;
            _tray?.Notify($"Downloading Telementor {u.VersionText}", "Telementor restarts by itself when the update is installed.");
            try
            {
                string path = await Updater.DownloadAsync(u);
                if (_disposed) return;
                Log.Info($"Starting installer {path} and exiting");
                Updater.RunInstaller(path);
                Exit();
            }
            catch (Exception ex)
            {
                Log.Error("Update download/install failed", ex);
                _updateBusy = false;
                _tray?.Notify("Update failed", ex.Message + " You can download it from the releases page instead.");
                _tray?.Refresh();
            }
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("Couldn't open " + url, ex); }
        }

        /// <summary>
        /// The overlay is owned by the sim window while it exists; if Windows takes the overlay down
        /// with the sim, build a new one rather than leaving the app without an overlay.
        /// </summary>
        private void CreateOverlay(OverlayBounds? previous = null)
        {
            Log.Info($"Creating overlay window (session car '{_session?.CarPath}')");
            var overlay = new OverlayWindow(this, previous);
            overlay.Closed += (_, _) =>
            {
                if (_disposed || _overlay != overlay) return;
                _ui.BeginInvoke(new Action(() =>
                {
                    if (_disposed) return;
                    CreateOverlay(overlay.LastBounds);
                    _tray?.Refresh();
                }));
            };
            _overlay = overlay;
            ClosePedalSign(); // belonged to the previous overlay
            CloseLineRadar();
            overlay.Show(); // creates the HWND (hotkeys need it) before possibly hiding
            RefreshOverlayVisibility();
        }

        private void ClosePedalSign()
        {
            _pedalSign?.Close();
            _pedalSign = null;
        }

        private void CloseLineRadar()
        {
            _lineRadar?.Close();
            _lineRadar = null;
        }

        private void RefreshLineRadar()
        {
            if (_disposed || _overlay == null) return;
            if (!Settings.ShowLineRadar)
            {
                CloseLineRadar();
                return;
            }
            if (_overlay.IsVisible) _lineRadar ??= new LineRadarWindow(this, _overlay);
            _lineRadar?.SetUnlocked(_overlay.IsUnlocked);
            _lineRadar?.SetShown(_overlay.IsVisible);
        }

        private void RefreshPedalSign()
        {
            if (_disposed || _overlay == null) return;
            if (!Settings.ShowThrottleCue && !Settings.ShowBrakeCue)
            {
                ClosePedalSign();
                return;
            }
            if (_overlay.IsVisible) _pedalSign ??= new PedalSignWindow(this, _overlay);
            _pedalSign?.SetShown(_overlay.IsVisible);
        }

        public void SetShowThrottleCue(bool show)
        {
            Settings.ShowThrottleCue = show;
            Settings.Save();
            RefreshPedalSign();
        }

        public void SetShowBrakeCue(bool show)
        {
            Settings.ShowBrakeCue = show;
            Settings.Save();
            RefreshPedalSign();
        }

        /// <summary>The sign picks the new level up by itself.</summary>
        public void SetBrakeCuePercent(int percent)
        {
            Settings.BrakeCuePercent = percent;
            Settings.Save();
        }

        /// <summary>The sign picks the new level up by itself.</summary>
        public void SetThrottleCuePercent(int percent)
        {
            Settings.ThrottleCuePercent = percent;
            Settings.Save();
        }

        /// <summary>
        /// The overlay is on screen only while iRacing is in a session and the user hasn't hidden it.
        /// While unlocked it stays visible so it can be positioned without the sim running.
        /// </summary>
        public void RefreshOverlayVisibility()
        {
            var o = _overlay;
            if (o == null) return;
            o.SetShown(!Settings.OverlayHidden && (_connected || o.IsUnlocked || Settings.ShowOutsideSession));
            RefreshPedalSign();
            RefreshLineRadar();
        }

        public void SetShowOutsideSession(bool show)
        {
            Settings.ShowOutsideSession = show;
            Settings.Save();
            RefreshOverlayVisibility();
        }

        /// <summary>Wall clock for <see cref="GetRenderState"/> and frame arrival times, in seconds.</summary>
        public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        /// <summary>What to draw at wall clock <paramref name="now"/>, with the car placed between telemetry frames.</summary>
        public RenderState GetRenderState(double now)
        {
            TelemetryFrame frame = default;
            bool hasFrame;
            lock (_frameLock)
            {
                hasFrame = _frames.HasFrame;
                if (hasFrame) frame = _frames.At(now);
            }

            // Shown slightly late, the car can still be on the old lap when the recorder has started the new one.
            var live = _recorder.Current;
            if (live?.Previous is LiveLap previous && frame.SessionTime < live.StartTime) live = previous;

            var reference = _reference;
            double len = _session?.TrackLengthMeters ?? 0;
            if (len <= 0 && reference != null) len = reference.Lap.TrackLengthMeters;
            if (len <= 0 && hasFrame && frame.LapDistPct > 0.05f) len = frame.LapDist / frame.LapDistPct;
            if (len <= 0) len = 4000;

            return new RenderState(_connected, hasFrame, frame, live, reference, len, _line.Current);
        }

        // ---- telemetry thread ----

        private void OnConnectionChanged(bool connected)
        {
            Log.Info(connected ? "iRacing connected (in a session)" : "iRacing disconnected");
            _connected = connected;
            if (connected) _picksPending = true; // another session, perhaps with other tires or setup rules
            if (!connected)
            {
                lock (_recorderLock)
                {
                    _recorder.Reset();
                    _line.Reset();
                }
                lock (_frameLock) _frames.Clear();
            }
            Ui(() =>
            {
                RefreshOverlayVisibility();
                if (!connected) ShowPendingUpdateNotice();
                _tray?.Refresh();
            });
        }

        private void OnSessionInfoChanged(SessionInfo info)
        {
            var old = _session;

            // A session text without our car or track is incomplete, not a change of car: acting on it
            // would drop the per-car settings (speed chart, overlay position) and reset the lap in
            // progress. Keep the last good session until a complete one arrives.
            if (!info.HasCombo && old != null && old.HasCombo)
            {
                Log.Info($"Ignoring incomplete session info (car '{info.CarPath}' track '{info.TrackId}'); keeping car '{old.CarPath}' track '{old.TrackId}'");
                return;
            }

            _session = info;
            if (old?.CarPath != info.CarPath || old?.TrackId != info.TrackId)
                Log.Info($"Session: car '{info.CarPath}' track '{info.TrackId}' (was car '{old?.CarPath}' track '{old?.TrackId}')");
            if (!string.IsNullOrEmpty(info.CarPath) && old?.CarPath != info.CarPath)
            {
                var car = info.CarPath;
                var carName = info.CarScreenName.Length > 0 ? info.CarScreenName : car;
                Ui(() =>
                {
                    if (_overlay == null) Log.Info($"Car changed to '{car}' but there's no overlay window");
                    var applied = _overlay?.ApplyCar(car);
                    if (applied == true)
                        _tray?.Notify("Overlay position loaded", $"Using your saved overlay position and size for {carName}.");
                    else if (applied == false)
                        _tray?.Notify("No saved overlay position",
                            $"{carName} has no saved position yet. Press Ctrl+Shift+L to unlock the overlay, move it if you like, then press it again to save.");
                });
            }
            if (old?.ComboKey == info.ComboKey) return;

            lock (_recorderLock) _recorder.Reset();
            _last = null;
            _folderBest = null;
            _tires = TireType.Unknown;
            _userReference = null;
            UseOwnBest(info, comboChanged: true); // until the first frame tells the tires
            _picksPending = true;
            Ui(() => _tray?.Refresh());
        }

        /// <summary>
        /// Loads the personal best for the tires fitted now, and makes it the reference unless the current one still suits.
        /// </summary>
        private void UseOwnBest(SessionInfo info, bool comboChanged)
        {
            var now = _tires;
            bool wet = now == TireType.Wet;
            var best = _best = LapStore.Load(info.ComboKey, wet);
            if (best == null && wet)
            {
                // Better than nothing if it was saved before Telementor kept the tires.
                best = LapStore.Load(info.ComboKey, wet: false);
                if (best != null && !Tires.Match(best.Tires, now)) best = null;
            }

            // A Garage 61 lap the user loaded has no iRacing combo key, and was picked on purpose: keep
            // it. One the auto-pick chose belonged to the previous combo, so it goes like any other.
            var current = _reference;
            // A CSV loaded before the session was known.
            if (current != null && current.Lap.Tires == TireType.Unknown) current.Lap.Tires = info.TiresOf(current.Lap.TireCompound);
            bool drop;
            if (current == null) drop = true;
            else if (current.Kind == ReferenceKind.Garage61 && !current.AutoPicked) drop = false;
            else if (comboChanged && current.Lap.ComboKey != info.ComboKey) drop = true;
            else if (current.Kind == ReferenceKind.PersonalBest)
                drop = !Tires.Match(current.Lap.Tires, now) || (best != null && Tires.IsBetter(best, current.Lap, now));
            else if (current == _userReference) drop = false;
            else drop = current.AutoPicked && (!Tires.Match(current.Lap.Tires, now)
                || (current == _teamReference && _teamReferenceFixed != info.FixedSetup));
            if (!drop) return;

            var reference = best != null ? new ReferenceLap(best, ReferenceKind.PersonalBest, PbLabel) : null;
            if (current != null && current == _userReference) _userReference = reference; // still "my best lap"
            _reference = reference;
        }

        // ---- tires and automatic picks ----

        /// <summary>How long to wait for iRacing to report the tires before picking laps without knowing them.</summary>
        private const double TireWait = 5; // s

        private volatile TireType _tires;
        /// <summary>The reference the user chose from the menu, which automatic picks leave alone.</summary>
        private volatile ReferenceLap? _userReference;
        /// <summary>We just joined a session: choose laps for it as soon as the tires are known.</summary>
        private volatile bool _picksPending;
        private double? _picksPendingSince; // telemetry thread only, like _nextTireCheck
        private double _nextTireCheck;

        /// <summary>The tires fitted to the car now.</summary>
        public TireType TiresNow => _tires;

        /// <summary>Follows the tires, and picks reference laps on joining a session and on a change between dry and wet.</summary>
        internal void FollowTires(in TelemetryFrame f, double now)
        {
            if (now < _nextTireCheck) return;
            var info = _session;
            if (info == null || !info.HasCombo) return;
            _nextTireCheck = now + 0.5;

            var read = info.TiresOf(f.TireCompound);
            var before = _tires;
            if (_picksPending)
            {
                _picksPendingSince ??= now;
                if (read == TireType.Unknown && now - _picksPendingSince < TireWait) return;
                _picksPending = false;
                _picksPendingSince = null;
                _tires = read;
                PickReferences(info, changedTires: false);
                return;
            }
            if (read == TireType.Unknown || read == before) return;
            _tires = read;
            PickReferences(info, changedTires: before != TireType.Unknown);
        }

        /// <param name="changedTires">Dry tires were swapped for wets or back during the session.</param>
        private void PickReferences(SessionInfo info, bool changedTires)
        {
            var now = _tires;
            Log.Info($"Picking reference laps for {info.Describe()}, {Tires.Describe(now)}");
            UseOwnBest(info, comboChanged: false);
            bool demo = _demoMode;
            Ui(() =>
            {
                _tray?.Refresh();
                if (changedTires) _tray?.Notify(Tires.Describe(now) + " fitted",
                    $"Telementor is looking for a reference lap on {TireWord(now)} tires.");
                if (demo) return;
                SearchLapsFolder(info, userAsked: false);
                if (Settings.AutoPickGarage61) AutoPickGarage61(info, userAsked: false);
                else WarnIfTrackMismatch();
                AutoGetTeamLap();
            });
        }

        private static string TireWord(TireType tires) => tires == TireType.Wet ? "wet" : "dry";

        /// <summary>Whether the reference is one the user chose for this track, which automatic picks leave alone.</summary>
        private bool HasUserReference(SessionInfo session)
        {
            var current = _reference;
            if (current == null) return false;
            return current == _userReference
                || (current.Kind == ReferenceKind.Garage61 && !current.AutoPicked && TrackLengthMatches(current.Lap, session));
        }

        // ---- laps folder ----

        public string LapsFolder => Settings.EffectiveLapsFolder;

        /// <summary>
        /// Searches the laps folder and its subfolders for the fastest .ibt or saved lap of this track/car on the
        /// tires fitted now.
        /// It becomes the reference when there's none yet or the reference is a slower personal best or an
        /// earlier find; a lap you picked yourself and Garage 61 laps are kept. When the user asks (tray menu)
        /// it replaces any reference.
        /// </summary>
        private void SearchLapsFolder(SessionInfo session, bool userAsked)
        {
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _librarySearch, cts)?.Cancel();
            string folder = Settings.EffectiveLapsFolder;
            bool offTrack = Settings.OffTrackInvalidatesLap;
            var now = _tires;

            Task.Run(() => _library.FindBest(folder, session.ComboKey, offTrack, now, cts.Token), cts.Token).ContinueWith(t => Ui(() =>
            {
                if (t.IsCanceled || cts.IsCancellationRequested) return;
                if (t.IsFaulted)
                {
                    var err = t.Exception?.GetBaseException();
                    if (err is OperationCanceledException) return;
                    Log.Error("Laps folder search failed", err);
                    if (userAsked) _tray?.Notify("Couldn't search the laps folder", err?.Message ?? "Unknown error");
                    return;
                }
                if (_demoMode || _session?.ComboKey != session.ComboKey) return;

                var found = t.Result;
                if (found.Best == null || found.Path == null)
                {
                    _folderBest = null;
                    if (userAsked)
                        _tray?.Notify("No lap in the laps folder",
                            found.OnlyOtherTires
                                ? $"{folder} has laps for {session.Describe()}, but none on {TireWord(now)} tires."
                                : $"No .ibt or saved lap for {session.Describe()} in {folder} or its subfolders "
                                + $"({found.IbtFiles} .ibt file(s) checked).");
                    return;
                }

                var lap = found.Best;
                string label = found.FromIbt
                    ? $"IBT {Path.GetFileNameWithoutExtension(found.Path)} L{lap.LapNumber} (auto)"
                    : new[] { false, true }.Any(wet => string.Equals(Path.GetFullPath(found.Path!),
                        Path.GetFullPath(LapStore.FileFor(session.ComboKey, wet)), StringComparison.OrdinalIgnoreCase))
                        ? PbLabel
                        : $"Saved lap ({Path.GetFileName(Path.GetDirectoryName(found.Path))})";
                var reference = new ReferenceLap(lap, found.FromIbt ? ReferenceKind.Ibt : ReferenceKind.PersonalBest, label, autoPicked: true);
                _folderBest = reference;

                var current = _reference;
                bool replaceable = current == null || (current != _userReference
                    && (current.Kind == ReferenceKind.PersonalBest || (current.Kind == ReferenceKind.Ibt && current.AutoPicked)));
                bool use = userAsked || (replaceable && Tires.IsBetter(lap, current?.Lap, now));
                if (!use)
                {
                    Log.Info($"Laps folder: keeping reference '{current?.Label}' over {LapData.FormatLapTime(lap.LapTime)} from {found.Path}");
                    return;
                }

                bool changed = current == null || current.Label != label || current.Lap.LapTime != lap.LapTime;
                if (current?.Kind == ReferenceKind.Garage61) ForgetGarage61Reference();
                _reference = reference;
                if (userAsked) _userReference = reference;
                _tray?.Refresh();
                if (changed || userAsked)
                {
                    _tray?.Notify("Lap found in laps folder",
                        $"{LapData.FormatLapTime(lap.LapTime)} · {reference.Description} · {found.IbtMatching} matching .ibt, {found.SavedLaps} saved lap(s)");
                }
            }), TaskScheduler.Default);
        }

        public void SearchLapsFolderNow()
        {
            var s = _session;
            if (s == null || !s.HasCombo || _demoMode)
            {
                _tray?.Notify("Not in a session", "Join a session so Telementor knows the track and car to look for.");
                return;
            }
            SearchLapsFolder(s, userAsked: true);
        }

        public void BrowseForLapsFolder()
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Laps folder: new personal bests are saved here, and it's searched with all its subfolders "
                    + "for Garage 61 CSVs, .ibt files and saved laps.",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                InitialDirectory = Directory.Exists(LapsFolder) ? LapsFolder : "",
            };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                SetLapsFolder(dlg.SelectedPath);
        }

        public void SetLapsFolder(string folder)
        {
            bool isDefault = string.Equals(Path.GetFullPath(folder).TrimEnd('\\'),
                Path.GetFullPath(AppPaths.LapsDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            Settings.LapsFolder = isDefault ? null : folder;
            Settings.Save();
            LapStore.Folder = Settings.EffectiveLapsFolder;
            Log.Info($"Laps folder set to {LapStore.Folder}");
            LapStore.SaveUnsaved(); // bests the old folder couldn't take

            var s = _session;
            if (s != null && s.HasCombo && !_demoMode)
            {
                _best = LapStore.Load(s.ComboKey, _tires == TireType.Wet);
                _folderBest = null;
                SearchLapsFolder(s, userAsked: false);
                if (Settings.AutoPickGarage61) AutoPickGarage61(s, userAsked: false);
            }
            _tray?.Refresh();
            _tray?.Notify("Laps folder set", $"{LapStore.Folder} — new personal bests are saved here, and it's searched with its subfolders.");
        }

        // ---- Garage 61 auto-pick ----

        private int _garage61Search; // number of the newest search; UI thread only

        /// <summary>
        /// Looks in Downloads and the laps folder (with subfolders) for the fastest Garage 61 export of this
        /// track/car on the tires fitted now and makes it the reference. A lap the user chose for this track, or a
        /// better team lap, wins over the auto-pick, unless the user asked for the pick (tray menu).
        /// </summary>
        private void AutoPickGarage61(SessionInfo session, bool userAsked)
        {
            var folders = Garage61AutoPick.FoldersFor(Settings.EffectiveLapsFolder);
            string folder = Garage61AutoPick.Describe(folders);
            int search = ++_garage61Search;
            var now = _tires;
            Task.Run(() => Garage61AutoPick.FindFastest(folders, session, now, _garage61Tires.LookUp)).ContinueWith(t => Ui(() =>
            {
                // A search can wait for a download to finish; a newer one has seen everything this one did.
                if (search != _garage61Search) return;
                if (t.IsFaulted)
                {
                    Log.Error("Garage 61 auto-pick failed", t.Exception?.GetBaseException());
                    if (userAsked) _tray?.Notify("Couldn't pick a Garage 61 lap", t.Exception?.GetBaseException().Message ?? "Unknown error");
                    return;
                }
                // The session may have moved on while the files were read.
                if (_demoMode || _session?.ComboKey != session.ComboKey) return;

                var (pick, unreadable, otherTires) = t.Result;
                if (pick == null)
                {
                    if (userAsked && unreadable != null)
                        _tray?.Notify("Couldn't read the Garage 61 lap",
                            $"{unreadable} matches, but it's still downloading, in use or incomplete. Try again in a moment.");
                    else if (userAsked && otherTires > 0)
                        _tray?.Notify("No Garage 61 lap for these tires",
                            $"{otherTires} Garage 61 CSV(s) match {session.Describe()}, but none is on {TireWord(now)} tires.");
                    else if (userAsked)
                        _tray?.Notify("No Garage 61 lap found",
                            $"No Garage 61 CSV in {folder} matches {session.Describe()}. Download one from Garage 61 first.");
                    WarnIfTrackMismatch();
                    return;
                }

                var current = _reference;
                if (!userAsked && HasUserReference(session))
                {
                    Log.Info("Garage 61 auto-pick: keeping the lap chosen by hand for this track");
                    return;
                }
                if (!userAsked && current != null && current == _teamReference
                    && !Tires.IsBetter(pick.Result.Lap, current.Lap, now))
                {
                    Log.Info("Garage 61 auto-pick: keeping the team lap");
                    return;
                }

                bool same = current != null && current.Kind == ReferenceKind.Garage61
                    && string.Equals(Settings.Garage61Reference, pick.Path, StringComparison.OrdinalIgnoreCase);
                ApplyGarage61(pick.Result, pick.Path, autoPicked: true);
                if (userAsked) _userReference = _reference;
                if (!same || userAsked)
                {
                    var lap = pick.Result.Lap;
                    _tray?.Notify("Garage 61 lap picked",
                        $"{LapData.FormatLapTime(lap.LapTime)} · {Garage61Driver(pick.Result, pick.Path)} · {Tires.Describe(lap.Tires)} · fastest of {pick.Matches} matching file(s)"
                        + (userAsked && unreadable != null ? $". Skipped a file that couldn't be read: {unreadable}" : ""));
                }
            }), TaskScheduler.Default);
        }

        private static bool TrackLengthMatches(LapData lap, SessionInfo s) =>
            s.TrackLengthMeters <= 0 || lap.TrackLengthMeters <= 0
            || Math.Abs(lap.TrackLengthMeters - s.TrackLengthMeters) / s.TrackLengthMeters <= 0.03;

        public void PickFastestGarage61Now()
        {
            var s = _session;
            if (!_connected || s == null || !s.HasCombo)
            {
                _tray?.Notify("Not in a session", "Join a session so Telementor knows the track and car to look for.");
                return;
            }
            AutoPickGarage61(s, userAsked: true);
        }

        public void SetAutoPickGarage61(bool on)
        {
            Settings.AutoPickGarage61 = on;
            Settings.Save();
            var s = _session;
            if (on && _connected && !_demoMode && s != null && s.HasCombo) AutoPickGarage61(s, userAsked: false);
        }

        /// <summary>A Garage 61 reference for another track would give a meaningless delta.</summary>
        private void WarnIfTrackMismatch()
        {
            var r = _reference;
            var s = _session;
            if (r == null || r.Kind != ReferenceKind.Garage61 || s == null || s.TrackLengthMeters <= 0) return;
            double diff = Math.Abs(r.Lap.TrackLengthMeters - s.TrackLengthMeters) / s.TrackLengthMeters;
            if (diff > 0.03)
            {
                _tray?.Notify("Reference may be for another track",
                    $"Garage 61 lap: {r.Lap.TrackName} ({r.Lap.TrackLengthMeters / 1000:0.00} km). Session: {s.TrackFullName} ({s.TrackLengthMeters / 1000:0.00} km).");
            }
        }

        private void OnFrame(TelemetryFrame f)
        {
            double now = Now;
            // Recorder first, so the lap in progress always covers the newest frame the overlay can see.
            lock (_recorderLock)
            {
                _recorder.Add(f);
                _line.Add(f, Settings.ShowLineRadar ? _reference?.Line : null);
            }
            lock (_frameLock) _frames.Add(f, now);
            FollowTires(f, now);
        }

        // ---- demo mode ----

        public bool DemoMode => _demoMode;

        /// <summary>
        /// Swaps between the real iRacing reader and a fake session (a car lapping a made-up track),
        /// so the overlay, laps and personal bests can be tried without the sim.
        /// </summary>
        public void SetDemoMode(bool on)
        {
            if (on == _demoMode) return;
            Log.Info(on ? "Demo mode on (fake iRacing session)" : "Demo mode off");
            if (on)
            {
                // A Garage 61 reference is for a real track; set it aside so the demo uses its own laps.
                _referenceBeforeDemo = _reference;
                _reference = null;
                // The demo is for looking at the overlay, so undo a "Hide overlay" left on from before.
                if (Settings.OverlayHidden)
                {
                    Settings.OverlayHidden = false;
                    Settings.Save();
                    RefreshOverlayVisibility();
                }
                _demoMode = true;
                _demo.Start();
            }
            else
            {
                _demo.Stop();          // its disconnect still gets through and clears the fake lap
                _demoMode = false;
                _reference = _referenceBeforeDemo;
                _referenceBeforeDemo = null;
                OnConnectionChanged(false);
                if (_live.IsConnected) OnConnectionChanged(true);
                var real = _liveSession;
                if (real != null && real.HasCombo)
                {
                    OnSessionInfoChanged(real);
                }
                else
                {
                    // No real session to go back to: forget the fake one and its laps.
                    var demoCombo = _session?.ComboKey;
                    _session = null;
                    _best = _last = null;
                    var r = _reference;
                    if (r != null && r.Kind != ReferenceKind.Garage61 && r.Lap.ComboKey == demoCombo) _reference = null;
                    // Otherwise a move from here on is saved for the demo car. Queued, so it runs after the demo's own ApplyCar.
                    Ui(() => _overlay?.ApplyCar(null));
                }
            }
            _tray?.Refresh();
        }

        private void OnLapCompleted(LapData lap)
        {
            var s = _session;
            if (s != null) Stamp(lap, s);
            _last = lap;

            // Wet and dry tires each have their own best. _best can still be the other one's if the change was only just seen.
            bool wet = lap.Tires == TireType.Wet;
            bool forNow = wet == (_tires == TireType.Wet);
            var best = forNow || s == null ? _best : LapStore.Load(s.ComboKey, wet);
            if (!lap.IsValid || s == null || !s.HasCombo || (best != null && best.LapTime <= lap.LapTime)) return;

            string title = wet ? "New personal best on wet tires" : "New personal best";
            string text = $"{LapData.FormatLapTime(lap.LapTime)} saved for {s.Describe()}";
            try
            {
                best = LapStore.SaveBest(lap);
            }
            catch (Exception ex)
            {
                Log.Error("Saving the personal best failed", ex);
                best = lap;
                title += " isn't saved yet";
                text = $"{LapData.FormatLapTime(lap.LapTime)} for {s.Describe()} couldn't be saved. Telementor tries again "
                    + $"when it closes or when you choose another laps folder. {ex.Message}";
            }
            if (forNow) _best = best;

            // Not the new lap when the file held a faster one, which couldn't be read when the session started.
            bool isNew = best == lap;
            var current = _reference;
            if (forNow && (current == null || (current.Kind == ReferenceKind.PersonalBest && (isNew || best.LapTime < current.Lap.LapTime))))
            {
                var reference = new ReferenceLap(best, ReferenceKind.PersonalBest, PbLabel);
                if (current != null && current == _userReference) _userReference = reference;
                _reference = reference;
            }
            if (isNew) Ui(() => _tray?.Notify(title, text));
            else Log.Info($"Kept the faster personal best on disk, {LapData.FormatLapTime(best.LapTime)}");
        }

        private static void Stamp(LapData lap, SessionInfo s) => LapLibrary.Stamp(lap, s);

        // ---- UI commands ----

        /// <summary>
        /// Where the "Load reference" dialogs open: the laps folder if the user set one (and it's
        /// there, e.g. the drive is plugged in), otherwise the fallback.
        /// </summary>
        private string ReferenceDialogFolder(string fallback)
        {
            string? chosen = Settings.LapsFolder;
            if (!string.IsNullOrWhiteSpace(chosen) && Directory.Exists(chosen)) return chosen;
            return Directory.Exists(fallback) ? fallback : "";
        }

        public void BrowseForIbt()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Load reference lap from .ibt",
                Filter = "iRacing telemetry (*.ibt)|*.ibt|All files (*.*)|*.*",
                InitialDirectory = ReferenceDialogFolder(AppPaths.TelemetryDir),
            };
            if (dlg.ShowDialog() == true) LoadReferenceFromIbt(dlg.FileName);
        }

        public void LoadReferenceFromIbt(string path)
        {
            bool offTrackInvalidates = Settings.OffTrackInvalidatesLap;
            var now = _tires;
            Task.Run(() => ScanIbt(path, offTrackInvalidates, now)).ContinueWith(t => Ui(() =>
            {
                if (t.IsFaulted)
                {
                    var msg = t.Exception?.GetBaseException().Message ?? "Unknown error";
                    MessageBox.Show($"Couldn't read {Path.GetFileName(path)}:\n{msg}", "Telementor",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var lap = t.Result;
                if (lap == null)
                {
                    MessageBox.Show($"No valid timed lap found in {Path.GetFileName(path)}.", "Telementor",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string label = $"IBT {Path.GetFileNameWithoutExtension(path)} L{lap.LapNumber}";
                _reference = _userReference = new ReferenceLap(lap, ReferenceKind.Ibt, label);
                _tray?.Refresh();
                _tray?.Notify("Reference loaded", $"{LapData.FormatLapTime(lap.LapTime)} · {lap.TrackName} · {lap.CarName}");
            }), TaskScheduler.Default);
        }

        /// <summary>The fastest lap on the tires fitted now. The user chose the file, so if there's none, its fastest on any.</summary>
        private static LapData? ScanIbt(string path, bool offTrackInvalidates, TireType now) =>
            LapLibrary.BestInIbt(path, offTrackInvalidates, now)
            ?? (now != TireType.Unknown ? LapLibrary.BestInIbt(path, offTrackInvalidates, TireType.Unknown) : null);

        public void BrowseForGarage61Csv()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Load reference lap from a Garage 61 CSV export",
                Filter = "Garage 61 CSV (*.csv)|*.csv|All files (*.*)|*.*",
                InitialDirectory = ReferenceDialogFolder(Garage61AutoPick.DefaultFolder),
            };
            if (dlg.ShowDialog() == true) LoadReferenceFromGarage61Csv(dlg.FileName);
        }

        public void LoadReferenceFromGarage61Csv(string path, bool quiet = false, bool autoPicked = false)
        {
            Task.Run(() =>
            {
                var loaded = Garage61Csv.Load(path);
                string id = Garage61Csv.ParseFileName(Path.GetFileNameWithoutExtension(path)).Id;
                if (id.Length > 0) loaded.Lap.TireCompound = _garage61Tires.LookUp(new[] { id })[id];
                loaded.Lap.Tires = _session?.TiresOf(loaded.Lap.TireCompound) ?? TireType.Unknown;
                return loaded;
            }).ContinueWith(t => Ui(() =>
            {
                if (t.IsFaulted)
                {
                    if (quiet) return;
                    var msg = t.Exception?.GetBaseException().Message ?? "Unknown error";
                    MessageBox.Show($"Couldn't read {Path.GetFileName(path)}:\n{msg}", "Telementor",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var result = t.Result;
                var lap = result.Lap;
                // The startup reload can finish after demo mode started: keep it for when the demo ends.
                if (quiet && _demoMode)
                {
                    _referenceBeforeDemo = MakeGarage61Reference(result, path, autoPicked);
                    return;
                }
                ApplyGarage61(result, path, autoPicked);
                if (!quiet)
                {
                    _tray?.Notify("Garage 61 reference loaded",
                        $"{LapData.FormatLapTime(lap.LapTime)} · {Garage61Driver(result, path)} · {lap.TrackName}");
                }
                WarnIfTrackMismatch();
            }), TaskScheduler.Default);
        }

        private static string Garage61Driver(Garage61Csv.Result result, string path) =>
            result.Driver.Length > 0 ? result.Driver : Path.GetFileNameWithoutExtension(path);

        private static ReferenceLap MakeGarage61Reference(Garage61Csv.Result result, string path, bool autoPicked) =>
            new ReferenceLap(result.Lap, ReferenceKind.Garage61,
                "G61 " + Garage61Driver(result, path) + (autoPicked ? " (auto)" : ""), autoPicked);

        /// <summary>Makes a loaded Garage 61 lap the reference and remembers it for the next start.</summary>
        private void ApplyGarage61(Garage61Csv.Result result, string path, bool autoPicked)
        {
            _reference = MakeGarage61Reference(result, path, autoPicked);
            Settings.Garage61Reference = path;
            Settings.Garage61ReferenceAutoPicked = autoPicked;
            Settings.Save();
            _tray?.Refresh();
        }

        /// <summary>Picking another reference means the Garage 61 lap shouldn't come back on restart.</summary>
        private void ForgetGarage61Reference()
        {
            if (string.IsNullOrEmpty(Settings.Garage61Reference)) return;
            Settings.Garage61Reference = null;
            Settings.Save();
        }

        public void UseBestLap()
        {
            var best = _best;
            var s = _session;
            var now = _tires;
            if (best == null && s != null) best = _best = LapStore.Load(s.ComboKey, now == TireType.Wet);

            // An .ibt or saved lap found in the laps folder counts as yours too.
            var found = _folderBest;
            if (found != null && s != null && found.Lap.ComboKey == s.ComboKey
                && Tires.Match(found.Lap.Tires, now) && (best == null || found.Lap.LapTime < best.LapTime))
            {
                _reference = _userReference = found;
                _tray?.Refresh();
                return;
            }
            if (best == null)
            {
                _tray?.Notify("No personal best yet", now == TireType.Wet
                    ? "Drive a clean lap for this track/car on wet tires first."
                    : "Drive a clean lap for this track/car first.");
                return;
            }
            _reference = _userReference = new ReferenceLap(best, ReferenceKind.PersonalBest, PbLabel);
            _tray?.Refresh();
        }

        public void UseLastLap()
        {
            var last = _last;
            if (last == null)
            {
                _tray?.Notify("No completed lap yet", "Finish a lap first.");
                return;
            }
            string label = $"Last lap L{last.LapNumber}" + (last.IsValid ? "" : " (invalid)");
            _reference = _userReference = new ReferenceLap(last, ReferenceKind.LastLap, label);
            _tray?.Refresh();
        }

        public void ToggleOverlayUnlocked() => _overlay?.SetUnlocked(!_overlay.IsUnlocked);

        public void ToggleOverlayVisible() => _overlay?.ToggleVisible();

        public void SetUseMph(bool mph)
        {
            Settings.SpeedUnit = mph ? "mph" : "kmh";
            Settings.Save();
        }

        /// <summary>Speed chart visibility for the current car (or the default when no car is loaded).</summary>
        public bool ShowSpeedChart => Settings.GetShowSpeedChart(_session?.CarPath);

        public void SetShowSpeedChart(bool show)
        {
            Settings.SetShowSpeedChart(_session?.CarPath, show);
            Settings.Save();
        }

        public void SetPinnableWindow(bool pinnable)
        {
            Settings.PinnableWindow = pinnable;
            Settings.Save();
            _overlay?.ApplyPinnableStyle();
            _pedalSign?.ApplyPinnableStyle();
            _lineRadar?.ApplyPinnableStyle();
        }

        public void SetShowLineRadar(bool show)
        {
            Settings.ShowLineRadar = show;
            Settings.Save();
            RefreshLineRadar();
        }

        public void SetFillReferenceTraces(bool fill)
        {
            Settings.FillReferenceTraces = fill;
            Settings.Save();
        }

        public void SetOffTrackInvalidates(bool value)
        {
            Settings.OffTrackInvalidatesLap = value;
            _recorder.OffTrackInvalidates = value;
            Settings.Save();
        }

        /// <summary>
        /// Opens Garage 61's lap search in the default browser, filtered to the current track/car
        /// while iRacing is in a session.
        /// </summary>
        public void OpenGarage61Search()
        {
            var session = _connected && !_demoMode ? _session : null;
            var url = Garage61Links.SearchUrl(session, Settings, out bool filtered);
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _tray?.Notify("Couldn't open browser", ex.Message);
                return;
            }
            if (!filtered && Garage61Links.InSession(session))
            {
                _tray?.Notify("Garage 61 doesn't know this combo yet",
                    "Pick this track and car in the search, copy the address bar, then choose \"Save Garage 61 link\" in the tray menu.");
            }
        }

        /// <summary>Searches YouTube in the default browser for a guide to the current track and car.</summary>
        public void OpenTrackGuideSearch()
        {
            var url = TrackGuides.SearchUrl(_connected && !_demoMode ? _session : null);
            if (url == null) return; // the menu item is off then
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _tray?.Notify("Couldn't open browser", ex.Message);
            }
        }

        /// <summary>Remembers the Garage 61 IDs from a filtered search URL on the clipboard for this track/car.</summary>
        public void SaveGarage61LinkFromClipboard()
        {
            var session = _connected && !_demoMode ? _session : null;
            string? text = null;
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsText()) text = System.Windows.Forms.Clipboard.GetText();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Clipboard: " + ex.Message);
            }

            if (!Garage61Links.TryLearn(text, session, Settings))
            {
                _tray?.Notify("No Garage 61 link on the clipboard",
                    "Copy the address of a Garage 61 lap search filtered to one track and one car, e.g. garage61.net/app/laps/396/8.");
                return;
            }
            Settings.Save();
            _tray?.Notify("Garage 61 link saved", $"The search now opens filtered for {session!.Describe()}.");
        }

        public void OpenLapsFolder()
        {
            try
            {
                Directory.CreateDirectory(LapsFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + LapsFolder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _tray?.Notify("Couldn't open the laps folder", ex.Message);
            }
        }

        public void OnTrayStateChanged()
        {
            RefreshPedalSign(); // unlocking can show the overlay by itself
            RefreshLineRadar();
            _tray?.Refresh();
        }

        public void Exit()
        {
            Dispose();
            Application.Current.Shutdown();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _closing.Cancel();
            _updateTimer?.Stop();
            _demoMode = false;
            _demo.Dispose();
            _live.Dispose();
            ClosePedalSign();
            CloseLineRadar();
            _overlay?.Close(); // saves a move that's still pending
            _tray?.Dispose();
            Settings.Save();
            LapStore.SaveUnsaved();
        }

        private void Ui(Action action)
        {
            if (!_disposed) _ui.BeginInvoke(action);
        }
    }
}
