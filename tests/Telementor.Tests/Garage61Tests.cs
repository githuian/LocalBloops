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

        private static SessionInfo Session(string? fixedSetup, string length = "3.00 km") => SessionInfo.Parse(
            "---\nWeekendInfo:\n TrackName: test\n TrackID: 55\n TrackLength: " + length + "\n TrackDisplayName: Test Ring\n TrackConfigName: GP\n"
            + " WeekendOptions:\n  NumStarters: 0\n" + (fixedSetup != null ? "  IsFixedSetup: " + fixedSetup + "\n" : "")
            + "DriverInfo:\n DriverCarIdx: 0\n Drivers:\n - CarIdx: 0\n   CarPath: testcar\n   CarID: 77\n   CarScreenName: Test Car\n...\n");

        private async Task<Garage61Client> LoggedInAsync()
        {
            var client = new Garage61Client(LoginFile, _site.Site);
            await client.LogInAsync(_site.OpenBrowser, CancellationToken.None);
            return client;
        }

        private Task<TeamLaps.Result> FindAsync(Garage61Client client, SessionInfo session) =>
            TeamLaps.FindFastestAsync(client, session, _team, 396, 8, LapsFolder, CancellationToken.None);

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

        private static async Task RunAsync(AppController app)
        {
            app.GetTeamLap();
            for (int i = 0; app.TeamLapBusy; i++)
            {
                Assert.True(i < 200, "GetTeamLap didn't finish");
                await Task.Delay(50);
            }
        }

        /// <summary>Runs the test on an STA thread with a WPF dispatcher, like the app's UI thread.</summary>
        private static Task OnUiThread(Func<Task> test)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var ui = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }.Dispatcher;
                System.Windows.Forms.WindowsFormsSynchronizationContext.AutoInstall = false;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
                ui.BeginInvoke(new Action(async () =>
                {
                    try { await test(); done.SetResult(); }
                    catch (Exception ex) { done.SetException(ex); }
                    finally { ui.BeginInvokeShutdown(DispatcherPriority.Background); }
                }));
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return done.Task;
        }
    }
}
