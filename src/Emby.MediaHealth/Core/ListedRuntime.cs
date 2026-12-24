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
                tmdbId = ParseFound(await Get($"https://api.themoviedb.org/3/find/{imdbId}?external_source=imdb_id&api_key={Uri.EscapeDataString(key)}", ct).ConfigureAwait(false));
                if (tmdbId == null) return 0;
            }
            return ParseMinutes(await Get($"https://api.themoviedb.org/3/movie/{tmdbId}?api_key={Uri.EscapeDataString(key)}", ct).ConfigureAwait(false));
        }

        // No message from here ever holds the address: the key is in it.
        private static async Task<string> Get(string url, CancellationToken ct)
        {
            HttpResponseMessage response;
            try { response = await Http.GetAsync(url, ct).ConfigureAwait(false); }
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
