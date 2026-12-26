using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Telementor.Garage61;
using Telementor.Laps;
using Telementor.Telemetry;
using Xunit;

namespace Telementor.Tests
{
    public sealed class Garage61Tests : IDisposable
    {
        private readonly FakeGarage61 _site = new FakeGarage61();
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "telementor-test-" + Guid.NewGuid().ToString("N"));
        private readonly G61Team _team = new G61Team { Name = "Fast & Friends", Slug = "fast" };

        private string LoginFile => Path.Combine(_folder, "login.dat");
        private string LapsFolder => Path.Combine(_folder, "garage61");

        public void Dispose()
        {
            _site.Dispose();
            if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
            Assert.Empty(_site.Errors);
        }

        private static SessionInfo Session(string? fixedSetup, string length = "3.00 km", string kind = "Race") => SessionInfo.Parse(
            "---\nWeekendInfo:\n TrackName: test\n TrackID: 55\n TrackLength: " + length + "\n TrackDisplayName: Test Ring\n TrackConfigName: GP\n EventType: " + kind + "\n"
            + " WeekendOptions:\n  NumStarters: 0\n" + (fixedSetup != null ? "  IsFixedSetup: " + fixedSetup + "\n" : "")
            + "DriverInfo:\n DriverCarIdx: 0\n DriverTires:\n - TireIndex: 0\n   TireCompoundType: \"Hard\"\n - TireIndex: 1\n   TireCompoundType: \"Wet\"\n Drivers:\n - CarIdx: 0\n   CarPath: testcar\n   CarID: 77\n   CarScreenName: Test Car\n...\n");

        private async Task<Garage61Client> LoggedInAsync()
        {
            var client = new Garage61Client(LoginFile, _site.Site);
            await client.LogInAsync(_site.OpenBrowser, CancellationToken.None);
            return client;
        }

        private Task<TeamLaps.Result> FindAsync(Garage61Client client, SessionInfo session, TireType now = TireType.Unknown,
            bool team = true, bool everyone = false) =>
            TeamLaps.FindFastestAsync(client, session, team ? _team : null, everyone, 396, 8, now, LapsFolder, CancellationToken.None);

        [Theory]
        [InlineData("1", true)]
        [InlineData("0", false)]
        [InlineData(null, null)]
        public void Reads_the_setup_type_from_the_session(string? value, bool? expected) =>
            Assert.Equal(expected, Session(value).FixedSetup);

        [Fact]
        public async Task Logs_in_and_keeps_the_login_encrypted()
        {
            var client = await LoggedInAsync();
            Assert.Equal("Me Driver", client.Account!.Name);
            Assert.Equal("01MAK28P4CHRMCBY51K2P2AQGH", _site.Authorize["client_id"]);
            Assert.Equal("http://127.0.0.1:47611/callback", _site.Authorize["redirect_uri"]);
            Assert.Equal("driving_data", _site.Authorize["scope"]);
            Assert.Equal("S256", _site.Authorize["code_challenge_method"]);

            string saved = Encoding.Latin1.GetString(File.ReadAllBytes(LoginFile));
            Assert.DoesNotContain("SECRET", saved);
            Assert.DoesNotContain("Driver", saved);

            var restarted = new Garage61Client(LoginFile, _site.Site);
            Assert.Equal(2, restarted.Account!.Teams!.Length);
            await restarted.RefreshAccountAsync(CancellationToken.None);

            restarted.LogOut();
            Assert.Null(restarted.Account);
            Assert.False(File.Exists(LoginFile));
            Assert.Null(new Garage61Client(LoginFile, _site.Site).Account);
        }

        [Fact]
        public async Task A_refused_login_saves_nothing()
        {
            _site.BrowserAnswer = "error=access_denied";
            var ex = await Assert.ThrowsAsync<Garage61Exception>(LoggedInAsync);
            Assert.Contains("approved", ex.Message);

            _site.BrowserAnswer = "code=THE-CODE";
            _site.Permissions = Array.Empty<string>();
            ex = await Assert.ThrowsAsync<Garage61Exception>(LoggedInAsync);
            Assert.Contains("permission", ex.Message);
            Assert.False(File.Exists(LoginFile));
        }

