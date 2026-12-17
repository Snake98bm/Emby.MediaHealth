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

    /// <summary>One episode file as Emby has it, for the search for doubles.</summary>
    public sealed class EpisodeFile
    {
        public string Path;
        /// <summary>What tells one show from another (Emby's id for the show).</summary>
        public string Show;
        public int Season;
        public int Episode;
        public int Width;
        public int Height;
        public double Seconds;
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

        // Words in a file name that mark a version kept on purpose next to another.
        private static readonly Regex Label = new Regex(
            @"(?<![a-z0-9])(remaster(?:ed)?|restored|extended|uncut|unrated|theatrical|director'?s|special[ ._-]edition|widescreen|fullscreen|open[ ._-]matte|imax|coloriz(?:ed)?|b&w|3d|hsbs|htab|4k|uhd|2160p|1440p|1080p|1080i|720p|576p|480p|sd|dvd|bluray|blu-ray)(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The version words of a file name, in a fixed order: "1080p remastered".</summary>
        public static string Labels(string path) =>
            string.Join(" ", Label.Matches(System.IO.Path.GetFileNameWithoutExtension(path ?? "")).Cast<Match>()
                .Select(m => m.Value.ToLowerInvariant().Replace("'", "").Replace(".", " ").Replace("_", " ").Replace("-", " "))
                .Select(v => v == "remaster" ? "remastered" : v == "blu ray" ? "bluray" : v)
                .Distinct().OrderBy(v => v, StringComparer.Ordinal));

        /// <summary>
        /// Two copies kept on purpose: they differ in a version word, in picture size, or in picture shape (Babylon
        /// 5's 1080p and Remastered pairs, which differ in shape too). An unknown size tells nothing.
        /// </summary>
        public static bool DifferentVersions(EpisodeFile a, EpisodeFile b)
        {
            if (Labels(a.Path) != Labels(b.Path)) return true;
            if (a.Width <= 0 || a.Height <= 0 || b.Width <= 0 || b.Height <= 0) return false;
            bool Off(double x, double y) => Math.Abs(x / y - 1) > 0.05;
            return Off(a.Width, b.Width) || Off(a.Height, b.Height) || Off((double)a.Width / a.Height, (double)b.Width / b.Height);
        }

        /// <summary>
        /// Files that are the same episode of the same show as another file, and not a different version of it. Each
        /// gets a finding that names the others. Nothing is ever deleted: it is a list to look at.
        /// </summary>
        public static Dictionary<string, Issue> Duplicates(IEnumerable<EpisodeFile> episodes)
        {
            var found = new Dictionary<string, Issue>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in (episodes ?? Enumerable.Empty<EpisodeFile>())
                         .Where(e => !string.IsNullOrEmpty(e.Show) && !string.IsNullOrEmpty(e.Path))
                         .GroupBy(e => e.Show + "|" + e.Season + "|" + e.Episode, StringComparer.OrdinalIgnoreCase))
            {
                var files = group.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                if (files.Count < 2) continue;
                foreach (var file in files)
                {
                    var same = files.Where(o => !ReferenceEquals(o, file) && !DifferentVersions(file, o))
                        .OrderBy(o => o.Path, StringComparer.OrdinalIgnoreCase).ToList();
                    if (same.Count == 0) continue;
                    found[file.Path] = new Issue(Kinds.DuplicateEpisode,
                        $"{Tag(file.Season, file.Episode, file.Episode)}{Size(file)} is also in " + string.Join(", ", same.Select(o => "\"" + System.IO.Path.GetFileName(o.Path) + "\"" + Size(o))));
                }
            }
            return found;
        }

        private static string Size(EpisodeFile e)
        {
            var parts = new List<string>();
            if (e.Width > 0 && e.Height > 0) parts.Add(e.Width + "x" + e.Height);
            if (e.Seconds > 0) parts.Add(AudioTail.Span(e.Seconds));
            return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
        }
    }
}
