using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Telementor.Tests
{
    /// <summary>A stand-in for Garage 61 on this computer: its token endpoint, the API calls the app uses, and the browser.</summary>
    internal sealed class FakeGarage61 : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private int _tokens;

        public FakeGarage61()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Site = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Site + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var context = await _listener.GetContextAsync();
                        try { Handle(context); }
                        catch (Exception ex) { Errors.Enqueue(ex.ToString()); context.Response.Abort(); }
                    }
                }
                catch (Exception) when (!_listener.IsListening) { }
            });
        }

        public string Site { get; }
        public ConcurrentQueue<string> Errors { get; } = new ConcurrentQueue<string>();
        public ConcurrentQueue<string> Requests { get; } = new ConcurrentQueue<string>();
        public Dictionary<string, string> Authorize { get; private set; } = new Dictionary<string, string>();
        public string AccessToken { get; private set; } = "";
        public string RefreshToken { get; private set; } = "";

        public string[] Permissions { get; set; } = { "driving_data" };
        public object[] Teams { get; set; } = { new { name = "Fast & Friends", slug = "fast" }, new { name = "Other", slug = "other" } };
        public Dictionary<string, List<object>> LapsBySetup { get; } = new Dictionary<string, List<object>> { ["1"] = new List<object>(), ["2"] = new List<object>() };
        /// <summary>Laps by drivers outside the teams, seen only while <see cref="Approved"/>.</summary>
        public Dictionary<string, List<object>> OutsideLapsBySetup { get; } = new Dictionary<string, List<object>> { ["1"] = new List<object>(), ["2"] = new List<object>() };
        /// <summary>The app may search all visible laps.</summary>
        public bool Approved { get; set; }
        /// <summary>Whether a search without a team works at all.</summary>
        public bool WideSearchWorks { get; set; } = true;
        public Dictionary<string, byte[]> Ghosts { get; } = new Dictionary<string, byte[]>();
        /// <summary>Answers for /laps/{id}.</summary>
        public Dictionary<string, object> Laps { get; } = new Dictionary<string, object>();
        public Dictionary<string, string> Csvs { get; } = new Dictionary<string, string>();
        public bool RefreshWorks { get; set; } = true;
        public int LimitNext { get; set; }
        public int ExpiresIn { get; set; } = 3600;
        /// <summary>What the "user" answers on the approval page.</summary>
        public string BrowserAnswer { get; set; } = "code=THE-CODE";

        public void Dispose() => _listener.Close();

        /// <summary>From now on the current access token is refused.</summary>
        public void ExpireAccessToken() => AccessToken = "expired-" + AccessToken;

        public int Count(string start) => Requests.Count(r => r.StartsWith(start, StringComparison.Ordinal));

        /// <summary>Acts as the browser: opens a spare connection, a forged callback, then the real one.</summary>
        public void OpenBrowser(string url)
        {
            Authorize = Parse(new Uri(url).Query.TrimStart('?'));
            _ = Task.Run(async () =>
            {
                try
                {
                    using var idle = new TcpClient();
                    await idle.ConnectAsync(IPAddress.Loopback, 47611);
                    using var http = new HttpClient();
                    var forged = await http.GetAsync(Authorize["redirect_uri"] + "?code=FORGED&state=wrong");
                    if (forged.StatusCode != HttpStatusCode.NotFound) Errors.Enqueue("forged callback: " + forged.StatusCode);
                    var real = await http.GetAsync($"{Authorize["redirect_uri"]}?{BrowserAnswer}&state={Uri.EscapeDataString(Authorize["state"])}");
                    if (real.StatusCode != HttpStatusCode.OK) Errors.Enqueue("callback: " + real.StatusCode);
                }
                catch (Exception ex)
                {
                    Errors.Enqueue("browser: " + ex);
                }
            });
        }

        public static object Lap(string id, double time, string driver, bool clean = true, bool offtrack = false, bool visible = true,
            double? wetness = null, int? compound = null, bool ghost = false) => new
        {
            id,
            lapTime = time,
            clean,
            offtrack,
            canViewTelemetry = visible,
            ghostAvailable = ghost,
            trackWetness = wetness,
            tireCompound = compound,
            driver = new { id = "id-" + driver, slug = driver, firstName = driver, lastName = "Driver" },
            car = new { id = 8, name = "Test Car", platform = "iracing", platform_id = "77" },
            track = new { id = 396, name = "Test Ring", variant = "GP", platform = "iracing", platform_id = "55" },
        };

        /// <summary>A lap at a steady 50 m/s round a circle, recorded at 60 Hz.</summary>
        public static string Csv(double seconds, double meters = 3000)
        {
            var sb = new StringBuilder("Speed,LapDistPct,Lat,Lon,Brake,Throttle,RPM,SteeringWheelAngle,Gear\n");
            int rows = (int)(seconds * 60);
            double degrees = meters / (2 * Math.PI) / 6371008.8 * 180 / Math.PI;
            for (int i = 0; i < rows; i++)
            {
                double p = (i + 0.5) / rows;
                sb.Append(string.Format(CultureInfo.InvariantCulture, "{0:0.###},{1:0.#######},{2:0.#########},{3:0.#########},0,1,5000,0,4\n",
                    meters / seconds, p, degrees * Math.Sin(2 * Math.PI * p), degrees * Math.Cos(2 * Math.PI * p)));
            }
            return sb.ToString();
        }

        private void Handle(HttpListenerContext c)
        {
            string path = c.Request.Url!.AbsolutePath;
            Requests.Enqueue(path + c.Request.Url.Query);
            if (path == "/api/oauth/token")
            {
                using var reader = new System.IO.StreamReader(c.Request.InputStream);
                var form = Parse(reader.ReadToEnd());
                bool ok;
                if (form["grant_type"] == "refresh_token")
                {
                    ok = RefreshWorks && form["refresh_token"] == RefreshToken;
                }
                else
                {
                    string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"])))
                        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    ok = form["code"] == "THE-CODE" && challenge == Authorize["code_challenge"] && form["redirect_uri"] == Authorize["redirect_uri"];
                }
                if (form["client_id"] != Authorize["client_id"] || form.ContainsKey("client_secret")) ok = false;
                if (!ok) { Reply(c, 401, new { error = "invalid_grant" }); return; }
                int n = ++_tokens;
                AccessToken = "ACCESS-SECRET-" + n;
                RefreshToken = "REFRESH-SECRET-" + n;
                Reply(c, 200, new { access_token = AccessToken, refresh_token = RefreshToken, expires_in = ExpiresIn, token_type = "bearer" });
                return;
            }

            if (c.Request.Headers["Authorization"] != "Bearer " + AccessToken) { Reply(c, 401, new { message = "bad token", trace = "t" }); return; }
            if (LimitNext > 0)
            {
                LimitNext--;
                c.Response.AddHeader("Retry-After", "1");
                Reply(c, 429, new { message = "slow down", trace = "t" });
                return;
            }

            var query = Parse(c.Request.Url.Query.TrimStart('?'));
            const string laps = "/api/v1/laps/";
            if (path == "/api/v1/me")
                Reply(c, 200, new { id = "id-Me", slug = "me", firstName = "Me", lastName = "Driver", subscriptionPlan = "free", apiPermissions = Permissions, teams = Teams });
            else if (path == "/api/v1/tracks")
                Reply(c, 200, new { total = 2, items = new object[] {
                    new { id = 1, name = "Decoy", variant = "", platform = "other", platform_id = "55" },
                    new { id = 396, name = "Test Ring", variant = "GP", platform = "iracing", platform_id = "55" } } });
            else if (path == "/api/v1/cars")
                Reply(c, 200, new { total = 1, items = new object[] { new { id = 8, name = "Test Car", platform = "iracing", platform_id = "77" } } });
            else if (path == "/api/v1/laps")
            {
                string setup = query["sessionSetupTypes"];
                bool wide = !query.TryGetValue("teams", out var team);
                if (wide && !WideSearchWorks) { Reply(c, 500, new { message = "too much", trace = "t" }); return; }
                var items = wide || team == "fast" ? LapsBySetup[setup] : new List<object>();
                if (wide && Approved) items = OutsideLapsBySetup[setup].Concat(items).ToList();
                items = items.Where(l => InRange(l, "trackWetness", query, "ConditionsTrackWetness") && InRange(l, "lapTime", query, "LapTime")).ToList();
                Reply(c, 200, new { total = items.Count, items = items.Skip(int.Parse(query["offset"])).Take(int.Parse(query["limit"])) });
            }
            else if (path.StartsWith(laps, StringComparison.Ordinal) && Laps.TryGetValue(path.Substring(laps.Length), out var one))
                Reply(c, 200, one);
            else if (path.StartsWith(laps, StringComparison.Ordinal) && path.EndsWith("/csv", StringComparison.Ordinal)
                && Csvs.TryGetValue(path.Substring(laps.Length, path.Length - laps.Length - 4), out var csv))
                Write(c, 200, "text/csv", Encoding.UTF8.GetBytes(csv));
            else if (path.StartsWith(laps, StringComparison.Ordinal) && path.EndsWith("/ghost.bin", StringComparison.Ordinal)
                && Ghosts.TryGetValue(path.Substring(laps.Length, path.Length - laps.Length - 10), out var ghost))
                Write(c, 200, "application/octet-stream", ghost);
            else
                Reply(c, 403, new { message = "not visible", trace = "t" });
        }

        private static bool InRange(object lap, string property, Dictionary<string, string> query, string filter)
        {
            var value = (double?)lap.GetType().GetProperty(property)!.GetValue(lap);
            return (!query.TryGetValue("min" + filter, out var min) || value >= double.Parse(min, CultureInfo.InvariantCulture))
                && (!query.TryGetValue("max" + filter, out var max) || value <= double.Parse(max, CultureInfo.InvariantCulture));
        }

        private static void Reply(HttpListenerContext c, int status, object body) =>
            Write(c, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(body));

        private static void Write(HttpListenerContext c, int status, string type, byte[] body)
        {
            c.Response.StatusCode = status;
            c.Response.ContentType = type;
            c.Response.ContentLength64 = body.Length;
            c.Response.OutputStream.Write(body);
            c.Response.Close();
        }

        private static Dictionary<string, string> Parse(string query) => query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
    }
}