        [Fact]
        public async Task A_canceled_login_frees_the_port()
        {
            using var cancel = new CancellationTokenSource();
            var client = new Garage61Client(LoginFile, _site.Site);
            var login = client.LogInAsync(_ => { }, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
            await LoggedInAsync();
        }

        [Fact]
        public async Task Renews_the_login_once_for_requests_at_the_same_time()
        {
            var client = await LoggedInAsync();
            _site.ExpireAccessToken();
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.RefreshAccountAsync(CancellationToken.None)));
            Assert.Equal(2, _site.Count("/api/oauth/token")); // the login and one renewal

            // The renewed login is the one that was saved.
            await new Garage61Client(LoginFile, _site.Site).RefreshAccountAsync(CancellationToken.None);
            Assert.Equal(2, _site.Count("/api/oauth/token"));
        }

        [Fact]
        public async Task A_withdrawn_login_is_forgotten()
        {
            var client = await LoggedInAsync();
            _site.ExpireAccessToken();
            _site.RefreshWorks = false;
            var ex = await Assert.ThrowsAsync<Garage61Exception>(() => client.RefreshAccountAsync(CancellationToken.None));
            Assert.Contains("Log in again", ex.Message);
            Assert.Null(client.Account);
            Assert.False(File.Exists(LoginFile));
        }

        [Fact]
        public async Task Waits_when_told_to_and_keeps_the_login_when_offline()
        {
            var client = await LoggedInAsync();
            _site.LimitNext = 1;
            await client.RefreshAccountAsync(CancellationToken.None);

            _site.Dispose();
            var ex = await Assert.ThrowsAsync<Garage61Exception>(() => client.RefreshAccountAsync(CancellationToken.None));
            Assert.Contains("Can't reach", ex.Message);
            Assert.NotNull(client.Account);
            Assert.True(File.Exists(LoginFile));
        }

        [Fact]
        public async Task Finds_ids_by_the_iRacing_ones()
        {
            var client = await LoggedInAsync();
            Assert.Equal((396L, 8L), await client.FindIdsAsync("55", "77", CancellationToken.None));
            Assert.Equal((null, 8L), await client.FindIdsAsync("56", "77", CancellationToken.None));
        }

        [Fact]
        public async Task Picks_the_fastest_usable_teammate_lap_of_the_right_setup_type()
        {
            _site.LapsBySetup["2"].AddRange(new[]
            {
                FakeGarage61.Lap("mine", 55, "Me"),
                FakeGarage61.Lap("hidden", 56, "Hidden", visible: false),
                FakeGarage61.Lap("dirty", 57, "Dirty", clean: false),
                FakeGarage61.Lap("offtrack", 57.5, "Off", offtrack: true),
                FakeGarage61.Lap("slow", 61, "Slow"),
                FakeGarage61.Lap("refused", 58, "Refused"),
                FakeGarage61.Lap("othertrack", 58.5, "Elsewhere"),
                FakeGarage61.Lap("good", 60, "Good - Fast/"),
            });
            _site.LapsBySetup["1"].Add(FakeGarage61.Lap("open", 50, "Open"));
            _site.Csvs["othertrack"] = FakeGarage61.Csv(58.5, meters: 4000);
            _site.Csvs["good"] = FakeGarage61.Csv(60);
            _site.Csvs["open"] = FakeGarage61.Csv(50);

            var client = await LoggedInAsync();
            var found = await FindAsync(client, Session("1"));
            Assert.Equal("good", found.Lap.Id);
            Assert.Equal(4, found.Usable);
            Assert.Equal(60, found.Loaded.Lap.LapTime, 3);
            Assert.InRange(found.Loaded.Lap.TrackLengthMeters, 2970, 3030);
            Assert.Equal("Test Ring (GP)", found.Loaded.Lap.TrackName);

            string search = _site.Requests.Single(r => r.StartsWith("/api/v1/laps?", StringComparison.Ordinal));
            foreach (var part in new[] { "tracks=396", "cars=8", "teams=fast", "age=-1", "sessionSetupTypes=2", "group=driver" })
                Assert.Contains(part, search);

            // The second time the file is reused.
            await FindAsync(client, Session("1"));
            Assert.Equal(1, _site.Count("/api/v1/laps/good/csv"));

            Assert.Equal("open", (await FindAsync(client, Session("0"))).Lap.Id);
        }

        [Fact]
        public async Task Looks_beyond_the_team_only_as_far_as_Garage_61_allows()
        {
            _site.LapsBySetup["2"].Add(FakeGarage61.Lap("mate", 60, "Mate"));
            _site.OutsideLapsBySetup["2"].AddRange(new[]
            {
                FakeGarage61.Lap("slower", 62, "Slower"),
                FakeGarage61.Lap("hidden", 50, "Hidden", visible: false),
                FakeGarage61.Lap("quick", 58, "Quick"),
            });
            foreach (var (id, time) in new[] { ("mate", 60.0), ("quick", 58.0) }) _site.Csvs[id] = FakeGarage61.Csv(time);
            var client = await LoggedInAsync();

            var found = await FindAsync(client, Session("1"), everyone: true);
            Assert.Equal(("mate", true), (found.Lap.Id, found.FromTeam));
            Assert.Equal("mate", (await FindAsync(client, Session("1"), team: false, everyone: true)).Lap.Id);

            _site.Approved = true;
            found = await FindAsync(client, Session("1"), everyone: true);
            Assert.Equal(("quick", false), (found.Lap.Id, found.FromTeam));
            string wide = _site.Requests.Last(r => r.StartsWith("/api/v1/laps?", StringComparison.Ordinal));
            Assert.Contains("maxLapTime=60", wide);
            Assert.DoesNotContain("teams=", wide);
            Assert.Equal("quick", (await FindAsync(client, Session("1"), team: false, everyone: true)).Lap.Id);
            Assert.Equal("mate", (await FindAsync(client, Session("1"))).Lap.Id); // turned off

            _site.WideSearchWorks = false;
            Assert.Equal("mate", (await FindAsync(client, Session("1"), everyone: true)).Lap.Id);
            await Assert.ThrowsAsync<Garage61Exception>(() => FindAsync(client, Session("1"), team: false, everyone: true));
        }

        [Fact]
        public async Task Uses_the_team_lap_when_the_fastest_ones_do_not_load()
        {
            _site.LapsBySetup["2"].Add(FakeGarage61.Lap("mate", 60, "Mate"));
            _site.Csvs["mate"] = FakeGarage61.Csv(60);
            _site.OutsideLapsBySetup["2"].AddRange(Enumerable.Range(0, 8).Select(i => FakeGarage61.Lap("broken" + i, 50 + i, "D" + i)));
            _site.Approved = true;
            var found = await FindAsync(await LoggedInAsync(), Session("1"), everyone: true);
            Assert.Equal(("mate", true), (found.Lap.Id, found.FromTeam));
        }

        [Fact]
        public async Task Finds_the_fastest_of_very_many_drivers()
        {
            // The fastest is far beyond the pages the app would read one by one.
            _site.OutsideLapsBySetup["2"].AddRange(Enumerable.Range(0, 7000).Select(i => FakeGarage61.Lap("lap" + i, 70 + i % 1000 * 0.01, "D" + i)));
            _site.OutsideLapsBySetup["2"].Add(FakeGarage61.Lap("quick", 58, "Quick"));
            _site.Csvs["quick"] = FakeGarage61.Csv(58);
            _site.Approved = true;
            Assert.Equal("quick", (await FindAsync(await LoggedInAsync(), Session("1"), team: false, everyone: true)).Lap.Id);
            Assert.Equal(2, _site.Count("/api/v1/laps?"));
        }

        [Theory]
        [InlineData("Test", true)]
        [InlineData("Time Trial", true)]
        [InlineData("Time Attack", true)]
        [InlineData("Race", false)]
        [InlineData("Practice", false)]
        public void Knows_which_sessions_show_a_ghost(string kind, bool shows)
        {
            Assert.Equal(shows, Session("1", kind: kind).ShowsGhost);
            Assert.Equal(shows, SessionInfo.Parse($"---\nSessionInfo:\n Sessions:\n - SessionNum: 0\n   SessionType: {kind}\n").ShowsGhost);
        }

        [Fact]
        public async Task Saves_the_ghost_in_iRacings_folder_for_the_track()
        {
            _site.Ghosts["good"] = new byte[] { 1, 2, 3 };
            var client = await LoggedInAsync();
            string lapFiles = Path.Combine(_folder, "iRacing", "lapfiles");
            var lap = new G61Lap { Id = "good", LapTime = 83.456, Driver = new G61Driver { FirstName = "Good/", LastName = "Driver" } };

            // Never makes up an iRacing folder.
            await Assert.ThrowsAsync<Garage61Exception>(() => GhostLaps.SaveAsync(client, lap, Session("1"), lapFiles, CancellationToken.None));

            Directory.CreateDirectory(Path.Combine(_folder, "iRacing"));
            var (path, isNew) = await GhostLaps.SaveAsync(client, lap, Session("1"), lapFiles, CancellationToken.None);
            Assert.True(isNew);
            Assert.Equal(Path.Combine(lapFiles, "test", "Telementor 01.23.456 Good_ Driver_testcar.blap"), path);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));

            Assert.False((await GhostLaps.SaveAsync(client, lap, Session("1"), lapFiles, CancellationToken.None)).IsNew);
            Assert.Equal(1, _site.Count("/api/v1/laps/good/ghost.bin"));

            string existing = Path.Combine(lapFiles, "Okayama_Full");
            Directory.CreateDirectory(existing);
            Assert.Equal(existing, GhostLaps.FolderFor(lapFiles, "okayama full"));
            Assert.Equal(Path.Combine(lapFiles, "okayama short"), GhostLaps.FolderFor(lapFiles, "okayama short"));
            Assert.Equal(Path.Combine(lapFiles, "unknown"), GhostLaps.FolderFor(lapFiles, ".."));
        }

        [Fact]
        public async Task Joining_a_test_session_saves_the_ghost_and_a_race_does_not()
        {
            _site.LapsBySetup["2"].Add(FakeGarage61.Lap("good", 60, "Good", ghost: true));
            _site.Csvs["good"] = FakeGarage61.Csv(60);
            var client = await LoggedInAsync();
            var settings = Settings.Load(Path.Combine(_folder, "settings.json"));
            settings.LapsFolder = Path.Combine(_folder, "laps");
            settings.AutoPickGarage61 = false;
            string lapFiles = Path.Combine(_folder, "iRacing", "lapfiles");
            Directory.CreateDirectory(lapFiles);

            await OnUiThread(async () =>
            {
                var app = new AppController(Dispatcher.CurrentDispatcher, settings, client, LapsFolder, lapFiles);
                using var tray = new TrayIcon(app);
                Private("_tray").SetValue(app, tray);
                Private("_connected").SetValue(app, true);

                Private("_session").SetValue(app, Session("1"));
                await RunAsync(app, userAsked: false);
                Assert.Equal("G61 Good Driver (fixed)", app.Reference!.Label); // without a team chosen
                Assert.Null(app.GhostFile);
                Assert.Equal(0, _site.Count("/api/v1/laps/good/ghost.bin"));

                // A ghost that can't be had leaves the reference alone.
                Private("_session").SetValue(app, Session("1", kind: "Test"));
                await RunAsync(app, userAsked: true);
                Assert.NotNull(app.Reference);
                Assert.Null(app.GhostFile);

                _site.Ghosts["good"] = new byte[] { 1, 2, 3 };
                await RunAsync(app, userAsked: false); // the reference is this lap already
                Assert.True(File.Exists(app.GhostFile));
                app.Dispose();
            });
        }

        [Fact]
        public async Task Searches_for_laps_on_the_same_tires()
        {
            _site.LapsBySetup["1"].AddRange(new[]
            {
                FakeGarage61.Lap("dry", 50, "A", wetness: 0, compound: 0),
                FakeGarage61.Lap("damp", 55, "A", wetness: 20, compound: 0),
                FakeGarage61.Lap("wet", 60, "A", wetness: 80, compound: 1),
            });
            foreach (var (id, time) in new[] { ("dry", 50.0), ("damp", 55.0), ("wet", 60.0) }) _site.Csvs[id] = FakeGarage61.Csv(time);
            var client = await LoggedInAsync();

            var found = await FindAsync(client, Session("0"), TireType.Wet);
            Assert.Equal("wet", found.Lap.Id);
            Assert.Equal(TireType.Wet, found.Loaded.Lap.Tires);
            Assert.Contains("group=none", _site.Requests.Last(r => r.StartsWith("/api/v1/laps?", StringComparison.Ordinal)));
            Assert.Equal("dry", (await FindAsync(client, Session("0"), TireType.Dry)).Lap.Id);

            _site.LapsBySetup["1"].RemoveAt(2);
            var ex = await Assert.ThrowsAsync<Garage61Exception>(() => FindAsync(client, Session("0"), TireType.Wet));
            Assert.Contains("on wet tires", ex.Message);
        }

        [Fact]
        public async Task Picks_downloaded_laps_by_the_tires_Garage_61_has_for_them()
        {
            Directory.CreateDirectory(LapsFolder);
            string Export(string id, string time, double seconds)
            {
                string path = Path.Combine(LapsFolder, $"Garage 61 - A - Test Car - Test Ring (GP) - {time} - {id}.csv");
                File.WriteAllText(path, FakeGarage61.Csv(seconds));
                return path;
            }
            Export("DRY", "00.50.000", 50);
            string wetFile = Export("WET (1)", "01.00.000", 60), hiddenFile = Export("HIDDEN", "00.55.000", 55);
            _site.Laps["DRY"] = FakeGarage61.Lap("DRY", 50, "A", compound: 0);
            _site.Laps["WET"] = FakeGarage61.Lap("WET", 60, "A", compound: 1);

            var tires = new Garage61Tires(await LoggedInAsync());
            var folders = new[] { new Garage61AutoPick.SearchFolder(LapsFolder, true) };
            double Pick(TireType now) => Garage61AutoPick.FindFastest(folders, Session("0"), now, tires.LookUp).Pick!.Result.Lap.LapTime;

            Assert.Equal(60, Pick(TireType.Wet), 3);
            Assert.Equal(1, _site.Count("/api/v1/laps/WET"));
            File.Delete(wetFile);
            Assert.Equal(55, Pick(TireType.Wet), 3); // unknown tires are the last resort on wets
            File.Delete(hiddenFile);
            var none = Garage61AutoPick.FindFastest(folders, Session("0"), TireType.Wet, tires.LookUp);
            Assert.Null(none.Pick);
            Assert.Equal(1, none.OtherTires);
            Assert.Equal(50, Pick(TireType.Dry), 3);
            Assert.Equal(1, _site.Count("/api/v1/laps/DRY")); // remembered
        }

        [Fact]
        public async Task Joining_a_session_loads_the_team_lap_and_follows_the_tires()
        {
            _site.LapsBySetup["2"].Add(FakeGarage61.Lap("dry", 60, "Dry", wetness: 0, compound: 0));
            _site.LapsBySetup["2"].Add(FakeGarage61.Lap("wet", 70, "Wet", wetness: 80, compound: 1));
            _site.Csvs["dry"] = FakeGarage61.Csv(60);
            _site.Csvs["wet"] = FakeGarage61.Csv(70);
            var client = await LoggedInAsync();
            var settings = Settings.Load(Path.Combine(_folder, "settings.json"));
            settings.LapsFolder = Path.Combine(_folder, "laps");
            settings.AutoPickGarage61 = false;
            settings.Garage61Team = "fast";

            await OnUiThread(async () =>
            {
                var app = new AppController(Dispatcher.CurrentDispatcher, settings, client, LapsFolder);
                async Task Settle()
                {
                    await Task.Delay(300);
                    for (int i = 0; app.TeamLapBusy; i++) { Assert.True(i < 200); await Task.Delay(50); }
                }
                static TelemetryFrame On(int? compound) => new TelemetryFrame { TireCompound = compound };

                Private("_connected").SetValue(app, true);
                Private("_session").SetValue(app, Session("1"));
                Private("_picksPending").SetValue(app, true);
                app.FollowTires(On(null), 100); // not known yet
                await Settle();
                Assert.Null(app.Reference);
                app.FollowTires(On(0), 101);
                await Settle();
                Assert.Equal("Dry tires · G61 Dry Driver (fixed)", app.Reference!.Description);

                app.FollowTires(On(1), 200);
                Assert.Null(app.Reference); // a dry lap is no use now
                await Settle();
                Assert.Equal("Wet tires · G61 Wet Driver (fixed)", app.Reference!.Description);

                // A lap chosen by hand survives the next session.
                var mine = new ReferenceLap(new LapData { LapTime = 90, ComboKey = Session("1").ComboKey }, ReferenceKind.LastLap, "Last lap");
                Private("_reference").SetValue(app, mine);
                Private("_userReference").SetValue(app, mine);
                Private("_picksPending").SetValue(app, true);
                app.FollowTires(On(1), 300);
                await Settle();
                Assert.Same(mine, app.Reference);
                app.Dispose();
            });
        }

        /// <summary>Wet and dry bests are kept apart, and a slower wet lap still counts as one.</summary>
        [Fact]
        public async Task Keeps_a_personal_best_for_each_kind_of_tires()
        {
            var client = new Garage61Client(LoginFile, _site.Site);
            var settings = Settings.Load(Path.Combine(_folder, "settings.json"));
            settings.LapsFolder = Path.Combine(_folder, "laps");
            await OnUiThread(() =>
            {
                var app = new AppController(Dispatcher.CurrentDispatcher, settings, client, LapsFolder);
                Private("_session").SetValue(app, Session("1"));
                var done = typeof(AppController).GetMethod("OnLapCompleted", BindingFlags.NonPublic | BindingFlags.Instance)!;
                void Drive(double time, int compound)
                {
                    Private("_tires").SetValue(app, compound == 1 ? TireType.Wet : TireType.Dry);
                    typeof(AppController).GetMethod("UseOwnBest", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(app, new object[] { Session("1"), false });
                    done.Invoke(app, new object[] { new LapData { LapTime = time, IsValid = true, TireCompound = compound } });
                }
                Drive(60, 0);
                Drive(70, 1);
                Assert.Equal(70, app.Reference!.Lap.LapTime);
                Drive(65, 0);
                Assert.Equal(60, app.Reference!.Lap.LapTime);
                Assert.Equal(60, LapStore.Load("55_testcar", wet: false)!.LapTime);
                var wet = LapStore.Load("55_testcar", wet: true)!;
                Assert.Equal((70, TireType.Wet), (wet.LapTime, wet.Tires));
                app.Dispose();
                return Task.CompletedTask;
            });
        }
        [Fact]
        public async Task Never_falls_back_when_nothing_fits()
        {
            _site.LapsBySetup["1"].Add(FakeGarage61.Lap("open", 50, "Open"));
            _site.Csvs["open"] = FakeGarage61.Csv(50);
            var client = await LoggedInAsync();

            var ex = await Assert.ThrowsAsync<Garage61Exception>(() => FindAsync(client, Session("1")));
            Assert.Contains("fixed setup", ex.Message);

            ex = await Assert.ThrowsAsync<Garage61Exception>(() => FindAsync(client, Session(null)));
            Assert.Contains("fixed or open", ex.Message);
            Assert.Equal(1, _site.Count("/api/v1/laps?"));
            Assert.Equal(0, _site.Count("/api/v1/laps/"));
        }

        [Fact]
        public async Task The_tray_command_loads_the_team_lap_and_failures_keep_the_reference()
        {
            _site.LapsBySetup["2"].Add(FakeGarage61.Lap("good", 60, "Good"));
            _site.Csvs["good"] = FakeGarage61.Csv(60);
            var client = await LoggedInAsync();

            var settings = Settings.Load(Path.Combine(_folder, "settings.json"));
            settings.LapsFolder = Path.Combine(_folder, "laps");
            settings.AutoPickGarage61 = false;
            settings.Garage61Everyone = false;

            await OnUiThread(async () =>
            {
                var app = new AppController(Dispatcher.CurrentDispatcher, settings, client, LapsFolder);
                using var tray = new TrayIcon(app);
                Private("_tray").SetValue(app, tray);
                var teams = (System.Windows.Forms.ToolStripMenuItem)typeof(TrayIcon)
                    .GetField("_teams", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tray)!;
                Assert.Equal(2, teams.DropDownItems.Count);

                Private("_connected").SetValue(app, true);
                Private("_session").SetValue(app, Session("1"));

                await RunAsync(app); // no team chosen yet
                Assert.Null(app.Reference);

                teams.DropDownItems[0].PerformClick();
                Assert.Equal("fast", app.Settings.Garage61Team);
                Assert.True(((System.Windows.Forms.ToolStripMenuItem)teams.DropDownItems[0]).Checked);

                await RunAsync(app);
                Assert.Equal("G61 Good Driver (fixed)", app.Reference!.Label);
                Assert.Equal(396, app.Settings.Garage61Tracks["55"]);
                Assert.Equal(8, app.Settings.Garage61Cars["77"]);

                var before = app.Reference;
                Private("_session").SetValue(app, Session("0")); // no open laps
                await RunAsync(app);
                Assert.Same(before, app.Reference);

                app.LogOutOfGarage61();
                Assert.Empty(teams.DropDownItems);
                await RunAsync(app);
                Assert.Same(before, app.Reference);
                app.Dispose();
            });

            string saved = File.ReadAllText(Path.Combine(_folder, "settings.json"));
            Assert.DoesNotContain("SECRET", saved);
            if (File.Exists(Log.FilePath)) Assert.DoesNotContain("SECRET", File.ReadAllText(Log.FilePath));
        }

        private static FieldInfo Private(string name) =>
            typeof(AppController).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static async Task RunAsync(AppController app, bool userAsked = true)
        {
            app.GetTeamLap(userAsked);
            for (int i = 0; app.TeamLapBusy; i++)
            {
                Assert.True(i < 200, "GetTeamLap didn't finish");
                await Task.Delay(50);
            }
        }

        /// <summary>An STA thread with a WPF dispatcher, like the app's UI thread. WPF allows one Application per process.</summary>
        private static readonly Lazy<Dispatcher> UiThread = new Lazy<Dispatcher>(() =>
        {
            var started = new TaskCompletionSource<Dispatcher>();
            var thread = new Thread(() =>
            {
                var ui = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }.Dispatcher;
                System.Windows.Forms.WindowsFormsSynchronizationContext.AutoInstall = false;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
                started.SetResult(ui);
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return started.Task.Result;
        });

        private static async Task OnUiThread(Func<Task> test)
        {
            string laps = LapStore.Folder; // the controller sets it for the whole process
            try { await await UiThread.Value.InvokeAsync(test); }
            finally { LapStore.Folder = laps; }
        }
    }
}