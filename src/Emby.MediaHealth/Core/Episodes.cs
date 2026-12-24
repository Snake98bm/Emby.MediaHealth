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
        /// <summary>The file's size as Emby has it; 0 when not known.</summary>
        public long Bytes;
    }

    /// <summary>
    /// Episode-level checks: where an episode's file and its folder say it belongs, against where Emby put it. Emby
    /// reads the same names, so a difference means a wrong match, a hand edit, or a file in the wrong place.
    /// </summary>
    public static class Episodes
    {
        private static readonly Regex SxE = new Regex(@"(?<![a-z0-9])s(\d{1,4})[ ._-]?e(\d{1,4})((?:[ ._-]?(?:-|e|-e)\d{1,4}|\s*&\s*e?\d{1,4}(?![0-9x]))*)(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex More = new Regex(@"\d{1,4}", RegexOptions.Compiled);
        private static readonly Regex NxN = new Regex(@"(?<![a-z0-9])(\d{1,2})x(\d{1,3})(?:\s*(?:-|&)\s*(?:\d{1,2}x)?(\d{1,3}))?(?![0-9a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SeasonDir = new Regex(@"^(?:season|series|staffel|saison|temporada)[ ._-]*(\d{1,4})\b|^s(\d{1,4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Null when the name has no season-and-episode number (a dated show, an absolute number, a plain title).</summary>
        public static FileEpisode? FromFileName(string path) => Tagged(Path.GetFileNameWithoutExtension(path ?? ""), out _);

        /// <summary>The number in a name, and where in the name it stands ("S12E16", "1x17 & 1x18").</summary>
        internal static FileEpisode? Tagged(string name, out Match where)
        {
            var m = SxE.Match(name);
            where = m;
            if (m.Success)
            {
                var first = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                var rest = More.Matches(m.Groups[3].Value).Cast<Match>().Select(x => int.Parse(x.Value, CultureInfo.InvariantCulture)).ToList();
                var last = rest.Count > 0 ? Math.Max(first, rest.Max()) : first;
                return new FileEpisode { Season = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), First = first, Last = last };
            }
            m = NxN.Match(name);
            where = m;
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

        /// <summary>
        /// The episode's title as the file name gives it: what follows the number, up to the first version word
        /// ("Show - S12E16 - Chanel And Sterling LXXIX" → "Chanel And Sterling LXXIX"). Empty when there is none.
        /// </summary>
        public static string FileTitle(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path ?? "");
            if (Tagged(name, out var where) == null) return "";
            var rest = name.Substring(where.Index + where.Length);
            var cut = Label.Match(rest);
            if (cut.Success) rest = rest.Substring(0, cut.Index);
            return rest.Trim(' ', '.', '_', '-', '[', '(');
        }

        /// <summary>
        /// The same title, word for word, capitals and punctuation aside. Nothing looser: "Chanel And Sterling LXXXIII"
        /// and "Chanel And Sterling LXXXVII" are nine tenths alike and two different episodes.
        /// </summary>
        public static bool SameEpisodeTitle(string a, string b)
        {
            var x = Metadata.Words(a);
            var y = Metadata.Words(b);
            return x.Count > 0 && x.SequenceEqual(y);
        }

        private static readonly Regex ExtraName = new Regex(@"(?<![a-z0-9])s\d{1,4}[ ._-]?extra[ ._-]?\d{1,4}(?![0-9])|-(?:trailer|featurette|behindthescenes|deleted|interview|scene|short|extra|other|sample)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly HashSet<string> ExtraFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Extras", "Featurettes", "Behind The Scenes", "Deleted Scenes", "Interviews", "Scenes", "Shorts", "Trailers", "Samples", "Sample", "Other"
        };
        private static readonly Regex Dated = new Regex(@"(?<![0-9])(?:19|20)\d\d[ ._-]\d\d[ ._-]\d\d(?![0-9])", RegexOptions.Compiled);

        /// <summary>
        /// A file that has no episode number because it isn't a numbered episode: a bonus item ("s01extra01", anything
        /// under an Extras folder) or a recording named by its date (a game, the news). Not a problem to list.
        /// </summary>
        public static bool NeedsNoNumber(string path) =>
            Dated.IsMatch(Path.GetFileNameWithoutExtension(path ?? "")) || IsExtra(path);

        /// <summary>
        /// A bonus item, by its name ("s06extra01", "-featurette") or its folder (Extras, Featurettes...). Emby can
        /// hang one on the episode it is about; it is never a second copy of that episode.
        /// </summary>
        public static bool IsExtra(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path ?? "");
            if (ExtraName.IsMatch(name)) return true;
            var dir = Path.GetDirectoryName(path ?? "");
            for (var up = 0; up < 4 && !string.IsNullOrEmpty(dir); up++)
            {
                if (ExtraFolders.Contains(Path.GetFileName(dir) ?? "")) return true;
                dir = Path.GetDirectoryName(dir);
            }
            return false;
        }

        internal static string Tag(int season, int first, int last) =>
            string.Format(CultureInfo.InvariantCulture, last > first ? "S{0:00}E{1:00}-E{2:00}" : "S{0:00}E{1:00}", season, first, last);

        /// <param name="season">Emby's season number for the episode.</param>
        /// <param name="episode">Emby's episode number.</param>
        /// <param name="episodeEnd">Emby's last episode number, for a file that holds more than one.</param>
        /// <param name="embyName">Emby's title for the episode: tells an old number from a wrong match.</param>
        public static IEnumerable<Issue> Judge(string path, int? season, int? episode, int? episodeEnd, string embyName = null)
        {
            var file = FromFileName(path);
            if (episode == null)
            {
                if (NeedsNoNumber(path)) yield break;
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
                // Same season, and Emby's number (or range) lies inside the file's: a two-episode file that Emby lists
                // under its first or its second part (Inspector Gadget S01E01-E02 as E02) is as it should be.
                var inside = f.Season == embySeason && episode.Value >= f.First && embyLast <= f.Last;
                if (!inside)
                {
                    said = true;
                    var emby = season.HasValue ? Tag(embySeason, episode.Value, embyLast) : "episode " + episode.Value + " with no season";
                    var says = $"the file name says {Tag(f.Season, f.First, f.Last)}, but Emby has it as {emby}";
                    var title = FileTitle(path);
                    if (season.HasValue && SameEpisodeTitle(title, embyName))
                        yield return new Issue(Kinds.EpisodeRenumbered, says + $", with the same title (\"{embyName}\"): the file name carries an older number");
                    else if (Metadata.Words(title).Count > 0 && Metadata.Words(embyName).Count > 0)
                        yield return new Issue(Kinds.EpisodeMismatch, says + $", and the titles differ too (file: \"{title}\", Emby: \"{embyName}\"), so Emby may be showing the wrong episode");
                    else
                        yield return new Issue(Kinds.EpisodeMismatch, says);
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
        /// gets a finding that names the others and says which copy is the better one to keep. Nothing is deleted by a
        /// check: the delete is a button, and it always leaves a copy.
        /// </summary>
        public static Dictionary<string, Issue> Duplicates(IEnumerable<EpisodeFile> episodes)
        {
            var found = new Dictionary<string, Issue>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in (episodes ?? Enumerable.Empty<EpisodeFile>())
                         // A bonus item about an episode (DS9 "s06extra01 - Mission Inquiry Far Beyond The Stars", which
                         // Emby numbered as 6x13 itself, Dec 2026) is not a copy of it.
                         .Where(e => !string.IsNullOrEmpty(e.Show) && !string.IsNullOrEmpty(e.Path) && !IsExtra(e.Path))
                         .GroupBy(e => e.Show + "|" + e.Season + "|" + e.Episode, StringComparer.OrdinalIgnoreCase))
            {
                var files = group.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                if (files.Count < 2) continue;
                foreach (var file in files)
                {
                    var same = files.Where(o => !ReferenceEquals(o, file) && !DifferentVersions(file, o) && !DifferentTitles(file.Path, o.Path))
                        .OrderBy(o => o.Path, StringComparer.OrdinalIgnoreCase).ToList();
                    if (same.Count == 0) continue;
                    found[file.Path] = new Issue(Kinds.DuplicateEpisode,
                        $"{Tag(file.Season, file.Episode, file.Episode)}{Size(file)} is also in " + string.Join(", ", same.Select(o => "\"" + System.IO.Path.GetFileName(o.Path) + "\"" + Size(o)))
                        + ". " + Advice(file, same))
                    { Others = same.Select(o => o.Path).ToList() };
                }
            }
            return found;
        }

        /// <summary>
        /// Two files whose names give two different episode titles are not the same episode twice, whatever number Emby
        /// has for them: Emby matched one of them wrong (ALF "Tequila" and "We Are Family" both as S02E25). A two-part
        /// file whose title opens with the other's is left in. Two names with no number in them are compared whole.
        /// </summary>
        public static bool DifferentTitles(string a, string b)
        {
            // Neither name carries a number (specials are often filed that way): the names themselves are the
            // titles, and two different names are two different things. Babylon 5's "The Gathering.mkv" and
            // "B5 - The Gathering Introduction.mkv" both sit under S00E01, and "Legend Of The Rangers" was numbered
            // as "A Call To Arms" (Dec 2026).
            var na = Path.GetFileNameWithoutExtension(a ?? "");
            var nb = Path.GetFileNameWithoutExtension(b ?? "");
            if (Tagged(na, out _) == null && Tagged(nb, out _) == null)
            {
                var wa = Metadata.Words(Label.Replace(na, " "));
                var wb = Metadata.Words(Label.Replace(nb, " "));
                if (wa.Count > 0 && wb.Count > 0) return !wa.SequenceEqual(wb);
            }
            var x = Metadata.Words(FileTitle(a));
            var y = Metadata.Words(FileTitle(b));
            if (x.Count == 0 || y.Count == 0) return false;
            var shorter = x.Count <= y.Count ? x : y;
            var longer = x.Count <= y.Count ? y : x;
            return !longer.Take(shorter.Count).SequenceEqual(shorter);
        }

        /// <summary>
        /// Which of two copies of an episode is the higher quality: the larger picture, else the one with more data
        /// for each second (10% or more); a copy far shorter than the other always loses. 1 when <paramref name="a"/> is, -1 when <paramref name="b"/> is, 0 when it
        /// can't be told. <paramref name="why"/> says by what, with the better one's figure first.
        /// </summary>
        public static int Better(EpisodeFile a, EpisodeFile b, out string why)
        {
            why = null;
            // A copy far shorter than the other is a sample or a cut-off file, whatever its picture.
            if (a.Seconds > 0 && b.Seconds > 0 && Math.Min(a.Seconds, b.Seconds) < 0.6 * Math.Max(a.Seconds, b.Seconds))
            {
                why = $"the full length, {AudioTail.Span(Math.Max(a.Seconds, b.Seconds))} against {AudioTail.Span(Math.Min(a.Seconds, b.Seconds))}";
                return a.Seconds > b.Seconds ? 1 : -1;
            }
            long pa = (long)a.Width * a.Height, pb = (long)b.Width * b.Height;
            if (pa > 0 && pb > 0 && Math.Abs(pa / (double)pb - 1) > 0.02)
            {
                var (hi, lo) = pa > pb ? (a, b) : (b, a);
                why = $"larger picture, {hi.Width}x{hi.Height} against {lo.Width}x{lo.Height}";
                return pa > pb ? 1 : -1;
            }
            if (a.Bytes <= 0 || b.Bytes <= 0) return 0;
            if (a.Seconds > 0 && b.Seconds > 0)
            {
                double ra = a.Bytes * 8 / a.Seconds / 1e6, rb = b.Bytes * 8 / b.Seconds / 1e6;
                if (Math.Abs(ra / rb - 1) < 0.10) return 0;
                why = string.Format(System.Globalization.CultureInfo.InvariantCulture, "more data for each second, {0:0.0} against {1:0.0} Mb/s", Math.Max(ra, rb), Math.Min(ra, rb));
                return ra > rb ? 1 : -1;
            }
            if (Math.Abs(a.Bytes / (double)b.Bytes - 1) < 0.10) return 0;
            why = string.Format(System.Globalization.CultureInfo.InvariantCulture, "larger file, {0:0.00} against {1:0.00} GiB", Math.Max(a.Bytes, b.Bytes) / 1073741824.0, Math.Min(a.Bytes, b.Bytes) / 1073741824.0);
            return a.Bytes > b.Bytes ? 1 : -1;
        }

        /// <summary>The line that says which copy to keep, for <paramref name="file"/> against its other copies.</summary>
        public static string Advice(EpisodeFile file, IList<EpisodeFile> others)
        {
            EpisodeFile beats = null;
            string beatsWhy = null, winWhy = null;
            var wins = 0;
            foreach (var o in others)
            {
                var c = Better(file, o, out var why);
                if (c < 0 && beats == null) { beats = o; beatsWhy = why; }
                if (c > 0) { wins++; winWhy = winWhy ?? why; }
            }
            if (beats != null) return $"Suggested: delete this one and keep \"{System.IO.Path.GetFileName(beats.Path)}\", the higher quality ({beatsWhy}).";
            if (wins == others.Count && wins > 0) return $"Suggested: keep this one, the higher quality ({winWhy}).";
            return "The copies are about the same quality: keep either.";
        }

        private static string Size(EpisodeFile e)
        {
            var parts = new List<string>();
            if (e.Width > 0 && e.Height > 0) parts.Add(e.Width + "x" + e.Height);
            if (e.Seconds > 0) parts.Add(AudioTail.Span(e.Seconds));
            if (e.Bytes > 0) parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.00} GiB", e.Bytes / 1073741824.0));
            return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
        }
    }
}
