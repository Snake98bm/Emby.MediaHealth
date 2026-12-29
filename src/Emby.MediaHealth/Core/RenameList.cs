using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The same file is in SubTools and AudioRemover (Core/RenameList.cs), with their own namespaces. Keep the copies alike.
namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The files MediaHealth renamed (a folder's year or title, an episode's number), with the time of each rename.
    /// SubTools and AudioRemover keep records and backups under a video's path; by this list those follow the new name.
    /// One rename can cover many files at once, and the new name of one can be the old name of the next.
    /// </summary>
    public static class RenameList
    {
        public const string FileName = "Emby.MediaHealth.renames.txt";

        /// <summary>The list is cut to its newer half when it grows past this.</summary>
        public const long MaxBytes = 4L * 1024 * 1024;

        private static readonly object Writing = new object();

        /// <summary>Where the list is; set at start-up. Null (tests): nothing is noted.</summary>
        public static string Own { get; set; }

        public sealed class Rename
        {
            public long TicksUtc;

            /// <summary>Old path to new path.</summary>
            public Dictionary<string, string> Paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Never throws: without the list the other plugins only lose track of that file.</summary>
        public static void Add(IEnumerable<KeyValuePair<string, string>> paths) => Add(Own, paths, DateTime.UtcNow);

        internal static void Add(string list, IEnumerable<KeyValuePair<string, string>> paths, DateTime nowUtc)
        {
            if (list == null) return;
            try
            {
                lock (Writing)
                {
                    var when = nowUtc.Ticks.ToString(CultureInfo.InvariantCulture);
                    var text = new StringBuilder();
                    foreach (var p in paths ?? new KeyValuePair<string, string>[0])
                    {
                        if (string.IsNullOrEmpty(p.Key) || string.IsNullOrEmpty(p.Value) || p.Key == p.Value) continue;
                        if ((p.Key + p.Value).IndexOfAny(new[] { '\t', '\n', '\r' }) >= 0) continue;
                        text.Append(when).Append('\t').Append(p.Key).Append('\t').Append(p.Value).Append('\n');
                    }
                    if (text.Length == 0) return;
                    File.AppendAllText(list, text.ToString(), new UTF8Encoding(false));
                    if (new FileInfo(list).Length <= MaxBytes) return;
                    var lines = File.ReadAllLines(list, Encoding.UTF8);
                    var temp = list + ".tmp";
                    File.WriteAllLines(temp, lines.Skip(lines.Length / 2), new UTF8Encoding(false));
                    File.Replace(temp, list, null);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The renames after <paramref name="sinceTicksUtc"/>, oldest first; empty when there is no list.</summary>
        public static List<Rename> Read(string list, long sinceTicksUtc)
        {
            var found = new List<Rename>();
            if (list == null || !File.Exists(list)) return found;
            using (var stream = new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var p = line.Split('\t');
                    if (p.Length != 3 || !long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var when) || when <= sinceTicksUtc) continue;
                    var last = found.Count > 0 ? found[found.Count - 1] : null;
                    if (last == null || last.TicksUtc != when) found.Add(last = new Rename { TicksUtc = when });
                    last.Paths[p[1]] = p[2];
                }
            }
            return found;
        }
    }
}
