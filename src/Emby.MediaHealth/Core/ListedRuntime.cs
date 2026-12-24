using System;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// How long a film is listed to run, asked of TMDB with the person's own key. Emby can't say: it replaces the
    /// listed runtime with the file's own length. Only for films at 25 pictures a second, to tell a sped-up copy
    /// (4% short of the listed runtime) from one that really is 25. All that is sent is the film's TMDB or IMDb id
    /// and the key: nothing about the server or its files.
    /// </summary>
    public static class ListedRuntime
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly Regex Runtime = new Regex("\"runtime\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex FoundMovie = new Regex("\"movie_results\"\\s*:\\s*\\[\\s*\\{.*?\"id\"\\s*:\\s*(\\d+)", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex Digits = new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex Imdb = new Regex(@"^tt\d+$", RegexOptions.Compiled);

        /// <summary>Thrown when TMDB can't be asked at all (no network, a refused key): the run stops asking.</summary>
        public sealed class Unavailable : Exception
        {
            public Unavailable(string message) : base(message) { }
        }

        /// <summary>The minutes in TMDB's answer for a film; 0 when it lists none.</summary>
        public static int ParseMinutes(string json)
        {
            var m = Runtime.Match(json ?? "");
            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ? minutes : 0;
        }

        /// <summary>The TMDB id in the answer to a look-up by IMDb id; null when TMDB doesn't know the film.</summary>
        public static string ParseFound(string json)
        {
            var m = FoundMovie.Match(json ?? "");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>The listed minutes (0 when TMDB has none or doesn't know the film). The ids are checked first: they go into an address.</summary>
        public static async Task<int> Minutes(string tmdbId, string imdbId, string key, CancellationToken ct)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0) return 0;
            tmdbId = (tmdbId ?? "").Trim();
            imdbId = (imdbId ?? "").Trim();
            if (!Digits.IsMatch(tmdbId))
            {
                if (!Imdb.IsMatch(imdbId)) return 0;
                tmdbId = ParseFound(await Get($"https://api.themoviedb.org/3/find/{imdbId}?external_source=imdb_id{KeyPart(key, false)}", key, ct).ConfigureAwait(false));
                if (tmdbId == null) return 0;
            }
            return ParseMinutes(await Get($"https://api.themoviedb.org/3/movie/{tmdbId}{KeyPart(key, true)}", key, ct).ConfigureAwait(false));
        }

        private static readonly Regex Origin = new Regex("\"origin_country\"\\s*:\\s*\\[([^\\]]*)\\]", RegexOptions.Compiled);
        private static readonly Regex Code = new Regex("\"([A-Za-z]{2})\"", RegexOptions.Compiled);
        private static readonly Regex FoundShow = new Regex("\"tv_results\"\\s*:\\s*\\[\\s*\\{.*?\"id\"\\s*:\\s*(\\d+)", RegexOptions.Compiled | RegexOptions.Singleline);

        /// <summary>The countries a show comes from in TMDB's answer, as "US,GB"; "" when it lists none.</summary>
        public static string ParseCountries(string json)
        {
            var m = Origin.Match(json ?? "");
            if (!m.Success) return "";
            var codes = new System.Collections.Generic.List<string>();
            foreach (Match c in Code.Matches(m.Groups[1].Value)) codes.Add(c.Groups[1].Value.ToUpperInvariant());
            return string.Join(",", codes);
        }

        /// <summary>The TMDB id of the show in the answer to a look-up by another id; null when TMDB doesn't know it.</summary>
        public static string ParseFoundShow(string json)
        {
            var m = FoundShow.Match(json ?? "");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>
        /// Where a show comes from ("US", "GB,US"; "" when TMDB doesn't say or doesn't know the show). Emby often has
        /// no country for a show, and without one nothing can be said about a 25 pictures a second copy of it.
        /// </summary>
        public static async Task<string> ShowCountries(string tmdbId, string tvdbId, string imdbId, string key, CancellationToken ct)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0) return "";
            tmdbId = (tmdbId ?? "").Trim();
            tvdbId = (tvdbId ?? "").Trim();
            imdbId = (imdbId ?? "").Trim();
            if (!Digits.IsMatch(tmdbId))
            {
                string other, source;
                if (Digits.IsMatch(tvdbId)) { other = tvdbId; source = "tvdb_id"; }
                else if (Imdb.IsMatch(imdbId)) { other = imdbId; source = "imdb_id"; }
                else return "";
                tmdbId = ParseFoundShow(await Get($"https://api.themoviedb.org/3/find/{other}?external_source={source}{KeyPart(key, false)}", key, ct).ConfigureAwait(false));
                if (tmdbId == null) return "";
            }
            return ParseCountries(await Get($"https://api.themoviedb.org/3/tv/{tmdbId}{KeyPart(key, true)}", key, ct).ConfigureAwait(false));
        }

        /// <summary>
        /// TMDB gives two keys and both work: the short "API Key" goes in the address, the long "API Read Access
        /// Token" (three parts with dots between) goes in a header.
        /// </summary>
        public static bool IsToken(string key) => (key ?? "").Trim().Length > 60 && key.Split('.').Length == 3;

        private static string KeyPart(string key, bool first) =>
            IsToken(key) ? "" : (first ? "?" : "&") + "api_key=" + Uri.EscapeDataString(key);

        // No message from here ever holds the address or the header: the key is in it.
        private static async Task<string> Get(string url, string key, CancellationToken ct)
        {
            HttpResponseMessage response;
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    if (IsToken(key)) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key.Trim());
                    response = await Http.SendAsync(request, ct).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException) { throw new Unavailable("TMDB couldn't be reached"); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new Unavailable("TMDB didn't answer in time"); }
            using (response)
            {
                var code = (int)response.StatusCode;
                if (code == 404) return "";
                if (code == 401) throw new Unavailable("TMDB refused the key: check it under Settings");
                if (!response.IsSuccessStatusCode) throw new Unavailable($"TMDB answered {code}");
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }
    }
}
