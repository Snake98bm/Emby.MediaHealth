using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>The season and episodes a file name gives: "S02E05", "S02E05-E06", "2x05".</summary>
    public struct FileEpisode
    {
        public int Season;
        public int First;
        public int Last;
    }

    /// <summary>
    /// Episode-level checks: where an episode's file and its folder say it belongs, against where Emby put it. Emby
    /// reads the same names, so a difference means a wrong match, a hand edit, or a file in the wrong place.
    /// </summary>
    public static class Episodes
    {
        private static readonly Regex SxE = new Regex(@"(?<![a-z0-9])s(\d{1,4})[ ._-]?e(\d{1,4})((?:[ ._-]?(?:-|e|-e)\d{1,4})*)(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex More = new Regex(@"\d{1,4}", RegexOptions.Compiled);
        private static readonly Regex NxN = new Regex(@"(?<![a-z0-9])(\d{1,2})x(\d{1,3})(?:-(?:\d{1,2}x)?(\d{1,3}))?(?![0-9a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SeasonDir = new Regex(@"^(?:season|series|staffel|saison|temporada)[ ._-]*(\d{1,4})\b|^s(\d{1,4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Null when the name has no season-and-episode number (a dated show, an absolute number, a plain title).</summary>
        public static FileEpisode? FromFileName(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path ?? "");
            var m = SxE.Match(name);
            if (m.Success)
            {
                var first = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                var rest = More.Matches(m.Groups[3].Value).Cast<Match>().Select(x => int.Parse(x.Value, CultureInfo.InvariantCulture)).ToList();
                var last = rest.Count > 0 ? Math.Max(first, rest.Max()) : first;
                return new FileEpisode { Season = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), First = first, Last = last };
            }
            m = NxN.Match(name);
            if (m.Success)
            {
                var first = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                var last = m.Groups[3].Success ? Math.Max(first, int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)) : first;
                return new FileEpisode { Season = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), First = first, Last = last };
            }
            return null;
        }

        /// <summary>The season the file's folder is named for ("Season 02", "S02"; "Specials" is 0). Null for any other folder.</summary>
        public static int? SeasonFolder(string path)
        {
            var folder = Path.GetFileName(Path.GetDirectoryName(path ?? "") ?? "");
            if (string.IsNullOrEmpty(folder)) return null;
            if (folder.Equals("Specials", StringComparison.OrdinalIgnoreCase) || folder.Equals("Extras", StringComparison.OrdinalIgnoreCase)) return 0;
            var m = SeasonDir.Match(folder);
            if (!m.Success) return null;
            return int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        private static string Tag(int season, int first, int last) =>
            string.Format(CultureInfo.InvariantCulture, last > first ? "S{0:00}E{1:00}-E{2:00}" : "S{0:00}E{1:00}", season, first, last);

        /// <param name="season">Emby's season number for the episode.</param>
        /// <param name="episode">Emby's episode number.</param>
        /// <param name="episodeEnd">Emby's last episode number, for a file that holds more than one.</param>
        public static IEnumerable<Issue> Judge(string path, int? season, int? episode, int? episodeEnd)
        {
            var file = FromFileName(path);
            if (episode == null)
            {
                yield return new Issue(Kinds.EpisodeUnnumbered, file.HasValue
                    ? $"the file name says {Tag(file.Value.Season, file.Value.First, file.Value.Last)}, but Emby has no episode number for it"
                    : "Emby has no episode number for it, and the file name has none Emby can read (it wants S01E02)");
                yield break;
            }
            var embySeason = season ?? -1;
            var embyLast = Math.Max(episode.Value, episodeEnd ?? episode.Value);
            var said = false;
            if (file.HasValue)
            {
                var f = file.Value;
                // Same season, and the two ranges start at the same episode: Emby may or may not have taken the second part.
                if (f.Season != embySeason || f.First != episode.Value)
                {
                    said = true;
                    yield return new Issue(Kinds.EpisodeMismatch,
                        $"the file name says {Tag(f.Season, f.First, f.Last)}, but Emby has it as {(season.HasValue ? Tag(embySeason, episode.Value, embyLast) : "episode " + episode.Value + " with no season")}");
                }
            }
            var folder = SeasonFolder(path);
            // Specials are filed in many ways (in Season 0, or next to the season they belong to): left alone.
            if (!said && folder.HasValue && season.HasValue && folder.Value != 0 && season.Value != 0 && folder.Value != season.Value)
                yield return new Issue(Kinds.SeasonFolderMismatch,
                    $"the file is in \"{Path.GetFileName(Path.GetDirectoryName(path))}\", but Emby has it in season {season.Value}");
        }
    }
}
