using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Telementor.Garage61
{
    /// <summary>A Garage 61 problem, worded for the user.</summary>
    public sealed class Garage61Exception : Exception
    {
        public Garage61Exception(string message) : base(message) { }
    }

    /// <summary>
    /// Talks to Garage 61's API (https://garage61.net/api/v1) for the user who logged in. The login is OAuth2 in
    /// the user's own browser with PKCE and a callback on this computer, so the app never sees the password and
    /// needs no client secret. The tokens are kept encrypted for this Windows user, and are never logged.
    /// </summary>
    public sealed class Garage61Client
    {
        public const string DefaultSite = "https://garage61.net";
        /// <summary>Names the app to Garage 61. Public: it isn't a secret.</summary>
        public const string ClientId = "01MAK28P4CHRMCBY51K2P2AQGH";
        /// <summary>Has to match the redirect URL registered with Garage 61.</summary>
        private const int CallbackPort = 47611;
        public const string RedirectUrl = "http://127.0.0.1:47611/callback";
        private const string Permission = "driving_data";

        private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);
        private const int PageSize = 1000;
        private const int MaxPages = 5;

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Telementor Garage 61 login");
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        private readonly string _site;
        private readonly string _file;
        private readonly HttpClient _http;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _refreshing = new SemaphoreSlim(1, 1);
        private volatile SavedLogin? _login;
        private G61Track[]? _tracks;
        private G61Car[]? _cars;

        /// <param name="file">Where the encrypted login is kept.</param>
        public Garage61Client(string file, string site = DefaultSite)
        {
            _file = file;
            _site = site;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Telementor/" + AppVersion.Version);
            _login = ReadLogin();
        }

        /// <summary>Who is logged in, with their teams as last seen; null when nobody is.</summary>
        public G61Account? Account => _login?.Account;

        // ---- login ----

        /// <summary>Has the user log in and approve access in their browser. Replaces an earlier login.</summary>
        public async Task<G61Account> LogInAsync(Action<string> openBrowser, CancellationToken cancel)
        {
            string verifier = RandomText(48);
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = RandomText(24);

            var listener = new TcpListener(IPAddress.Loopback, CallbackPort) { ExclusiveAddressUse = true };
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                throw new Garage61Exception($"Telementor can't wait for the login on port {CallbackPort}: {ex.Message}");
            }

            Dictionary<string, string> answer;
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                try
                {
                    stop.CancelAfter(LoginTimeout);
                    var waiting = WaitForCallbackAsync(listener, state, stop.Token);
                    openBrowser($"{_site}/app/account/oauth?" + Query(
                        ("response_type", "code"), ("client_id", ClientId), ("redirect_uri", RedirectUrl),
                        ("scope", Permission), ("state", state),
                        ("code_challenge", challenge), ("code_challenge_method", "S256")));
                    answer = await waiting.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    throw new Garage61Exception("The login wasn't finished within 5 minutes.");
                }
                finally
                {
                    stop.Cancel();
                    listener.Stop();
                }
            }

            if (!answer.TryGetValue("code", out var code) || code.Length == 0)
            {
                answer.TryGetValue("error", out var error);
                if (error == "access_denied") throw new Garage61Exception("Access wasn't approved.");
                answer.TryGetValue("error_description", out var description);
                throw new Garage61Exception("Garage 61 refused the login: " + (description ?? error ?? "no reason given"));
            }

            var login = await RequestTokenAsync(null, cancel, ("grant_type", "authorization_code"), ("client_id", ClientId),
                ("code", code), ("redirect_uri", RedirectUrl), ("code_verifier", verifier)).ConfigureAwait(false);

            try
            {
                login.Account = Parse<G61Account>(await SendAsync("me", login.AccessToken, cancel).ConfigureAwait(false));
            }
            catch (UnauthorizedException)
            {
                throw new Garage61Exception("Garage 61 didn't accept the new login. Try again later.");
            }
            if (login.Account.ApiPermissions?.Contains(Permission) != true)
                throw new Garage61Exception("Garage 61 didn't give Telementor permission to read driving data.");

            lock (_gate)
            {
                _login = login;
                WriteLogin(login);
            }
            return login.Account;
        }

        /// <summary>Forgets the login on this computer.</summary>
        public void LogOut()
        {
            lock (_gate)
            {
                _login = null;
                File.Delete(_file);
            }
        }

        /// <summary>The browser may open spare connections and send nothing on them, so each is answered on its own.</summary>
        private static async Task<Dictionary<string, string>> WaitForCallbackAsync(TcpListener listener, string state, CancellationToken stop)
        {
            var answer = new TaskCompletionSource<Dictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var canceled = stop.Register(() => answer.TrySetCanceled(stop));
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var client = await listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                        _ = AnswerAsync(client, state, answer);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    answer.TrySetException(new Garage61Exception("Waiting for the login failed: " + ex.Message));
                }
            }, CancellationToken.None);
            return await answer.Task.ConfigureAwait(false);
        }

        private static async Task AnswerAsync(TcpClient client, string state, TaskCompletionSource<Dictionary<string, string>> answer)
        {
            try
            {
                using (client)
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    var stream = client.GetStream();
                    var buffer = new byte[16 * 1024];
                    int length = 0;
                    string request = "";
                    while (!request.Contains("\r\n\r\n") && length < buffer.Length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false);
                        if (read == 0) return;
                        length += read;
                        request = Encoding.ASCII.GetString(buffer, 0, length);
                    }

                    var parts = request.Split("\r\n")[0].Split(' ');
                    string target = parts.Length == 3 && parts[0] == "GET" ? parts[1] : "";
                    int mark = target.IndexOf('?');
                    var query = ParseQuery(mark >= 0 ? target.Substring(mark + 1) : "");
                    // Any program or page can call this address; only the one that knows our state is the login.
                    bool ours = mark >= 0 && target.Substring(0, mark) == "/callback"
                        && query.TryGetValue("state", out var got)
                        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(got), Encoding.UTF8.GetBytes(state));

                    byte[] text = Encoding.UTF8.GetBytes(ours
                        ? "Telementor has the answer from Garage 61. You can close this tab."
                        : "This isn't a Telementor login.");
                    byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\n"
                        + "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n"
                        + $"Content-Length: {text.Length}\r\nConnection: close\r\n\r\n");
                    try
                    {
                        await stream.WriteAsync(head, limit.Token).ConfigureAwait(false);
                        await stream.WriteAsync(text, limit.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (ours) answer.TrySetResult(query);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is OperationCanceledException)
            {
                // The browser went away or sent nothing.
            }
        }

        // ---- requests ----

        /// <summary>The account as Garage 61 has it now, with the user's current teams.</summary>
        public async Task<G61Account> RefreshAccountAsync(CancellationToken cancel)
        {
            var account = Parse<G61Account>(await GetAsync("me", cancel).ConfigureAwait(false));
            lock (_gate)
            {
                var login = _login;
                if (login != null)
                {
                    login.Account = account;
                    WriteLogin(login);
                }
            }
            return account;
        }

        /// <summary>Garage 61's own IDs for an iRacing track (with its layout) and car. Null when it doesn't have one.</summary>
        public async Task<(long? Track, long? Car)> FindIdsAsync(string iRacingTrackId, string iRacingCarId, CancellationToken cancel)
        {
            _tracks ??= Parse<G61List<G61Track>>(await GetAsync("tracks", cancel).ConfigureAwait(false)).Items ?? Array.Empty<G61Track>();
            _cars ??= Parse<G61List<G61Car>>(await GetAsync("cars", cancel).ConfigureAwait(false)).Items ?? Array.Empty<G61Car>();
            static bool Same(string? platform, string? id, string wanted) =>
                string.Equals(platform, "iracing", StringComparison.OrdinalIgnoreCase) && id == wanted;
            return (_tracks.FirstOrDefault(t => Same(t.Platform, t.PlatformId, iRacingTrackId))?.Id,
                _cars.FirstOrDefault(c => Same(c.Platform, c.PlatformId, iRacingCarId))?.Id);
        }

        /// <summary>
        /// Laps this season by drivers in the team, for one track, car and setup type. Normally each driver's best. The
        /// search can't ask for tires, and a driver's best is hardly ever on wets, so for those it returns every lap
        /// that wasn't on a completely dry track.
        /// </summary>
        public async Task<List<G61Lap>> FindTeamLapsAsync(long track, long car, string team, bool fixedSetup, bool wetTires,
            CancellationToken cancel)
        {
            var laps = new List<G61Lap>();
            for (int page = 0; page < MaxPages; page++)
            {
                var items = await FindLapsAsync(track, car, team, fixedSetup, wetTires, null, page * PageSize, cancel).ConfigureAwait(false);
                laps.AddRange(items);
                if (items.Length < PageSize) break;
            }
            return laps;
        }

        /// <summary>
        /// The same search among everyone whose laps Garage 61 lets this app show the user. Until Garage 61 approves
        /// the app for searching all visible laps, that's only the user and their teammates. It can be thousands of
        /// drivers in no known order, so each full page narrows the search to laps faster than the best good one so
        /// far. The slower laps may therefore be incomplete, but not the fastest.
        /// </summary>
        /// <param name="good">Whether a lap could be used. Not used to narrow the search on wet tires, where the fastest
        /// lap isn't always the best match.</param>
        /// <param name="maxLapTime">Only laps up to this time, in seconds; null for all.</param>
        public async Task<List<G61Lap>> FindVisibleLapsAsync(long track, long car, bool fixedSetup, bool wetTires, double? maxLapTime,
            Func<G61Lap, bool> good, CancellationToken cancel)
        {
            var laps = new List<G61Lap>();
            int offset = 0;
            for (int page = 0; page < MaxPages; page++)
            {
                var items = await FindLapsAsync(track, car, null, fixedSetup, wetTires, maxLapTime, offset, cancel).ConfigureAwait(false);
                laps.AddRange(items);
                if (items.Length < PageSize) break;
                double best = wetTires ? double.MaxValue : items.Where(good).Select(l => l.LapTime).DefaultIfEmpty(double.MaxValue).Min();
                if (best < (maxLapTime ?? double.MaxValue))
                {
                    maxLapTime = best;
                    offset = 0;
                }
                else
                {
                    offset += PageSize;
                }
            }
            return laps;
        }

        private async Task<G61Lap[]> FindLapsAsync(long track, long car, string? team, bool fixedSetup, bool wetTires, double? maxLapTime,
            int offset, CancellationToken cancel)
        {
            var query = new List<(string, string)>
            {
                ("tracks", track.ToString(CultureInfo.InvariantCulture)),
                ("cars", car.ToString(CultureInfo.InvariantCulture)),
                ("age", "-1"), // this season only
                ("sessionSetupTypes", fixedSetup ? "2" : "1"),
                ("lapTypes", "1"), // full laps
                ("group", wetTires ? "none" : "driver"),
                ("limit", PageSize.ToString(CultureInfo.InvariantCulture)),
                ("offset", offset.ToString(CultureInfo.InvariantCulture)),
            };
            if (team != null) query.Add(("teams", team));
            if (wetTires) query.Add(("minConditionsTrackWetness", "1"));
            if (maxLapTime is double max) query.Add(("maxLapTime", max.ToString("0.####", CultureInfo.InvariantCulture)));
            return Parse<G61List<G61Lap>>(await GetAsync("laps?" + Query(query.ToArray()), cancel).ConfigureAwait(false)).Items
                ?? Array.Empty<G61Lap>();
        }

        public async Task<G61Lap> GetLapAsync(string lapId, CancellationToken cancel) =>
            Parse<G61Lap>(await GetAsync($"laps/{Uri.EscapeDataString(lapId)}", cancel).ConfigureAwait(false));

        public Task<byte[]> DownloadLapCsvAsync(string lapId, CancellationToken cancel) =>
            GetAsync($"laps/{Uri.EscapeDataString(lapId)}/csv", cancel);

        /// <summary>The lap's iRacing ghost file, for laps with <see cref="G61Lap.GhostAvailable"/>.</summary>
        public Task<byte[]> DownloadGhostAsync(string lapId, CancellationToken cancel) =>
            GetAsync($"laps/{Uri.EscapeDataString(lapId)}/ghost.bin", cancel);

        private async Task<byte[]> GetAsync(string path, CancellationToken cancel)
        {
            string token = await GetTokenAsync(null, cancel).ConfigureAwait(false);
            try
            {
                return await SendAsync(path, token, cancel).ConfigureAwait(false);
            }
            catch (UnauthorizedException)
            {
                // Expired early or withdrawn: a new token tells which.
                token = await GetTokenAsync(token, cancel).ConfigureAwait(false);
                try
                {
                    return await SendAsync(path, token, cancel).ConfigureAwait(false);
                }
                catch (UnauthorizedException)
                {
                    throw new Garage61Exception("Garage 61 didn't accept the login. Log out and in again from the tray menu.");
                }
            }
        }

        private sealed class UnauthorizedException : Exception { }

        private async Task<byte[]> SendAsync(string path, string token, CancellationToken cancel)
        {
            for (int attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{_site}/api/v1/{path}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var (status, body, wait) = await ExchangeAsync(request, cancel).ConfigureAwait(false);
                if ((int)status >= 200 && (int)status < 300) return body;
                if (status == HttpStatusCode.Unauthorized) throw new UnauthorizedException();
                if (status == HttpStatusCode.TooManyRequests)
                {
                    if (attempt < 3 && wait <= LongestWait)
                    {
                        Log.Info($"Garage 61 asked to wait {wait.TotalSeconds:0} s");
                        await Task.Delay(wait, cancel).ConfigureAwait(false);
                        continue;
                    }
                    throw new Garage61Exception("Garage 61 is limiting requests right now. Try again in a few minutes.");
                }
                string reason = ErrorIn(body, "message");
                throw new Garage61Exception($"Garage 61 answered with an error ({(int)status})" + (reason.Length > 0 ? ": " + reason : "."));
            }
        }

        /// <summary>One request and its whole answer. Connection problems come out worded for the user.</summary>
        private async Task<(HttpStatusCode Status, byte[] Body, TimeSpan Wait)> ExchangeAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            try
            {
                using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
                byte[] body = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
                var after = response.Headers.RetryAfter;
                var wait = after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(5);
                return (response.StatusCode, body, wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new Garage61Exception("Garage 61 took too long to answer. Try again later.");
            }
            catch (HttpRequestException ex)
            {
                throw new Garage61Exception("Can't reach Garage 61: " + ex.Message);
            }
        }

        // ---- tokens ----

        /// <summary>A usable access token, renewed when it's about to expire or is the one Garage 61 just rejected.</summary>
        private async Task<string> GetTokenAsync(string? rejected, CancellationToken cancel)
        {
            bool Usable(SavedLogin l) => l.AccessToken != rejected && l.ExpiresUtc > DateTime.UtcNow.AddMinutes(1);

            var login = _login ?? throw NotLoggedIn();
            if (Usable(login)) return login.AccessToken;

            // One at a time: a refresh token may only work once.
            await _refreshing.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                login = _login ?? throw NotLoggedIn();
                if (Usable(login)) return login.AccessToken;
                if (string.IsNullOrEmpty(login.RefreshToken)) throw LoginEnded(login);

                // Not cancelable: if the answer got lost, so would the new refresh token.
                var renewed = await RequestTokenAsync(login, CancellationToken.None, ("grant_type", "refresh_token"),
                    ("client_id", ClientId), ("refresh_token", login.RefreshToken)).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_login != login) throw NotLoggedIn(); // logged out meanwhile
                    renewed.Account = login.Account;
                    _login = renewed;
                    WriteLogin(renewed);
                }
                return renewed.AccessToken;
            }
            finally
            {
                _refreshing.Release();
            }
        }

        private static Garage61Exception NotLoggedIn() =>
            new Garage61Exception("Log in to Garage 61 from the tray menu first.");

        private Garage61Exception LoginEnded(SavedLogin login)
        {
            lock (_gate)
            {
                if (_login == login)
                {
                    _login = null;
                    TryDeleteLogin();
                }
            }
            return new Garage61Exception("Your Garage 61 login has ended. Log in again from the tray menu.");
        }

        /// <param name="renewing">The login being renewed, or null for a new one.</param>
        private async Task<SavedLogin> RequestTokenAsync(SavedLogin? renewing, CancellationToken cancel, params (string, string)[] form)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_site}/api/oauth/token")
            {
                Content = new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))),
            };
            var (status, body, _) = await ExchangeAsync(request, cancel).ConfigureAwait(false);
            if (status != HttpStatusCode.OK)
            {
                string error = ErrorIn(body, "error");
                if (renewing != null && error == "invalid_grant") throw LoginEnded(renewing);
                throw new Garage61Exception($"Garage 61 couldn't {(renewing != null ? "renew" : "finish")} the login ({(int)status}{(error.Length > 0 ? " " + error : "")}). Try again later.");
            }

            var reply = Parse<TokenReply>(body);
            if (string.IsNullOrEmpty(reply.AccessToken)) throw new Garage61Exception("Garage 61 sent no access token.");
            return new SavedLogin
            {
                AccessToken = reply.AccessToken,
                RefreshToken = string.IsNullOrEmpty(reply.RefreshToken) ? renewing?.RefreshToken : reply.RefreshToken,
                ExpiresUtc = DateTime.UtcNow.AddSeconds(reply.ExpiresIn > 0 ? reply.ExpiresIn : 3600),
            };
        }

        private sealed class TokenReply
        {
            [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
            [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
            [JsonPropertyName("expires_in")] public double ExpiresIn { get; set; }
        }

        private sealed class SavedLogin
        {
            public string AccessToken { get; set; } = "";
            public string? RefreshToken { get; set; }
            public DateTime ExpiresUtc { get; set; }
            public G61Account? Account { get; set; }
        }

        private SavedLogin? ReadLogin()
        {
            try
            {
                if (!File.Exists(_file)) return null;
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(_file), Entropy, DataProtectionScope.CurrentUser);
                var login = JsonSerializer.Deserialize<SavedLogin>(plain, Json);
                return string.IsNullOrEmpty(login?.AccessToken) ? null : login;
            }
            catch (Exception ex)
            {
                // The type only: the message of a JSON error could quote the file.
                Log.Info($"Can't read the saved Garage 61 login ({ex.GetType().Name}); it needs a new login");
                return null;
            }
        }

        /// <summary>A login that can't be saved still works until the app closes.</summary>
        private void WriteLogin(SavedLogin login)
        {
            try
            {
                byte[] secret = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(login, Json), Entropy, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                string temp = _file + ".tmp";
                File.WriteAllBytes(temp, secret);
                File.Move(temp, _file, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error("Saving the Garage 61 login failed", ex);
            }
        }

        private void TryDeleteLogin()
        {
            try { File.Delete(_file); }
            catch (Exception ex) { Log.Error("Deleting the Garage 61 login failed", ex); }
        }

        // ---- helpers ----

        private static T Parse<T>(byte[] body) where T : class
        {
            try
            {
                return JsonSerializer.Deserialize<T>(body, Json) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new Garage61Exception("Garage 61 sent an answer Telementor doesn't understand.");
            }
        }

        private static string ErrorIn(byte[] body, string field)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(field, out var v)
                    && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            }
            catch (JsonException)
            {
                return "";
            }
        }

        private static string Query(params (string Name, string Value)[] items) =>
            string.Join("&", items.Select(i => i.Name + "=" + Uri.EscapeDataString(i.Value)));

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                result[Uri.UnescapeDataString(pair[0])] = pair.Length > 1 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "";
            }
            return result;
        }

        private static string RandomText(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

        private static string Base64Url(byte[] data) =>
            Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
