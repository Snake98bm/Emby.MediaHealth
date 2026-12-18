using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>One title a metadata search came back with.</summary>
    public class MatchCandidate
    {
        public string Name { get; set; }
        public int? Year { get; set; }

        /// <summary>"Imdb" → "tt1753783", "Tmdb" → "54551"...</summary>
        public Dictionary<string, string> Ids { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The metadata provider that found it.</summary>
        public string From { get; set; }
    }

    /// <summary>
    /// For a file Emby seems to have matched to the wrong title: which title its folder or file name asks for. Emby's own
    /// metadata search is asked (the same one Identify uses) and the answer that fits the name and the year is offered
    /// as "Re-match to this". Only ever a suggestion: a person ticks the file before anything changes.
    /// </summary>
    public static class MatchSuggestion
    {
        private static readonly Regex YearTag = new Regex(@"\s*\((19\d\d|20\d\d)\)\s*", RegexOptions.Compiled);
        private static readonly Regex Junk = new Regex(@"[._]+", RegexOptions.Compiled);

        /// <summary>
        /// The names to search for, best first. A movie file with a name of its own ("Orientation Day.avi" in the folder
        /// "Despicable Me - Minion Madness (2010)") is most likely that film, so its name comes before the folder's.
        /// </summary>
        public static List<string> SearchNames(string path, bool isEpisode)
        {
            var names = new List<string>();
            var (_, folder) = Metadata.FolderYear(path);
            var folderTitle = folder == null ? null : YearTag.Replace(folder, " ").Trim();
            if (!isEpisode)
            {
                var file = YearTag.Replace(Junk.Replace(Path.GetFileNameWithoutExtension(path) ?? "", " "), " ").Trim();
                if (file.Length > 0 && Metadata.Words(file).Count > 0 && (folderTitle == null || !Metadata.SameTitle(file, folderTitle)))
                    names.Add(file);
            }
            if (!string.IsNullOrEmpty(folderTitle)) names.Add(folderTitle);
            return names;
        }

        private static readonly string[] IdKeys = { "Imdb", "Tmdb", "Tvdb" };

        /// <summary>Whether a search answer is the title Emby already has: then there is nothing to suggest.</summary>
        public static bool IsCurrent(MatchCandidate c, IDictionary<string, string> currentIds, IEnumerable<string> currentNames, int? currentYear)
        {
            foreach (var key in IdKeys)
            {
                string mine = null;
                if (currentIds != null)
                    foreach (var kv in currentIds)
                        if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) mine = kv.Value;
                if (string.IsNullOrEmpty(mine) || !c.Ids.TryGetValue(key, out var theirs) || string.IsNullOrEmpty(theirs)) continue;
                return string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase);
            }
            return c.Year == currentYear && (currentNames ?? new string[0]).Any(n => !string.IsNullOrWhiteSpace(n) && Metadata.SameTitle(n, c.Name));
        }

        /// <summary>
        /// The first answer with the wanted title, a year within one of the folder's, an id to match by, and that is
        /// not what Emby has already. Null when none fits: better no suggestion than a wrong one.
        /// </summary>
        public static MatchCandidate Pick(IEnumerable<MatchCandidate> results, string wanted, int? folderYear,
            IDictionary<string, string> currentIds, IEnumerable<string> currentNames, int? currentYear)
        {
            foreach (var c in results ?? new MatchCandidate[0])
            {
                if (c == null || string.IsNullOrWhiteSpace(c.Name) || c.Ids == null || !c.Ids.Values.Any(v => !string.IsNullOrEmpty(v))) continue;
                if (Metadata.Words(c.Name).Count == 0 || !Metadata.SameTitle(wanted, c.Name)) continue;
                if (folderYear.HasValue && (!c.Year.HasValue || Math.Abs(c.Year.Value - folderYear.Value) > 1)) continue;
                if (IsCurrent(c, currentIds, currentNames, currentYear)) return null;
                return c;
            }
            return null;
        }

        /// <summary>"Orientation Day (2010), IMDb tt1753783".</summary>
        public static string Describe(string name, int? year, IDictionary<string, string> ids)
        {
            var text = name + (year > 0 ? $" ({year})" : "");
            var id = Id(ids, "Imdb");
            if (id != null) return text + ", IMDb " + id;
            id = Id(ids, "Tmdb");
            if (id != null) return text + ", TMDB " + id;
            id = Id(ids, "Tvdb");
            return id != null ? text + ", TVDB " + id : text;
        }

        /// <summary>A page to look the suggestion up on before ticking it; null when it has no IMDb or TMDB id.</summary>
        public static string Url(IDictionary<string, string> ids, bool isShow)
        {
            var imdb = Id(ids, "Imdb");
            if (imdb != null && Regex.IsMatch(imdb, @"^tt\d+$")) return "https://www.imdb.com/title/" + imdb + "/";
            var tmdb = Id(ids, "Tmdb");
            if (tmdb != null && Regex.IsMatch(tmdb, @"^\d+$")) return "https://www.themoviedb.org/" + (isShow ? "tv/" : "movie/") + tmdb;
            return null;
        }

        private static string Id(IDictionary<string, string> ids, string key)
        {
            if (ids == null) return null;
            foreach (var kv in ids)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.Value)) return kv.Value;
            return null;
        }
    }
}
