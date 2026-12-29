using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The same file is in SubTools and AudioRemover (Core/RewriteList.cs), with their own namespaces. Keep the copies alike.
namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Every video this plugin rewrote: the size and date of the file it started from and of the one it wrote, one line
    /// each. The other plugins read it to tell "changed by a sister plugin" from "replaced by a new copy". The backup list
    /// alone can't say: a line leaves it when its backup is deleted or restored, and without backups there is none.
    /// </summary>
    public static class RewriteList
    {
        public const string SubToolsFile = "Emby.SubTools.rewrites.txt";
        public const string AudioRemoverFile = "Emby.AudioRemover.rewrites.txt";
        public const string MediaHealthFile = "Emby.MediaHealth.rewrites.txt";

        /// <summary>The list is cut to its newer half when it grows past this (some 40,000 rewrites).</summary>
        public const long MaxBytes = 8L * 1024 * 1024;

        private static readonly object Writing = new object();

        /// <summary>This plugin's own list; set at start-up. Null (tests): nothing is noted.</summary>
        public static string Own { get; set; }

        public static string PathIn(string configurationsFolder, string file) => Path.Combine(configurationsFolder, file);

        public sealed class Rewrite
        {
            public FileStamp From;
            public FileStamp To;
        }

        /// <summary>Never throws: a list that can't be written only costs a second backup later.</summary>
        public static void Add(string video, FileStamp from, FileStamp to) => Add(Own, video, from, to);

        internal static void Add(string list, string video, FileStamp from, FileStamp to)
        {
            if (list == null || from == null || to == null) return;
            try
            {
                lock (Writing)
                {
                    var line = string.Join("\t", new[] { from.Size, from.LastWriteTicksUtc, to.Size, to.LastWriteTicksUtc }
                        .Select(n => n.ToString(CultureInfo.InvariantCulture))) + "\t" + (video ?? "").Replace('\n', ' ').Replace('\r', ' ');
                    File.AppendAllText(list, line + "\n", new UTF8Encoding(false));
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

        /// <summary>The rewrites on a list; empty when there is none yet.</summary>
        public static List<Rewrite> Read(string list)
        {
            var found = new List<Rewrite>();
            if (!File.Exists(list)) return found;
            using (var stream = new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var p = line.Split('\t');
                    var n = new long[4];
                    if (p.Length < 5 || !Enumerable.Range(0, 4).All(i => long.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i]))) continue;
                    found.Add(new Rewrite
                    {
                        From = new FileStamp { Size = n[0], LastWriteTicksUtc = n[1] },
                        To = new FileStamp { Size = n[2], LastWriteTicksUtc = n[3] }
                    });
                }
            }
            return found;
        }
    }
}
