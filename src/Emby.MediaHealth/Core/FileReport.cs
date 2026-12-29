using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The "Report a file" tab: everything about one file that is needed to see why MediaHealth missed a problem (or
    /// raised a false alarm), as text to post on the forum. Nothing is sent anywhere by the plugin. With
    /// <see cref="Scrub"/> the names in it (folders, file name, titles, server, user) are replaced by stand-ins.
    /// </summary>
    public static class FileReport
    {
        public class Input
        {
            public string Note { get; set; }
            public string PluginVersion { get; set; }
            public string EmbyVersion { get; set; }
            public string System { get; set; }
            public List<string> Settings { get; set; } = new List<string>();
            public string Path { get; set; }
            /// <summary>Size, date, or why the file can't be read.</summary>
            public string File { get; set; }
            /// <summary>What Emby has for the file, one fact per line.</summary>
            public List<string> Emby { get; set; } = new List<string>();
            /// <summary>What MediaHealth has on record, one fact per line.</summary>
            public List<string> Record { get; set; } = new List<string>();
            public string Ffprobe { get; set; }
            /// <summary>Titles and other names to hide when scrubbing (Emby's name for the item, the show, the episode).</summary>
            public List<string> Names { get; set; } = new List<string>();
        }

        public static string Build(Input i, bool scrub)
        {
            var b = new StringBuilder();
            b.AppendLine("MediaHealth file report" + (scrub ? " (names removed)" : ""));
            b.AppendLine($"MediaHealth {i.PluginVersion}, Emby {i.EmbyVersion}, {i.System}");
            if (!string.IsNullOrWhiteSpace(i.Note)) { b.AppendLine(); b.AppendLine("What is wrong with it: " + i.Note.Trim()); }
            b.AppendLine(); b.AppendLine("== File ==");
            b.AppendLine(i.Path);
            b.AppendLine(i.File);
            Section(b, "What Emby has", i.Emby, "Emby has no item for this path.");
            Section(b, "What MediaHealth has on record", scrub ? i.Record.Select(l => l.StartsWith("Finding ", StringComparison.Ordinal) ? ScrubFinding(l) : l).ToList() : i.Record, "Not checked yet.");
            Section(b, "Settings", i.Settings, null);
            b.AppendLine(); b.AppendLine("== ffprobe ==");
            b.AppendLine(string.IsNullOrWhiteSpace(i.Ffprobe) ? "(no answer)" : (scrub ? WithoutTags(i.Ffprobe) : i.Ffprobe).Trim());
            var text = b.ToString();
            return scrub ? Scrub(text, i.Path, i.Names) : text;
        }

        private static void Section(StringBuilder b, string title, List<string> lines, string whenEmpty)
        {
            if ((lines == null || lines.Count == 0) && whenEmpty == null) return;
            b.AppendLine(); b.AppendLine($"== {title} ==");
            if (lines == null || lines.Count == 0) b.AppendLine(whenEmpty);
            else foreach (var line in lines) b.AppendLine(line);
        }

        private static readonly Regex Unc = new Regex(@"\\\\[^\\/\s""]+", RegexOptions.Compiled);
        // Not a version number ("Emby 4.9.1.90").
        private static readonly Regex Ip = new Regex(@"(?<![\w.])(?<!\b(?:Emby|MediaHealth|Version|Windows|Linux|ffmpeg|v)[ :]{1,2})\d{1,3}(?:\.\d{1,3}){3}(?!\.?\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // In a finding's text: a full path up to its file type, and a quoted name (another file, a folder, a title).
        private static readonly Regex AnyPath = new Regex(@"(?<![\w:<])(?:[A-Za-z]:[\\/]|\\\\|/(?=[^/\s""]))[^""\r\n]*?(?:(\.[A-Za-z0-9]{2,5})(?=[\s,;:)""]|$)|(?=[""\r\n]|$))", RegexOptions.Compiled);
        private static readonly Regex Quoted = new Regex(@"""([^""\r\n]+)""", RegexOptions.Compiled);
        private static readonly Regex FileType = new Regex(@"\.[A-Za-z0-9]{2,5}$", RegexOptions.Compiled);

        /// <summary>A finding's own text names other files, folders and titles than the reported file's.</summary>
        internal static string ScrubFinding(string line)
        {
            // What ffprobe or ffmpeg said is quoted too, and is what the report is for.
            var said = line.IndexOf("ffprobe can't read it: \"", StringComparison.Ordinal);
            if (said < 0)
                line = Quoted.Replace(line, m =>
                {
                    var type = FileType.Match(m.Groups[1].Value).Value;
                    return "\"" + Keep(m.Groups[1].Value, type.Length > 0 ? "other file" : "name") + type + "\"";
                });
            return AnyPath.Replace(line, m => "(path)" + m.Groups[1].Value);
        }

        private static readonly Regex UserFolder = new Regex(@"(?i)([\\/](?:Users|home)[\\/])[^\\/\s""]+", RegexOptions.Compiled);
        private static readonly Regex ProviderId = new Regex(@"\btt\d{5,}\b", RegexOptions.Compiled);

        /// <summary>
        /// Replaces every folder of the path by "folder1", "folder2"…, the file's name by "file" (its extension stays,
        /// and so do tags like S02E05, 1080p and a year in brackets, which checks go by), the given titles by "title",
        /// and server names, IP addresses, user folders and IMDb ids by stand-ins.
        /// </summary>
        public static string Scrub(string text, string path, IEnumerable<string> names)
        {
            var swaps = new List<KeyValuePair<string, string>>();
            var parts = (path ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            // A folder's name only as a whole part of a path or a quoted name: a folder called "media" is also in "MediaHealth".
            const string from = @"(?<=^|[\\/""])", to = @"(?=$|[\\/""\r\n])", word = @"(?<!\w)", wordEnd = @"(?!\w)";
            for (var n = 0; n < parts.Length; n++)
            {
                var last = n == parts.Length - 1;
                var part = last ? Path.GetFileNameWithoutExtension(parts[n]) : parts[n];
                if (part.Length < 2 || (part.Length == 2 && part[1] == ':')) continue;
                var standIn = Keep(part, last ? "file" : "folder" + (n + 1));
                // The file's own name, and a folder's name of two words or more, are told from any other text.
                swaps.Add(last || part.IndexOf(' ') > 0 ? new KeyValuePair<string, string>(word + Regex.Escape(part) + wordEnd, standIn) : new KeyValuePair<string, string>(from + Regex.Escape(part) + to, standIn));
            }
            foreach (var name in (names ?? new string[0]).Where(n => !string.IsNullOrWhiteSpace(n) && n.Trim().Length >= 2))
                swaps.Add(new KeyValuePair<string, string>(word + Regex.Escape(name.Trim()) + wordEnd, "title"));
            // Longest first, so a folder named like the file doesn't leave half a name behind.
            foreach (var swap in swaps.OrderByDescending(s => s.Key.Length))
                text = Regex.Replace(text, swap.Key, swap.Value.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.Multiline);
            text = Unc.Replace(text, @"\\server");
            text = Ip.Replace(text, "x.x.x.x");
            text = UserFolder.Replace(text, "$1user");
            return ProviderId.Replace(text, "tt…");
        }

        private static readonly Regex Kept = new Regex(@"\((?:19|20)\d\d\)|\bS\d{1,2}E\d{1,3}(?:-E\d{1,3})?\b|\b\d{1,2}x\d{2}\b|\b(?:480|576|720|1080|2160)[pi]\b|\bSeason \d+\b|\b3D\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // "Title (2009)" becomes "folder3 (2009)": the checks read the year, the episode number and the size word.
        private static string Keep(string part, string standIn)
        {
            var kept = Kept.Matches(part).Cast<Match>().Select(m => m.Value).ToList();
            return kept.Count == 0 ? standIn : standIn + " " + string.Join(" ", kept);
        }

        /// <summary>ffprobe's JSON without the file name and the tags (titles, comments), but with each track's language.</summary>
        public static string WithoutTags(string json)
        {
            var kept = new List<string>();
            var inTags = false;
            foreach (var raw in (json ?? "").Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (inTags)
                {
                    if (line.StartsWith("}", StringComparison.Ordinal)) { inTags = false; kept.Add(raw); }
                    else if (line.StartsWith("\"language\"", StringComparison.OrdinalIgnoreCase)) kept.Add(raw.TrimEnd(',').TrimEnd());
                    continue;
                }
                if (line.StartsWith("\"tags\"", StringComparison.Ordinal) && line.EndsWith("{", StringComparison.Ordinal)) { inTags = true; kept.Add(raw); continue; }
                if (line.StartsWith("\"filename\"", StringComparison.Ordinal)) continue;
                kept.Add(raw);
            }
            return string.Join(Environment.NewLine, kept);
        }
    }
}
