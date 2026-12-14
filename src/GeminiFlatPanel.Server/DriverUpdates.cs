using System;
using System.IO;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading.Tasks;

namespace GeminiFlatPanel.Server
{
    internal static class DriverUpdates
    {
        internal const string ReleasesPage = "https://github.com/CCDASTRO/ASCOM.CCDASTRO.GeminiFlatPanel/releases/latest";
        private const string LatestReleaseApi = "https://api.github.com/repos/CCDASTRO/ASCOM.CCDASTRO.GeminiFlatPanel/releases/latest";
        internal static readonly Version InstalledVersion = typeof(DriverUpdates).Assembly.GetName().Version;
        private static readonly object gate = new object();
        private static readonly Lazy<HttpClient> http = new Lazy<HttpClient>(CreateClient);
        private static Task<Version> inFlight;
        private static DateTime lastAttemptUtc;
        private static string CachePath => Path.Combine(Settings.DirectoryPath, "update-check.txt");
        internal static Func<Task<Version>> FetchLatestAsync = FetchReleaseAsync;

        internal static void QueueAutomatic()
        {
            _ = Task.Run(async () =>
            {
                try { await CheckAutomaticallyAsync().ConfigureAwait(false); }
                catch (Exception ex) { Hardware.Trace("Update check unavailable: " + ex.Message); }
            });
        }

        internal static Task<Version> CheckAutomaticallyAsync() =>
            Task.Run(async () =>
            {
                if (!Settings.Load().CheckForUpdatesAutomatically) return ReadCachedVersion();
                Task<Version> check;
                lock (gate)
                {
                    if (inFlight != null && !inFlight.IsCompleted)
                        check = inFlight;
                    else if (DateTime.UtcNow - lastAttemptUtc < TimeSpan.FromDays(1) ||
                             DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) < TimeSpan.FromDays(1))
                        return ReadCachedVersion();
                    else
                        check = StartCheck();
                }
                return await check.ConfigureAwait(false);
            });

        internal static Task<Version> CheckNowAsync()
        {
            lock (gate)
                return inFlight != null && !inFlight.IsCompleted ? inFlight : StartCheck();
        }

        private static Task<Version> StartCheck()
        {
            lastAttemptUtc = DateTime.UtcNow;
            return inFlight = Task.Run(async () =>
            {
                // Record attempts even when GitHub is offline, so reconnects do not retry in a loop.
                SaveCachedVersion(ReadCachedVersion());
                Version latest = await FetchLatestAsync().ConfigureAwait(false);
                SaveCachedVersion(latest);
                return latest;
            });
        }

        private static Version ReadCachedVersion()
        {
            try
            {
                if (File.Exists(CachePath) && Version.TryParse(File.ReadAllText(CachePath), out Version version))
                    return version;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        private static void SaveCachedVersion(Version version)
        {
            try
            {
                Directory.CreateDirectory(Settings.DirectoryPath);
                File.WriteAllText(CachePath, version?.ToString() ?? "");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static Version ParseRelease(Stream json)
        {
            var release = (Release)new DataContractJsonSerializer(typeof(Release)).ReadObject(json);
            if (release == null || release.Draft || release.Prerelease ||
                string.IsNullOrEmpty(release.Tag) || release.Tag[0] != 'v' ||
                !Version.TryParse(release.Tag.Substring(1), out Version version))
                throw new InvalidDataException("GitHub did not return a stable Gemini release version.");
            return new Version(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));
        }

        private static async Task<Version> FetchReleaseAsync()
        {
            using (var response = await http.Value.GetAsync(LatestReleaseApi).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                using (var json = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    return ParseRelease(json);
            }
        }

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CCDASTRO-GeminiFlatPanel/" + InstalledVersion);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        [DataContract]
        private sealed class Release
        {
            [DataMember(Name = "tag_name")] public string Tag { get; set; }
            [DataMember(Name = "draft")] public bool Draft { get; set; }
            [DataMember(Name = "prerelease")] public bool Prerelease { get; set; }
        }
    }
}
