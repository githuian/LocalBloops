using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace LocalBloops
{
    /// <summary>A newer release found on GitHub.</summary>
    public sealed class UpdateInfo
    {
        public UpdateInfo(Version version, string pageUrl, string installerUrl, string installerName, long size, string? sha256)
        {
            Version = version;
            PageUrl = pageUrl;
            InstallerUrl = installerUrl;
            InstallerName = installerName;
            Size = size;
            Sha256 = sha256;
        }

        public Version Version { get; }
        public string VersionText => $"{Version.Major}.{Version.Minor}.{Version.Build}";
        public string PageUrl { get; }
        public string InstallerUrl { get; }
        public string InstallerName { get; }
        public long Size { get; }
        /// <summary>Lower-case hex, when GitHub reports a digest for the asset.</summary>
        public string? Sha256 { get; }
    }

    /// <summary>
    /// Checks the project's GitHub releases for a newer version, downloads its installer and runs it.
    /// Only talks to github.com (api.github.com for the check, the release asset for the download).
    /// </summary>
    public static class Updater
    {
        private const string LatestReleaseUrl = "https://api.github.com/repos/githuian/LocalBloops/releases/latest";
        public const string ReleasesPage = "https://github.com/githuian/LocalBloops/releases/latest";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalBloops/" + AppVersion.Version);
            return http;
        }

        public static Version? CurrentVersion =>
            Version.TryParse(AppVersion.Version, out var v) ? v : null;

        /// <summary>The latest release if it is newer than this build, otherwise null. Throws on network errors.</summary>
        public static async Task<UpdateInfo?> CheckAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            var root = doc.RootElement;

            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) return null;
            latest = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            var current = CurrentVersion;
            if (current == null || latest <= new Version(current.Major, current.Minor, Math.Max(0, current.Build)))
                return null;

            string page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? "";
                if (!name.StartsWith("LocalBloops-Setup-", StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                if (!url.StartsWith("https://github.com/githuian/LocalBloops/releases/download/", StringComparison.Ordinal)) continue;
                long size = asset.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                string? sha = null;
                if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
                {
                    string digest = d.GetString() ?? "";
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = digest.Substring(7).ToLowerInvariant();
                }
                return new UpdateInfo(latest, page, url, name, size, sha);
            }
            Log.Info($"Release {tag} has no installer asset yet");
            return null;
        }

        /// <summary>Downloads the installer to %TEMP%\LocalBloops-update and checks its size and hash.</summary>
        public static async Task<string> DownloadAsync(UpdateInfo info)
        {
            string dir = Path.Combine(Path.GetTempPath(), "LocalBloops-update");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, Path.GetFileName(info.InstallerName));
            string partial = path + ".part";

            using (var resp = await Http.GetAsync(info.InstallerUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst).ConfigureAwait(false);
            }

            long got = new FileInfo(partial).Length;
            if (info.Size > 0 && got != info.Size)
            {
                File.Delete(partial);
                throw new InvalidDataException($"Downloaded {got:N0} bytes, expected {info.Size:N0}.");
            }
            if (info.Sha256 != null)
            {
                await using var f = File.OpenRead(partial);
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(f).ConfigureAwait(false)).ToLowerInvariant();
                if (hash != info.Sha256)
                {
                    f.Close();
                    File.Delete(partial);
                    throw new InvalidDataException("The download's SHA-256 doesn't match the release.");
                }
            }
            File.Move(partial, path, overwrite: true);
            Log.Info($"Downloaded update {info.VersionText} to {path} ({got:N0} bytes, sha256 {(info.Sha256 != null ? "checked" : "not published")})");
            return path;
        }

        /// <summary>
        /// Runs the installer silently: it keeps settings and laps, closes this app, and starts the
        /// new version when it's done (/RELAUNCH, handled in installer\LocalBloops.iss).
        /// </summary>
        public static void RunInstaller(string path)
        {
            Process.Start(new ProcessStartInfo(path, "/SILENT /SUPPRESSMSGBOXES /NORESTART /RELAUNCH") { UseShellExecute = true });
        }
    }
}
